using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Security.Authentication;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Xml;

namespace PlayDock {
internal sealed class GameArt {
    internal ImageSource Cover;
    internal ImageSource[] Stills=new ImageSource[0];
}

internal sealed class Artwork {
    const int MaxBytes=2*1024*1024;
    static readonly HttpClient Client=new HttpClient(new HttpClientHandler{
        AllowAutoRedirect=false, UseCookies=false, SslProtocols=SslProtocols.Tls12,
        AutomaticDecompression=DecompressionMethods.GZip|DecompressionMethods.Deflate
    }){Timeout=TimeSpan.FromSeconds(6),MaxResponseContentBufferSize=MaxBytes};
    readonly HttpClient http;
    readonly string cache;
    readonly SemaphoreSlim workers;
    readonly SemaphoreSlim iconReaders=new SemaphoreSlim(3);
    readonly SemaphoreSlim[] gates=Enumerable.Range(0,32).Select(i=>new SemaphoreSlim(1)).ToArray();
    readonly Dictionary<string,Tuple<DateTime,ImageSource>> recent=
        new Dictionary<string,Tuple<DateTime,ImageSource>>(StringComparer.OrdinalIgnoreCase);

    internal Artwork(string data) : this(data,Client){}
    internal Artwork(string data,HttpClient client) : this(data,client,new SemaphoreSlim(4)){}
    Artwork(string data,HttpClient client,SemaphoreSlim workers) {
        this.workers=workers;
        http=client;
        if(!String.IsNullOrEmpty(data))cache=Path.Combine(data,"Artwork");
    }
    // Share the download budget. Browsing pages own all of their image data in memory.
    internal Artwork ForPage(){return new Artwork(null,http,workers);}
    internal Task<ImageSource> Icon(string repo,string webUrl,string localExe,CancellationToken ct) {
        return Load(repo,webUrl,localExe,false,ct);
    }
    internal Task<ImageSource> Cover(string repo,string webUrl,string localExe,CancellationToken ct) {
        return Load(repo,webUrl,localExe,true,ct);
    }
    static bool ValidRepo(string repo){
        return Regex.IsMatch(repo??"",@"\A[a-zA-Z0-9][a-zA-Z0-9-]{0,38}/[a-zA-Z0-9_.-]{1,100}\z")&&
            !repo.EndsWith("/.")&&!repo.EndsWith("/..");
    }
    Task<ImageSource> Load(string repo,string web,string exe,bool cover,CancellationToken ct,bool refresh=false){
        ct.ThrowIfCancellationRequested();
        if(!ValidRepo(repo))return Task.FromResult<ImageSource>(null);
        var key=(cover?"cover:":"icon:")+repo+(cover?"":"\n"+exe);
        // The UI thread never opens EXEs, decodes images or parses markup.
        return Task.Run(async ()=>{
            var gate=gates[(uint)StringComparer.OrdinalIgnoreCase.GetHashCode(key)%gates.Length];
            await gate.WaitAsync(ct).ConfigureAwait(false);
            try {
                Tuple<DateTime,ImageSource> entry;
                lock(recent)if(recent.TryGetValue(key,out entry)&&!refresh&&entry.Item1>DateTime.UtcNow)return entry.Item2;
                await workers.WaitAsync(ct).ConfigureAwait(false);
                try {
                    ImageSource result=cover?null:LocalIcon(exe);
                    if(result==null&&!refresh)result=ReadCache(repo,cover);
                    if(result==null)using(var stop=CancellationTokenSource.CreateLinkedTokenSource(ct)){
                        stop.CancelAfter(10000);
                        result=await Fetch(repo,web,cover,stop.Token).ConfigureAwait(false);
                        ct.ThrowIfCancellationRequested();
                        if(result!=null)SaveCache(repo,cover,result as BitmapSource,0,refresh);
                        else if(refresh)return (entry==null?null:entry.Item2)??ReadCache(repo,cover,true);
                    }
                    ct.ThrowIfCancellationRequested();
                    lock(recent){
                        if(recent.Count>=64)recent.Remove(recent.OrderBy(x=>x.Value.Item1).First().Key);
                        recent[key]=Tuple.Create(DateTime.UtcNow.AddMinutes(result==null?2:30),result);
                    }
                    return result;
                } catch(Exception){ct.ThrowIfCancellationRequested();return null;}
                finally{workers.Release();}
            } finally{gate.Release();}
        },ct);
    }

