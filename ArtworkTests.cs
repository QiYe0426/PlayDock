using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace PlayDock {
internal static class ArtworkTests {
    sealed class Server : HttpMessageHandler {
        internal int queries, foreign, active, peak;
        internal bool slow;
        internal string home="", git="";
        internal string expectedRaw;
        internal byte[] image;
        internal int shotWidth=240;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken ct) {
            Interlocked.Increment(ref queries);
            int running=Interlocked.Increment(ref active);
            lock(this)peak=Math.Max(peak,running);
            try {
                if(slow)await Task.Delay(50,ct);
                var url=req.RequestUri;
                if(url.Host=="github.com")return Page(git);
                if(url.AbsoluteUri=="https://raw.githubusercontent.com/dev/game/main/gameplay2.png")
                    return new HttpResponseMessage(HttpStatusCode.OK){Content=new ByteArrayContent(Png(shotWidth))};
                if(url.Host=="dev.github.io"&&url.AbsolutePath=="/game/")return Page(home);
                if(url.AbsoluteUri==expectedRaw||url.AbsoluteUri=="https://dev.github.io/game/game.png"||
                    url.AbsoluteUri=="https://raw.githubusercontent.com/dev/game/main/screenshot.png"||
                    url.AbsoluteUri=="https://raw.githubusercontent.com/dev/game/HEAD/icon.png"||
                    url.AbsoluteUri=="https://repository-images.githubusercontent.com/123/cover")
                    return new HttpResponseMessage(HttpStatusCode.OK){Content=new ByteArrayContent(image)};
                Interlocked.Increment(ref foreign);
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            } finally {Interlocked.Decrement(ref active);}
        }
        static HttpResponseMessage Page(string text) {
            return new HttpResponseMessage(HttpStatusCode.OK){Content=new StringContent(text,Encoding.UTF8,"text/html")};
        }
    }
    static byte[] Png(int width=180){
        var bitmap=BitmapSource.Create(width,120,96,96,PixelFormats.Bgr32,null,new byte[width*120*4],width*4);
        var encoder=new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using(var stream=new MemoryStream()){encoder.Save(stream);return stream.ToArray();}
    }
    static int checks;
    static void Check(bool value,string description){if(!value)throw new Exception(description);checks++;}
    const string Web="https://dev.github.io/game/";
    static readonly CancellationToken None=CancellationToken.None;
    static async Task Run(){
        var server=new Server{image=Png()};
        var client=new HttpClient(server);
        Func<Artwork> art=()=>new Artwork(null,client);
        var a=art();
        server.home="<link href='./game.png' sizes='180x120' rel='apple-touch-icon'>";
        var icon=await a.Icon("dev/game",Web,null,None);
        Check(icon!=null&&icon.IsFrozen&&icon.Width<=128,"use scaled game icon");
        Check(server.queries==2,"avoid extra requests");
        await a.Icon("dev/game",Web,null,None);
        Check(server.queries==2,"cached hits");
        server.home="<link rel=icon href='data:image/svg+xml,%3Csvg viewBox=%220 0 32 32%22%3E%3Crect fill=%22%23ae3221%22 width=%2232%22 height=%2232%22/%3E%3C/svg%3E'>";
        Check(await art().Icon("dev/game",Web,null,None)!=null,"safe inline game icon");
        server.home="<meta content='game.png' property='og:image'>";
        Check(await art().Cover("dev/game",Web,null,None)!=null,"game preview");
        server.home="<link rel=icon href='file:///C:/temp/not.png'><meta property=og:image content='https://127.0.0.1/a.png'>"+
            "<link rel=icon href='//remote.invalid/evil.png'><link rel=icon href='https://dev.github.io:4444/a.png'>";
        server.git="<meta property='og:image' content='https://opengraph.githubassets.com/share/game'>"+
            "<img src='https://avatars.githubusercontent.com/u/1'>"+
            "<img src='/unrelated/game/raw/main/screenshot.png'>";
        Check(await art().Icon("dev/game",Web,null,None)==null,"reject foreign sources");
        foreach(string url in new[]{"http://dev.github.io/game/","https://dev.github.io.evil/game/",
            "https://others.github.io/game/","https://dev.github.io@localhost/","https://127.0.0.1/a.png","file:///tmp/icon.png"})
            Check(await art().Icon("dev/game",url,null,None)==null,"web source bound to game");
        Check(server.foreign==0,"no unsafe requests");
        int before=server.queries;
        Check(await art().Icon("dev/../repo",Web,null,None)==null&&server.queries==before,"invalid repository");
        server.git=@"<img src=""/dev/game/raw/main/screenshot.png"" alt=""gameplay"">";
        Check(await art().Cover("dev/game",null,null,None)!=null,"own README screenshot");
        server.git+="<img src='/dev/game/raw/main/gameplay2.png'><img src='/dev/game/raw/main/gameplay2.png'>"+
            "<img src='/dev/game/raw/main/icon.png' alt='screenshot'><img src='/other/game/raw/main/screenshot.png'>";
        var gallery=art();
        before=server.queries;
        var first=await gallery.Stills("dev/game",None);
        Check(first.Length==1&&((BitmapSource)first[0]).PixelWidth==240&&first[0].IsFrozen,"gallery excludes cover, duplicates, icons and other projects ("+first.Length+", "+(server.queries-before)+")");
        Check((await gallery.Stills("dev/game",None)).Length==1&&server.queries==before+3,"reuse cover page and cached stills");
        Check((await gallery.Stills("dev/different",None)).Length==0&&server.foreign==0,"gallery scoped to repository");
        bool stopped=false;
        try{await gallery.Stills("dev/game",new CancellationToken(true));}catch(OperationCanceledException){stopped=true;}
        Check(stopped,"cancel gallery even when cached");
        server.git=@"{""path"":""icon.png""}";
        Check(await art().Icon("dev/game",null,null,None)!=null,"own repository icon");
        server.git="<img alt='screenshot' src='https://repository-images.githubusercontent.com/123/cover'>";
        Check(await art().Cover("dev/game",null,null,None)==null,"reject another repository's embedded social card");
        server.git="<meta property='og:image' content='https://repository-images.githubusercontent.com/123/cover'>";
        Check(await art().Cover("dev/game",null,null,None)!=null,"custom social image");
        server.image=new byte[4];
        Check(await art().Cover("dev/game",null,null,None)==null,"ignore corrupt images");
        server.git="";
        server.image=Png();
        server.expectedRaw="https://raw.githubusercontent.com/luanti-org/luanti/HEAD/fastlane/metadata/android/en-US/images/phoneScreenshots/9.jpg";
        before=server.queries;
        Check(await art().Cover("luanti-org/luanti",null,null,None)!=null&&server.queries==before+1,
            "request an author's store screenshot without a repository lookup");
        server.expectedRaw="https://raw.githubusercontent.com/luanti-org/luanti/HEAD/misc/luanti-xorg-icon-128.png";
        Check(await art().Icon("luanti-org/luanti",null,null,None)!=null&&server.queries==before+2,
            "request a separate project icon");
        Check(await art().Icon("someone/luanti",null,null,None)==null&&server.foreign==0,
            "never borrow a namesake's artwork");
        server.git="<meta property='og:image' content='https://repository-images.githubusercontent.com/123/cover'>";
        Check(await art().Cover("luanti-org/luanti",null,null,None)!=null,
            "fall back to current project preview if a file moves");
        server.git="";
        var pair=art();
        before=server.queries;
        server.home="<link href='game.png' rel='icon'><meta property='og:image' content='broken.png'>";
        Check(await pair.Cover("dev/game",Web,null,None)==null,"missing cover");
        Check(await pair.Icon("dev/game",Web,null,None)!=null&&server.queries==before+4,
            "use the same fetched pages when falling back from a missing cover to a real icon");
        server.home="";
        server.slow=true;
        using(var cts=new CancellationTokenSource(5)){
            bool canceled=false;
            try{await art().Icon("dev/game",null,null,cts.Token);}catch(OperationCanceledException){canceled=true;}
            Check(canceled,"honor cancellation");
        }
        var b=art();
        await Task.WhenAll(Enumerable.Range(0,10).Select(i=>b.Icon("dev/name"+i,null,null,None)));
        Check(server.peak<=4,"limit parallel downloads");
        server.image=Png();
        server.home="<link rel=icon href=game.png>";
        before=server.queries;
        await Task.WhenAll(Enumerable.Range(0,5).Select(i=>b.Icon("dev/game",Web,null,None)));
        Check(server.queries==before+2,"coalesce repeated requests");
        server.slow=false;
        string data=Path.Combine(AppDomain.CurrentDomain.BaseDirectory,"Artwork-"+Guid.NewGuid().ToString("N"));
        try {
            var cached=new Artwork(data,client);
            var image=await cached.Icon("dev/game",Web,null,None);
            before=server.queries;
            var reread=await new Artwork(data,client).Icon("dev/game",null,null,None);
            Check(image!=null&&reread!=null&&server.queries==before,"offline cache survives restart");
            server.git="<img src='/dev/game/raw/main/screenshot.png' alt='gameplay'><img src='/dev/game/raw/main/gameplay2.png'>";
            await cached.Stills("dev/game",None);
            var restart=new Artwork(data,client);
            before=server.queries;
            var offline=await restart.InstalledArt("dev/game",None);
            Check(offline.Cover!=null&&offline.Stills.Length==1&&offline.Stills[0].IsFrozen,"offline library cover and screenshots");
            Check(await restart.InstalledIcon("dev/game",()=>null,None)!=null,"offline library icon");
            Check((await restart.InstalledArt("dev/absent",None)).Cover==null&&
                await restart.InstalledIcon("dev/absent",()=>null,None)==null&&server.queries==before,"library never requests missing art");
            server.image=Png(300);server.shotWidth=320;
            await cached.Stills("dev/game",None,true);
            var updated=await cached.InstalledArt("dev/game",None);
            Check(((BitmapSource)updated.Cover).PixelWidth==300&&((BitmapSource)updated.Stills.Single()).PixelWidth==320,
                "startup bypasses warm image and screenshot caches");
            var next=new Artwork(data,client);
            var saved=await next.InstalledArt("dev/game",None);
            Check(((BitmapSource)saved.Cover).PixelWidth==300&&((BitmapSource)saved.Stills.Single()).PixelWidth==320,
                "updated art replaces today's PNG files");
            server.git="";server.image=new byte[4];
            before=server.queries;
            await next.Stills("dev/game",None,true);
            Check(server.queries>before,"every startup checks artwork even without a game update");
            var retained=await new Artwork(data,client).InstalledArt("dev/game",None);
            Check(((BitmapSource)retained.Cover).PixelWidth==300&&((BitmapSource)retained.Stills.Single()).PixelWidth==320,
                "failed refresh preserves the previous installation art");
            Check(!Directory.GetFiles(Path.Combine(data,"Artwork"),"*.tmp").Any(),"no partial cache writes");
        } finally {
            foreach(var suffix in new[]{"icon","cover","shot1","shot2","shot3"})
                File.Delete(Path.Combine(data,"Artwork","dev_game."+suffix+".png"));
            Directory.Delete(Path.Combine(data,"Artwork"));
            Directory.Delete(data);
        }
        before=server.queries;
        var executable=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System),"notepad.exe");
        if(File.Exists(executable)){
            var fromExe=await art().Icon("dev/local",null,executable,None);
            Check(fromExe!=null&&fromExe.IsFrozen&&server.queries==before,"read an exe icon without a web request");
        }
        Console.WriteLine("PlayDock artwork passed "+checks+" checks.");
    }
    static readonly string[] FirstPage={
        "JGRennison/OpenTTD-patches","supertuxkart/stk-code","flareteam/flare-game",
        "endless-sky/endless-sky","luanti-org/luanti","Warzone2100/warzone2100",
        "yairm210/Unciv","redeclipse/base","crawl/crawl"
    };
    static async Task Live(bool featured) {
        if(featured){
            var folder=Path.Combine(AppDomain.CurrentDomain.BaseDirectory,"Live-"+Guid.NewGuid().ToString("N"));
            var projects=new Artwork(folder);
            Console.WriteLine(folder);
            var checks=await Task.WhenAll(FirstPage.Select(async repo=>{
                var preview=await projects.Cover(repo,null,null,None) as BitmapSource;
                var icon=await projects.Icon(repo,null,null,None) as BitmapSource;
                var shots=await projects.Stills(repo,None);
                Console.WriteLine(repo+" cover "+Size(preview)+" icon "+Size(icon)+" stills "+shots.Length);
                return preview!=null||icon!=null;
            }));
            Check(checks.All(ok=>ok),"missing project images");
            return;
        }
        var art=new Artwork(null);
        await Task.WhenAll(new[]{
            "pshenok/server-survival https://pshenok.github.io/server-survival/",
            "berkerol/typer https://berkerol.github.io/typer/",
            "jackrugile/elematter-js13k https://js13kgames.com/entries/elematter",
            "mateogalic112/tower-defense https://tower-defense-eight.vercel.app/",
            "Kevin-Liu-01/Princeton-Tower-Defense https://princeton-tower-defense.vercel.app/",
            "szvitek/tower-defense https://szvitek.github.io/tower-defense/",
            "IonMateus/poliguard https://ionmateus.github.io/poliguard/",
            "ChengXu1973/TowerDefense https://chengxu1973.github.io/TowerDefense/bin-release/web/game/index.html",
            "revfactory/tower-defense https://revfactory.github.io/tower-defense/",
            "omat100/towerDefense https://tower-defense-roan-gamma.vercel.app/"
        }.Select(async item=>{
            string[] terms=item.Split(' ');
            var image=await art.Icon(terms[0],terms[1],null,None);
            Console.WriteLine(terms[0]+" "+(image==null?"fallback":image.Width+" x "+image.Height));
        }));
    }
    static string Size(BitmapSource bitmap){
        return bitmap==null?"-":bitmap.PixelWidth+"x"+bitmap.PixelHeight;
    }
    [STAThread]
    public static void Main(string[] args){
        try {
            Run().GetAwaiter().GetResult();
            if(args.Contains("--live"))Live(args.Contains("--featured")).GetAwaiter().GetResult();
        }catch(Exception error){
            Console.Error.WriteLine(error.Message);
            Environment.ExitCode=1;
        }
    }
}
}