    // Read the icon resource only. Never execute a binary or resolve shortcuts or UNC paths.
    [DllImport("user32.dll",CharSet=CharSet.Unicode)]
    static extern uint PrivateExtractIcons(string file,int index,int width,int height,out IntPtr icon,
        out uint id,uint count,uint flags);
    [DllImport("user32.dll")]
    static extern bool DestroyIcon(IntPtr icon);
    static ImageSource LocalIcon(string exe){
        if(String.IsNullOrEmpty(exe)||!Regex.IsMatch(exe,@"\A[a-zA-Z]:\\[^:]+\.exe\z",RegexOptions.IgnoreCase))return null;
        try {
            string file=Path.GetFullPath(exe);
            if(!String.Equals(exe,file,StringComparison.OrdinalIgnoreCase)||
                new DriveInfo(file.Substring(0,3)).DriveType!=DriveType.Fixed)return null;
            for(string path=file;path!=null;path=Path.GetDirectoryName(path))
                if((File.GetAttributes(path)&FileAttributes.ReparsePoint)!=0)return null;
            IntPtr h;uint id;
            if(PrivateExtractIcons(file,0,96,96,out h,out id,1,0)!=1||h==IntPtr.Zero)return null;
            try {
                var image=Imaging.CreateBitmapSourceFromHIcon(h,Int32Rect.Empty,BitmapSizeOptions.FromEmptyOptions());
                image.Freeze();return image;
            }finally{DestroyIcon(h);}
        }catch(Exception){return null;}
    }
    string FileName(string repo,bool cover,int shot) {
        var kind=shot>0?"shot"+shot:cover?"cover":"icon";
        return Path.Combine(cache,repo.Replace('/','_')+"."+kind+".png");
    }
    ImageSource ReadCache(string repo,bool cover,bool installed=false,int shot=0){
        if(cache==null)return null;
        try {
            var file=new FileInfo(FileName(repo,cover,shot));
            if(!file.Exists||file.Length>MaxBytes||(!installed&&file.LastWriteTimeUtc<DateTime.UtcNow.AddDays(-7))||
                ((file.Attributes|file.Directory.Attributes)&FileAttributes.ReparsePoint)!=0)return null;
            return Decode(File.ReadAllBytes(file.FullName),cover);
        } catch(Exception){return null;}
    }
    void SaveCache(string repo,bool cover,BitmapSource bitmap,int shot,bool refresh) {
        if(cache==null||bitmap==null)return;
        string temp=null;
        try {
            var dir=Directory.CreateDirectory(cache);
            if((dir.Attributes&FileAttributes.ReparsePoint)!=0)return;
            var file=new FileInfo(FileName(repo,cover,shot));
            if(file.Exists){
                if((file.Attributes&FileAttributes.ReparsePoint)!=0||(!refresh&&file.LastWriteTimeUtc>DateTime.UtcNow.AddDays(-7)))return;
            }else if(!refresh&&dir.EnumerateFiles("*.png").Take(128).Count()>=128)return;
            using(var memory=new MemoryStream()){
                var encoder=new PngBitmapEncoder();
                encoder.Frames.Add(BitmapFrame.Create(bitmap));
                encoder.Save(memory);
                if(memory.Length>MaxBytes)return;
                // Never truncate a usable image while refreshing it in the background.
                temp=Path.Combine(cache,Guid.NewGuid().ToString("N")+".tmp");
                using(var output=new FileStream(temp,FileMode.CreateNew,FileAccess.Write,FileShare.None))
                    memory.WriteTo(output);
                if(file.Exists)File.Replace(temp,file.FullName,null);
                else File.Move(temp,file.FullName);
                temp=null;
            }
        }catch(Exception){} // Caching must not prevent play on a read-only volume.
        finally{if(temp!=null)try{File.Delete(temp);}catch(IOException){}catch(UnauthorizedAccessException){}}
    }

    // Opening the library is local-only. Network refresh is requested explicitly at startup or install.
    internal Task<ImageSource> InstalledIcon(string repo,Func<string> locate,CancellationToken ct) {
        return Task.Run(async ()=>{
            if(!ValidRepo(repo))return null;
            await iconReaders.WaitAsync(ct).ConfigureAwait(false);
            try{return LocalIcon(locate())??ReadCache(repo,false,true);}
            finally{iconReaders.Release();}
        },ct);
    }
    internal async Task<ImageSource> RefreshIcon(string repo,Func<string> locate,CancellationToken ct) {
        var exe=await Task.Run(locate,ct).ConfigureAwait(false);
        return await Load(repo,null,exe,false,ct,true).ConfigureAwait(false);
    }
    internal Task<GameArt> InstalledArt(string repo,CancellationToken ct) {
        return Task.Run(()=>{
            var album=new GameArt();
            if(!ValidRepo(repo))return album;
            Tuple<DateTime,ImageSource> cover;
            lock(recent)if(recent.TryGetValue("cover:"+repo,out cover))album.Cover=cover.Item2;
            if(album.Cover==null)album.Cover=ReadCache(repo,true,true);
            Tuple<DateTime,ImageSource[]> shots;
            lock(gallery)if(gallery.TryGetValue(repo,out shots))album.Stills=shots.Item2;
            if(album.Stills.Length==0){
                var cached=new List<ImageSource>();
                for(int i=1;i<=3;i++){
                    ct.ThrowIfCancellationRequested();
                    var shot=ReadCache(repo,true,true,i);
                    if(shot!=null)cached.Add(shot);
                }
                album.Stills=cached.ToArray();
            }
            return album;
        },ct);
    }

    static bool Https(Uri uri){
        return uri.Scheme=="https"&&uri.HostNameType==UriHostNameType.Dns&&uri.IsDefaultPort&&
            uri.UserInfo==""&&uri.Fragment==""&&uri.IsWellFormedOriginalString();
    }
    static Uri Site(string repo,string url) {
        Uri page;
        if(!Uri.TryCreate(url,UriKind.Absolute,out page)||!Https(page)||page.Query.Length!=0)return null;
        var parts=repo.ToLowerInvariant().Split('/');
        if(page.Host==parts[0]+".github.io"&&
            (parts[1]==page.Host||(page.AbsolutePath+"/").StartsWith("/"+parts[1]+"/",StringComparison.OrdinalIgnoreCase))){
            if(String.Equals(page.AbsolutePath,"/"+parts[1],StringComparison.OrdinalIgnoreCase))
                return new Uri(page.AbsoluteUri+"/");
            return page;
        }
        if(page.Host=="js13kgames.com"&&Regex.IsMatch(page.AbsolutePath,@"\A/(entries|games)/[a-z0-9-]+/?\z"))
            return new Uri("https://js13kgames.com"+page.AbsolutePath.Replace("/entries/","/games/"));
        if(Regex.IsMatch(page.Host,@"\A[a-z0-9][a-z0-9-]*\.(vercel\.app|netlify\.app|pages\.dev|web\.app|firebaseapp\.com|onrender\.com)\z"))
            return page;
        return null;
    }
    // Accept only the game's own deployment, its own raw GitHub files and custom
    // repository previews. Never follow redirects or forward credentials.
    static Uri ImageUrl(string repo,Uri page,string raw) {
        Uri image;
        if(String.IsNullOrWhiteSpace(raw)||raw.Length>1500||raw.Contains("\\")||
            !Uri.TryCreate(page,raw,out image)||!Https(image))return null;
        if(image.Host=="github.com"){
            var prefix="/"+repo+"/raw/";
            if(!image.AbsolutePath.StartsWith(prefix,StringComparison.OrdinalIgnoreCase))return null;
            image=new Uri("https://raw.githubusercontent.com/"+repo+"/"+image.AbsolutePath.Substring(prefix.Length));
        }
        if(image.Host=="raw.githubusercontent.com")
            return image.AbsolutePath.StartsWith("/"+repo+"/",StringComparison.OrdinalIgnoreCase)?image:null;
        if(image.Host=="repository-images.githubusercontent.com"&&page.Host=="github.com")return image;
        if(page.Host=="js13kgames.com")return image.Host=="og.js13kgames.com"||image.Host=="play.js13kgames.com"?image:null;
        if(page.Host.EndsWith(".github.io")&&Site(repo,image.GetLeftPart(UriPartial.Path))==null)return null;
        return image.Host==page.Host?image:null;
    }
    async Task<byte[]> Get(Uri uri,CancellationToken ct){
        try {
            using(var request=new HttpRequestMessage(HttpMethod.Get,uri)){
                request.Headers.UserAgent.ParseAdd("PlayDock/1.0");
                using(var reply=await http.SendAsync(request,ct).ConfigureAwait(false)){
                    if(reply.StatusCode!=HttpStatusCode.OK||reply.Content==null||reply.Content.Headers.ContentLength>MaxBytes)return null;
                    return await reply.Content.ReadAsByteArrayAsync().ConfigureAwait(false);
                }
            }
        }catch(Exception){ct.ThrowIfCancellationRequested();return null;}
    }
    static readonly Regex Tag=new Regex(@"<(link|meta|img)\b[^>]{1,4096}>",RegexOptions.IgnoreCase,TimeSpan.FromMilliseconds(150));
    static readonly Regex Attr=new Regex(@"\s([\w:-]+)\s*=\s*(?:""([^""]*)""|'([^']*)'|([^\s>]+))",RegexOptions.IgnoreCase,TimeSpan.FromMilliseconds(150));
    static readonly Regex RootFile=new Regex(@"""path"":""([a-zA-Z0-9_.-]{1,120}\.(?:png|jpg|jpeg|gif|webp|ico))""",RegexOptions.IgnoreCase);
    static readonly Regex NamedIcon=new Regex(@"(icon|logo|favicon|appicon)",RegexOptions.IgnoreCase);
    static readonly Regex Screenshot=new Regex(@"screen|screenshot|preview|gameplay|demo|cover|banner|截图|游戏画面",RegexOptions.IgnoreCase);
    static string Field(Dictionary<string,string> tags,string key){
        string value;return tags.TryGetValue(key,out value)?value:"";
    }
    // The grid asks for a cover, then an icon only if the cover was missing.
    // Keep the untried icon paths briefly so that second request needn't fetch
    // the same pages or failed previews. Paths are checked again at use time.
    readonly Dictionary<Tuple<string,Uri>,Tuple<DateTime,string[]>> iconHints=
        new Dictionary<Tuple<string,Uri>,Tuple<DateTime,string[]>>();
    void RememberIcons(string repo,Uri page,List<string> icons,HashSet<Uri> tried){
        var next=icons.Where(path=>path.Length<=4096&&!tried.Contains(ImageUrl(repo,page,path)))
            .Distinct().Take(12).ToArray();
        lock(iconHints){
            if(iconHints.Count>=64)iconHints.Remove(iconHints.OrderBy(pair=>pair.Value.Item1).First().Key);
            iconHints[Tuple.Create(repo,page)]=Tuple.Create(DateTime.UtcNow.AddMinutes(2),next);
        }
    }
    string[] TakeIcons(string repo,Uri page){
        var key=Tuple.Create(repo,page);
        lock(iconHints){
            Tuple<DateTime,string[]> hints;
            if(!iconHints.TryGetValue(key,out hints))return null;
            iconHints.Remove(key);
            return hints.Item1>DateTime.UtcNow?hints.Item2:null;
        }
    }
    static readonly Regex InGame=new Regex(@"screenshots?|gameplay|游戏截图|游戏画面|截图",RegexOptions.IgnoreCase);
    static IEnumerable<string> Candidates(string repo,Uri page,string html,bool cover,List<string> icons,List<string> stills=null){
        bool github=page.Host=="github.com";
        var previews=new List<string>();
        foreach(Match tag in Tag.Matches(html)){
            string name=tag.Groups[1].Value.ToLowerInvariant();
            if(github&&name=="link")continue;
            var attributes=new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase);
            foreach(Match pair in Attr.Matches(tag.Value))
                attributes[pair.Groups[1].Value]=WebUtility.HtmlDecode(pair.Groups[2].Value+pair.Groups[3].Value+pair.Groups[4].Value);
            if(name=="link"){
                var rel=Field(attributes,"rel").ToLowerInvariant().Split(' ');
                if(rel.Contains("apple-touch-icon"))icons.Insert(0,Field(attributes,"href"));
                else if(rel.Contains("icon"))icons.Add(Field(attributes,"href"));
                else if(page.Host=="js13kgames.com"&&Field(attributes,"as")=="image")previews.Add(Field(attributes,"href"));
            }
            if(name=="meta"&&(Field(attributes,"property")=="og:image"||Field(attributes,"name")=="twitter:image"))
                previews.Add(Field(attributes,"content"));
            if(name=="img"){
                string src=Field(attributes,"src");
                // A README can link to an unrelated project's social card.
                // Only GitHub's own metadata above identifies this project's card.
                Uri embedded;
                if(github&&Uri.TryCreate(page,src,out embedded)&&embedded.Host=="repository-images.githubusercontent.com")continue;
                string label=src.Substring(src.LastIndexOf('/')+1)+" "+Field(attributes,"alt");
                if(NamedIcon.IsMatch(label))icons.Add(src);
                else if(Screenshot.IsMatch(label)){
                    previews.Add(src);
                    if(stills!=null&&InGame.IsMatch(label))stills.Add(src);
                }
            }
            if(icons.Count+previews.Count>=30)break;
        }
        if(github)foreach(Match path in RootFile.Matches(html)){
            var file=path.Groups[1].Value;var raw="https://raw.githubusercontent.com/"+repo+"/HEAD/"+file;
            if(NamedIcon.IsMatch(file))icons.Add(raw);
            else if(Screenshot.IsMatch(file))previews.Add(raw);
        }
        // A Next.js deployment can point at a custom domain. In that case stay on
        // the verified repository and use its conventional app icon, if present.
        if(github&&html.Contains(@"""path"":""next.config.")){
            var raw="https://raw.githubusercontent.com/"+repo+"/HEAD/";
            if(html.Contains(@"""path"":""public"""))icons.Add(raw+"public/apple-touch-icon.png");
            if(html.Contains(@"""path"":""src/app"""))icons.Add(raw+"src/app/favicon.ico");
            else if(html.Contains(@"""path"":""app"""))icons.Add(raw+"app/favicon.ico");
        }
        return (cover?previews:icons.Concat(previews)).Distinct();
    }
    // The project's default branch is authoritative. Null covers use the
    // author's current social preview from the repository page, not a pinned URL.
    sealed class ProjectFiles {
        internal readonly string Cover,Icon;
        internal readonly string[] Stills;
        internal ProjectFiles(string cover,string icon,params string[] stills){Cover=cover;Icon=icon;Stills=stills;}
    }
    const string LuantiShots="fastlane/metadata/android/en-US/images/phoneScreenshots/";
    static readonly Dictionary<string,ProjectFiles> projectFiles=
        new Dictionary<string,ProjectFiles>(StringComparer.OrdinalIgnoreCase){
            {"QiYe0426/EmojiRumble",new ProjectFiles("covers/cover.webp",null,
                "covers/island.webp","covers/action.webp","preview.webp")},
            {"JGRennison/OpenTTD-patches",new ProjectFiles(null,"media/openttd.512.png")},
            {"supertuxkart/stk-code",new ProjectFiles("android/banner.png","data/supertuxkart_512.png")},
            {"flareteam/flare-game",new ProjectFiles("distribution/screenshot1.jpg","art_src/logo/Flare.ico")},
            {"endless-sky/endless-sky",new ProjectFiles(null,"icons/icon_512x512.png")},
            {"luanti-org/luanti",new ProjectFiles(LuantiShots+"9.jpg","misc/luanti-xorg-icon-128.png",
                LuantiShots+"1.jpg",LuantiShots+"6.jpg",LuantiShots+"7.jpg")},
            {"Warzone2100/warzone2100",new ProjectFiles(null,"icons/warzone2100.png",
                "doc/images/interface.jpg","doc/images/commander-panel.jpg","doc/images/awaymission.jpg")},
            {"yairm210/Unciv",new ProjectFiles("fastlane/metadata/android/en-US/images/featureGraphic.png",
                "extraImages/Steam/client_icon_256.png","extraImages/Screenshots/CityScreen.png",
                "extraImages/Screenshots/TechTree.png","extraImages/Screenshots/DiplomacyScreen.png")},
            {"redeclipse/base",new ProjectFiles(null,"src/install/nix/redeclipse_x256.png")},
            {"crawl/crawl",new ProjectFiles("crawl-ref/source/dat/tiles/title_denzi_dragon.png",
                "crawl-ref/source/dat/tiles/stone_soup_icon-512x512.png")}
        };
    readonly Dictionary<string,Uri[]> stillSources=new Dictionary<string,Uri[]>(StringComparer.OrdinalIgnoreCase);
    readonly Dictionary<string,Tuple<DateTime,ImageSource[]>> gallery=
        new Dictionary<string,Tuple<DateTime,ImageSource[]>>(StringComparer.OrdinalIgnoreCase);
    static Uri[] OwnStills(string repo,Uri project,IEnumerable<string> paths){
        return paths.Select(path=>ImageUrl(repo,project,path))
            .Where(uri=>uri!=null&&uri.Host=="raw.githubusercontent.com"&&
                Regex.IsMatch(uri.AbsolutePath,@"\.(png|jpe?g|gif|webp)\z",RegexOptions.IgnoreCase))
            .Distinct().Take(4).ToArray();
    }
    async Task<Uri[]> StillUrls(string repo,CancellationToken ct){
        var project=new Uri("https://github.com/"+repo);
        ProjectFiles files;
        if(projectFiles.TryGetValue(repo,out files))
            return OwnStills(repo,project,files.Stills.Select(file=>"https://raw.githubusercontent.com/"+repo+"/HEAD/"+file));
        Uri[] cached;
        lock(stillSources)if(stillSources.TryGetValue(repo,out cached))return cached;
        // A cover restored from disk has no in-memory README candidates.
        var body=await Get(project,ct).ConfigureAwait(false);
        if(body==null)return new Uri[0];
        var paths=new List<string>();
        Candidates(repo,project,Encoding.UTF8.GetString(body,0,Math.Min(640*1024,body.Length)),true,new List<string>(),paths);
        return OwnStills(repo,project,paths);
    }
    static bool SamePicture(BitmapSource a,BitmapSource b){
        if(a==null||a.PixelWidth!=b.PixelWidth||a.PixelHeight!=b.PixelHeight)return false;
        // Cover can be a cached PNG or the same screenshot under another README URL.
        var stride=a.PixelWidth*4;
        byte[] left=new byte[stride],right=new byte[stride];
        var first=new FormatConvertedBitmap(a,PixelFormats.Bgra32,null,0);
        var second=new FormatConvertedBitmap(b,PixelFormats.Bgra32,null,0);
        for(int y=0;y<a.PixelHeight;y+=Math.Max(1,a.PixelHeight/16)){
            var row=new Int32Rect(0,y,a.PixelWidth,1);
            first.CopyPixels(row,left,stride,0);second.CopyPixels(row,right,stride,0);
            if(!left.SequenceEqual(right))return false;
        }
        return true;
    }
    internal Task<ImageSource[]> Stills(string repo,CancellationToken ct,bool refresh=false){
        ct.ThrowIfCancellationRequested();
        if(!ValidRepo(repo))return Task.FromResult(new ImageSource[0]);
        return Task.Run(async ()=>{
            // Await cover before taking a gate: its own request may share that gate.
            if(refresh)lock(stillSources)stillSources.Remove(repo);
            var cover=await Load(repo,null,null,true,ct,refresh).ConfigureAwait(false) as BitmapSource;
            var gate=gates[(uint)StringComparer.OrdinalIgnoreCase.GetHashCode("gallery:"+repo)%gates.Length];
            await gate.WaitAsync(ct).ConfigureAwait(false);
            try{
                Tuple<DateTime,ImageSource[]> hit;
                lock(gallery)if(gallery.TryGetValue(repo,out hit)&&!refresh&&hit.Item1>DateTime.UtcNow)return hit.Item2.ToArray();
                var pictures=new BitmapSource[3];
                await workers.WaitAsync(ct).ConfigureAwait(false);
                try{
                    using(var budget=CancellationTokenSource.CreateLinkedTokenSource(ct)){
                        budget.CancelAfter(10000);
                        int slot=0;
                        foreach(var uri in await StillUrls(repo,budget.Token).ConfigureAwait(false)){
                            var shot=Decode(await Get(uri,budget.Token).ConfigureAwait(false),true) as BitmapSource;
                            if(shot==null||shot.PixelWidth<128||shot.PixelHeight<80){
                                if(!refresh)continue;
                            }else{
                                if(SamePicture(cover,shot)||pictures.Any(old=>SamePicture(old,shot)))continue;
                                pictures[slot]=shot;
                            }
                            if(++slot==pictures.Length)break;
                        }
                    }
                }catch(Exception){ct.ThrowIfCancellationRequested();}
                finally{workers.Release();}
                for(int i=0;i<pictures.Length;i++){
                    ct.ThrowIfCancellationRequested();
                    if(pictures[i]!=null)SaveCache(repo,true,pictures[i],i+1,refresh);
                    else if(refresh){
                        // A failed download should not displace a neighbouring screenshot.
                        var previous=hit!=null&&i<hit.Item2.Length?hit.Item2[i]:ReadCache(repo,true,true,i+1);
                        var shot=previous as BitmapSource;
                        if(shot!=null&&!SamePicture(cover,shot)&&!pictures.Any(old=>SamePicture(old,shot)))pictures[i]=shot;
                    }
                }
                var images=pictures.Where(image=>image!=null).Cast<ImageSource>().ToArray();
                lock(gallery){
                    if(gallery.Count>=5)gallery.Remove(gallery.OrderBy(x=>x.Value.Item1).First().Key);
                    gallery[repo]=Tuple.Create(DateTime.UtcNow.AddMinutes(images.Length==0?2:15),images);
                }
                return images.ToArray();
            }finally{gate.Release();}
        },ct);
    }
    async Task<ImageSource> Fetch(string repo,string url,bool cover,CancellationToken ct){
        var site=Site(repo,url);
        var project=new Uri("https://github.com/"+repo);
        var requested=new HashSet<Uri>();
        ProjectFiles files;
        if(projectFiles.TryGetValue(repo,out files)){
            var file=cover?files.Cover:files.Icon;
            if(file!=null){
                var uri=ImageUrl(repo,project,"https://raw.githubusercontent.com/"+repo+"/HEAD/"+file);
                if(uri!=null){
                    requested.Add(uri);
                    var image=Decode(await Get(uri,ct).ConfigureAwait(false),cover);
                    if(image!=null)return image;
                }
            }
        }
        foreach(var page in new[]{site,project}){
            if(page==null)continue;
            var icons=new List<string>();
            var stills=cover&&page==project&&files==null?new List<string>():null;
            IEnumerable<string> candidates=cover?null:TakeIcons(repo,page);
            if(candidates==null){
                var body=await Get(page,ct).ConfigureAwait(false);
                if(body==null)continue;
                string html=Encoding.UTF8.GetString(body,0,Math.Min(640*1024,body.Length));
                candidates=Candidates(repo,page,html,cover,icons,stills);
            }
            foreach(string candidate in candidates){
                ct.ThrowIfCancellationRequested();
                if(!cover&&candidate.StartsWith("data:image/svg+xml,",StringComparison.OrdinalIgnoreCase)){
                    var drawing=InlineIcon(candidate.Substring(19));
                    if(drawing!=null)return drawing;
                    continue;
                }
                var uri=ImageUrl(repo,page,candidate);
                if(uri==null||uri.AbsolutePath.EndsWith(".svg",StringComparison.OrdinalIgnoreCase))continue;
                if(requested.Count>=3)break;
                if(!requested.Add(uri))continue;
                var bytes=await Get(uri,ct).ConfigureAwait(false);
                var bitmap=Decode(bytes,cover);
                if(bitmap!=null){
                    if(stills!=null)RememberStills(repo,project,stills,requested);
                    if(cover&&icons.Count>0)RememberIcons(repo,page,icons,requested);
                    return bitmap;
                }
            }
            if(stills!=null)RememberStills(repo,project,stills,requested);
            if(cover)RememberIcons(repo,page,icons,requested);
            if(requested.Count>=3)return null;
        }
        return null;
    }
    void RememberStills(string repo,Uri project,List<string> paths,HashSet<Uri> requested){
        var remaining=OwnStills(repo,project,paths).Where(uri=>!requested.Contains(uri)).ToArray();
        lock(stillSources){
            if(stillSources.Count>=64)stillSources.Remove(stillSources.Keys.First());
            stillSources[repo]=remaining;
        }
    }

    // Decode only common raster formats, at most one frame, with bounded input
    // dimensions and a smaller display-sized output detached from the stream.
    static ImageSource Decode(byte[] bytes,bool cover){
        if(bytes==null||bytes.Length<16||bytes.Length>MaxBytes)return null;
        if(!(bytes[0]==137&&bytes[1]==80&&bytes[2]==78&&bytes[3]==71||
            bytes[0]==255&&bytes[1]==216&&bytes[2]==255||
            bytes[0]==71&&bytes[1]==73&&bytes[2]==70||
            (bytes[0]==82&&bytes[1]==73&&bytes[2]==70&&bytes[3]==70&&
             bytes[8]==87&&bytes[9]==69&&bytes[10]==66&&bytes[11]==80)||
            bytes[0]==0&&bytes[1]==0&&bytes[2]==1&&bytes[3]==0&&bytes[4]<=32&&bytes[5]==0))return null;
        try {
            using(var stream=new MemoryStream(bytes,false)){
                var frame=BitmapFrame.Create(stream,BitmapCreateOptions.DelayCreation|BitmapCreateOptions.IgnoreColorProfile,
                    BitmapCacheOption.None);
                int w=frame.PixelWidth,h=frame.PixelHeight;
                if(w<8||h<8||w>4096||h>4096||(long)w*h>10000000||w>h*4||h>w*4)return null;
                stream.Position=0;
                var image=new BitmapImage();
                image.BeginInit();image.StreamSource=stream;
                image.CacheOption=BitmapCacheOption.OnLoad;image.CreateOptions=BitmapCreateOptions.IgnoreColorProfile;
                // Bound both axes of tall posters as well as wide screenshots.
                image.DecodePixelWidth=Math.Max(1,Math.Min(w,Math.Min(cover?1024:112,(cover?768:112)*w/h)));
                image.EndInit();image.Freeze();return image;
            }
        }catch(Exception){return null;}
    }

    // Small pixel-art favicons sometimes consist solely of inline SVG rectangles.
    // Convert only these primitives, without a browser, external resources or scripts.
    static double Number(XmlReader xml,string attribute){
        double value;
        return Double.TryParse(xml.GetAttribute(attribute),NumberStyles.AllowDecimalPoint,
            CultureInfo.InvariantCulture,out value)&&value<=512?value:0;
    }
    static ImageSource InlineIcon(string encoded){
        var drawing=new DrawingGroup();
        try {
            var settings=new XmlReaderSettings{DtdProcessing=DtdProcessing.Prohibit,XmlResolver=null,MaxCharactersInDocument=4096};
            using(var reader=XmlReader.Create(new StringReader(Uri.UnescapeDataString(encoded)),settings)){
                while(reader.Read()){
                    if(reader.NodeType!=XmlNodeType.Element)continue;
                    if(reader.Depth==0&&reader.LocalName=="svg")continue;
                    string fill=reader.GetAttribute("fill")??"";
                    if(reader.Depth!=1||reader.LocalName!="rect"||drawing.Children.Count>=32||
                        !Regex.IsMatch(fill,@"\A#[A-Fa-f0-9]{6}\z"))return null;
                    var rect=new Rect(Number(reader,"x"),Number(reader,"y"),Number(reader,"width"),Number(reader,"height"));
                    if(rect.Width==0||rect.Height==0)return null;
                    var brush=new SolidColorBrush((Color)ColorConverter.ConvertFromString(fill));
                    drawing.Children.Add(new GeometryDrawing(brush,null,new RectangleGeometry(rect)));
                }
            }
            if(drawing.Children.Count==0)return null;
            var result=new DrawingImage(drawing);result.Freeze();return result;
        }catch(Exception){return null;}
    }
}
}
