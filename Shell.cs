using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Markup;
using System.Windows.Input;
using System.Windows.Shapes;
using Path = System.IO.Path;

namespace PlayDock {
internal sealed partial class Shell {
    readonly GameLibrary store;
    const string HomeRepo = "QiYe0426/EmojiRumble";
    const string BundledTag = "v1.6.0";
    const string Site = "https://62.234.188.16/emoji-rumble/";
    readonly string data;
    readonly Window win;
    readonly List<Game> items = new List<Game>();
    readonly Game bundled;
    readonly JavaScriptSerializer json = new JavaScriptSerializer();
    readonly ListBox games, choices;
    readonly TextBox search, repo;
    Game selected, pending;
    string mode;
    Release release;
    CancellationTokenSource task;
    bool busy, updatingList;
    static object Load(string name) {
        using (var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(name))
            return XamlReader.Load(stream);
    }
    T Find<T>(string name) where T : class { return (T)win.FindName(name); }
    Button Btn(string name) { return Find<Button>(name); }
    void Text(string name, string value) { var block=Find<TextBlock>(name); block.Text=value; block.ToolTip=value; }
    void Show(string name, bool yes) { Find<UIElement>(name).Visibility = yes ? Visibility.Visible : Visibility.Collapsed; }
    static SolidColorBrush BrushOf(string hex) { return new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex)); }
    static bool Same(string a, string b) {return String.Equals(a,b,StringComparison.OrdinalIgnoreCase);}
    static bool IsRumble(Game game) {return Same(game.Repo,HomeRepo);}
    static Version VersionNumber(string tag) {
        string text=(tag??"").Trim().Split('+')[0];
        if(text.StartsWith("v",StringComparison.OrdinalIgnoreCase))text=text.Substring(1);
        Version v;
        if(!Version.TryParse(text.Contains(".")?text:text+".0",out v))return null;
        return new Version(v.Major,v.Minor,Math.Max(0,v.Build),Math.Max(0,v.Revision));
    }
    static int? CompareTags(string candidate,string current) {
        if(Same(candidate,current))return 0;
        var a=VersionNumber(candidate);
        var b=VersionNumber(current);
        if(a==null || b==null)return null; // Unrelated naming schemes have no numeric order.
        return a.CompareTo(b);
    }
    int IndexOfRepo(string id) {return items.FindIndex(g=>Same(g.Repo,id));}
    void Restore(Game game) {
        int index=IndexOfRepo(game.Repo);
        if(index<0){items.Add(game);return;}
        // A previously installed newer build replaces the packaged tile.
        // Keep a single row even when opening an older library.json.
        var order=CompareTags(game.Tag,items[index].Tag);
        if(order>0 || (order==null && items[index]==bundled))items[index]=game;
    }
    string FileIndex { get {return Path.Combine(data, "library.json");} }
    internal Shell(string root, GameLibrary storage) {
        store=storage;
        data = root;
        win = (Window)Load("Shell.xaml");
        win.MaxHeight = Math.Max(640, SystemParameters.WorkArea.Height);
        win.MaxWidth = Math.Max(930, SystemParameters.WorkArea.Width);
        games=Find<ListBox>("Games"); choices=Find<ListBox>("Options");
        search=Find<TextBox>("Search"); repo=Find<TextBox>("Repo");
        bundled=new Game{Repo=HomeRepo, Title="疯狂 emoji 乱斗", Entry="疯狂 emoji 乱斗.exe", Tag=BundledTag,
            Folder=Path.Combine(AppDomain.CurrentDomain.BaseDirectory,"Games","EmojiRumble")};
        items.Add(bundled);
        string warning=null;
        if (File.Exists(FileIndex)) {
            try {
                foreach (Game g in json.Deserialize<List<Game>>(File.ReadAllText(FileIndex))) {
                    if(g==null || !Same(g.Repo,Library.ParseRepo(g.Repo)) || String.IsNullOrWhiteSpace(g.Title) || String.IsNullOrWhiteSpace(g.Entry)) continue;
                    Restore(g);
                }
            } catch(Exception e) {
                warning="无法载入游戏库，原文件保持不变。"+e.Message;
                Btn("Add").IsEnabled=false;
                Btn("Check").IsEnabled=false;
                Btn("Manage").IsEnabled=false;
            }
        }
        games.SelectionChanged+=(s,e)=> {if(!updatingList && games.SelectedItem!=null) Select((Game)((ListBoxItem)games.SelectedItem).Tag);};
        search.TextChanged+=(s,e)=>Refresh(selected);
        Btn("Add").Click+=(s,e)=>OpenLookup(null);
        Btn("Check").Click+=async (s,e)=>{OpenLookup(selected);await Fetch();};
        Btn("Find").Click+=async (s,e)=>await Fetch();
        Btn("Confirm").Click+=async (s,e)=>await Accept();
        Btn("Manage").Click+=(s,e)=>Manage(selected);
        Btn("Cancel").Click+=(s,e)=>Dismiss();
        Btn("ClosePane").Click+=(s,e)=>Dismiss();
        Btn("Remove").Click+=(s,e)=>RemoveGame();
        Btn("Launch").Click+=(s,e)=>Launch();
        Btn("Web").Click+=(s,e)=>Open(Site,null);
        Btn("OpenData").Click+=(s,e)=>{try {var dir=Directory.CreateDirectory(Path.Combine(data,"Games"));Open(dir.FullName,null);}catch(Exception ex){Text("Status",ex.Message);}};
        Btn("Folder").Click+=(s,e)=>{try{Locate(selected);Open(selected.Folder,null);}catch(Exception ex){Text("Status",ex.Message);}};
        Find<TextBlock>("Source").MouseLeftButtonUp+=(s,e)=>Open("https://github.com/"+Library.ParseRepo(selected.Repo),null);
        win.PreviewKeyDown+=async (s,e)=>{
            if(!Find<Grid>("Overlay").IsVisible || e.IsRepeat)return;
            if(e.Key==Key.Escape){ e.Handled=true;Dismiss();}
            else if (e.Key==Key.Enter && !busy && repo.IsKeyboardFocusWithin){e.Handled=true;await Fetch();}
        };
        repo.TextChanged+=(s,e)=>{ if(!busy && release!=null) InvalidateRelease(); };
        choices.SelectionChanged+=(s,e)=>{
            if(mode=="add" && release!=null && choices.SelectedIndex>=0 && choices.SelectedIndex<release.Assets.Count) {
                var a=release.Assets[choices.SelectedIndex];
                Text("Warning", (String.IsNullOrEmpty(a.Digest) ? "发布页未提供 SHA-256 摘要。" : "安装时将核对发布页提供的 SHA-256 摘要。")+"仅安装你信任的作者发布的文件。");
            }
        };
        win.Closing+=(s,e)=>{if(busy){task.Cancel();e.Cancel=true;Text("Warning","正在结束下载，请稍后再关闭。");}};
        Refresh(items[0]);
        if(warning!=null) Text("Status",warning);
    }
    static string[] Hues = {"#56559A","#9B3C64","#287676","#904C28","#37699B"};
    static string Hue(Game g) {return Hues[(int)((uint)g.Repo.ToLowerInvariant().GetHashCode()%Hues.Length)];}
    static TextBlock Label(string s,int size,string color,bool bold) {
        return new TextBlock{ Text=s,FontSize=size,Foreground=BrushOf(color),FontWeight=bold?FontWeights.DemiBold:FontWeights.Normal,
          TextTrimming=TextTrimming.CharacterEllipsis,VerticalAlignment=VerticalAlignment.Center};
    }
    void Refresh(Game focus) {
        updatingList=true;
        Show("Placeholder",search.Text.Length==0);
        games.Items.Clear();
        var term=search.Text.Trim();
        foreach (var g in items) {
            if ((g.Title+" "+g.Repo).IndexOf(term,StringComparison.OrdinalIgnoreCase)<0)continue;
            var row=new DockPanel();
            bool island=IsRumble(g);
            var badge=new Border{CornerRadius=new CornerRadius(10),Background=BrushOf(island?"#FFD543":Hue(g)),Width=37,Height=37,Margin=new Thickness(0,0,10,0)};
            var letter=Label(island?"😆":StringInfo.GetNextTextElement(g.Title).ToUpperInvariant(),island?25:19,island?"#372044":"#FFFFFF",true);
            if(island)letter.FontFamily=new FontFamily("Segoe UI Emoji");
            letter.HorizontalAlignment=HorizontalAlignment.Center;badge.Child=letter;row.Children.Add(badge);
            var info=new StackPanel();
            info.Children.Add(Label(g.Title,14,"#F6F7FE",true));
            var small=Label(g.Repo.Split('/')[0],12,"#A5ADBF",false);small.Margin=new Thickness(0,3,0,0);info.Children.Add(small);
            row.Children.Add(info);
            var card=new ListBoxItem{Content=row,Tag=g,ToolTip=g.Repo};
            games.Items.Add(card);
            if(g==focus)games.SelectedItem=card;
        }
        if(games.SelectedItem==null && games.Items.Count>0) games.SelectedIndex=0;
        updatingList=false;
        Show("Empty",games.Items.Count==0);
        Text("Count",items.Count+" 款");
        if(games.SelectedItem!=null) Select((Game)((ListBoxItem)games.SelectedItem).Tag);
    }
    void Select(Game g) {
        selected=g;
        bool island=IsRumble(g);
        var art=Find<Viewbox>("Art");
        var banner=Find<Border>("Banner");
        if(island) {
            banner.Background=new LinearGradientBrush(new GradientStopCollection{
                new GradientStop(Colors.MidnightBlue,0),new GradientStop(Color.FromRgb(49,74,171),.5),
                new GradientStop(Color.FromRgb(73,117,236),.78),new GradientStop(Color.FromRgb(119,217,244),1)},new Point(0,1),new Point(1,0));
            art.Child=(UIElement)Load("Rumble.xaml");
        } else {
            banner.Background=new LinearGradientBrush(Color.FromRgb(24,29,49),BrushOf(Hue(g)).Color,10);
            var glyph=Label(StringInfo.GetNextTextElement(g.Title).ToUpperInvariant(),180,"#EFF3FF",true);
            glyph.Margin=new Thickness(60,0,60,20);glyph.Opacity=.30;glyph.FontFamily=new FontFamily("Segoe UI Black");art.Child=glyph;
        }
        Text("Subtitle",island?"EMOJI RUMBLE   /   海岛战场":g.Repo.Split('/')[0]+"    /    GitHub");
        Text("GameTitle",g.Title);
        Text("Tags",island?"2 – 6 人    ·    动作乱斗    ·    单人 / 好友联机":g.Repo+"   ·   "+g.Tag);
        Text("Source",g.Repo+"  ↗");Text("Version",g.Tag);Text("FileName",g.Entry);
        Show("Web",island);
        bool available;
        try {available=File.Exists(Locate(g));} catch {available=false;}
        Btn("Launch").IsEnabled=available;
        Btn("Folder").IsEnabled=available;
        Text("Status",!available?"找不到启动文件，请检查安装目录或重新安装。":island?
            "好友联机由服务器计算对局，单人乱斗可离线游玩。":"已安装到本机  ·  "+g.Folder);
    }
    string Locate(Game g) {
        if(g!=bundled) return store.LaunchPath(g);
        string full=Path.Combine(bundled.Folder,bundled.Entry);
        if(!File.Exists(full))throw new FileNotFoundException("请将整个压缩包解压后打开启动器。");
        return full;
    }
    void Open(string file,string cwd) {
        try {var psi=new ProcessStartInfo(file){UseShellExecute=true};if(cwd!=null)psi.WorkingDirectory=cwd;Process.Start(psi);}
        catch(Exception ex){Text("Status","打开失败。"+ex.Message);}
    }
    void Launch() {
        try {string file=Locate(selected);
            Text("Status","正在启动 "+selected.Title+" …");
            Open(file,Path.GetDirectoryName(file));
        } catch(Exception e){Text("Status",e.Message);}
    }
    void Save() {
        Directory.CreateDirectory(data);
        string tmp=Path.Combine(data,Guid.NewGuid().ToString("N")+".tmp");
        File.WriteAllText(tmp,json.Serialize(items.Where(g=>g!=bundled).ToList()));
        if(File.Exists(FileIndex)) File.Replace(tmp,FileIndex,null); else File.Move(tmp,FileIndex);
    }
    void BeginPane(string title,string hint) {
        Find<UIElement>("Nav").IsEnabled=Find<UIElement>("Details").IsEnabled=false;
        Show("Overlay",true);
        Text("Heading",title);Text("Hint",hint);Text("Warning","");Text("Note","");
        Show("Lookup",false);Show("Remove",false);Show("Rename",false);Show("Progress",false);
        Show("Confirm",false);
        choices.Items.Clear();
        release=null;pending=null;
    }
    void Dismiss() {
        if (busy) { task.Cancel();return; }
        Show("Overlay",false);
        Find<UIElement>("Nav").IsEnabled=Find<UIElement>("Details").IsEnabled=true;
        mode=null;release=null;pending=null;
    }
    void InvalidateRelease() {
        release=null;choices.Items.Clear();Show("Confirm",false);Text("Note","");Text("Warning","");
    }
    void OpenLookup(Game g) {
        mode="add";
        BeginPane(g==null?"从 GitHub 添加游戏":"检查游戏更新","粘贴公开仓库链接，或输入「作者/仓库名」。选择最新正式版中的 Windows ZIP、独立 EXE 或单文件 HTML。");
        Show("Lookup",true);
        repo.Text=g==null?"":g.Repo; repo.IsReadOnly=g!=null;
        if(g==null) {repo.Focus();Text("Note","例如  owner/my-game");}
    }
    void SetBusy(bool value) {
        busy=value;
        if(value) {task=new CancellationTokenSource();Text("Warning","");}
        else if(task!=null){task.Dispose();task=null;}
        Btn("Cancel").Content=value?"停止":"取消";
        Btn("Find").IsEnabled=Btn("Confirm").IsEnabled=choices.IsEnabled=repo.IsEnabled=!value;
        Show("Progress",value);
        var bar=Find<ProgressBar>("Progress");bar.Value=0;bar.IsIndeterminate=value;
    }
    async Task Fetch() {
        if(busy)return;
        InvalidateRelease();SetBusy(true);
        Text("Note","正在查询 GitHub Releases …");
        try {
            string id=Library.ParseRepo(repo.Text);
            release=await store.Latest(id,task.Token);
            var installed=items.FirstOrDefault(x=>Same(x.Repo,release.Repo));
            var order=installed==null?null:CompareTags(release.Tag,installed.Tag);
            if(order<0 || (order==0 && IsRumble(installed))) {
                Text("Note",order==0?"已是最新版本 "+installed.Tag+"，无需重复安装。":
                    "本机版本 "+installed.Tag+" 高于 GitHub 上的 "+release.Tag+"，已保留本机版本。");
                release=null;
                return;
            }
            if(release.Assets.Count==0)throw new InvalidDataException("该版本没有支持的游戏附件。");
            Text("Note",release.Repo+"   ·   "+release.Tag+(installed==null?"":Same(installed.Tag,release.Tag)?"   ·   已是该版本，可重新安装":"   ·   当前 "+installed.Tag));
            foreach(var a in release.Assets) {
                var item=Label(a.Name+"    ·    "+(a.EstimatedSize?"约 ":"")+(a.Size/1048576.0).ToString("0.##")+" MB",13,"#F7F9FF",false);
                item.ToolTip=a.Name;choices.Items.Add(item);
            }
            int best=Same(release.Repo,HomeRepo)?release.Assets.FindIndex(a=>Same(a.Name,"EmojiRumble-Windows.zip")):-1;
            if(best<0)best=release.Assets.FindIndex(a=>a.Name.EndsWith(".zip",StringComparison.OrdinalIgnoreCase)&&
                System.Text.RegularExpressions.Regex.IsMatch(a.Name,@"(^|[_.-])win(dows|64)?([_.-]|$)",System.Text.RegularExpressions.RegexOptions.IgnoreCase));
            if(best<0 && Same(release.Repo,HomeRepo))best=release.Assets.FindIndex(a=>Same(a.Name,"EmojiRumble.html"));
            choices.SelectedIndex=Math.Max(0,best);
            Btn("Confirm").Content="下载并安装";Show("Confirm",true);
        } catch(OperationCanceledException){Text("Note","查询已取消或超时。");}
          catch(Exception e){Text("Note","查询失败");Text("Warning",e.Message);}
        finally{SetBusy(false);}
    }

    async Task Accept() {
        if(busy)return;
        if(mode=="add"){
            int index=choices.SelectedIndex;
            if(release==null || index<0 || index>=release.Assets.Count)return;
            var asset=release.Assets[index];
            SetBusy(true);
            var current=task;
            Text("Note","准备下载 "+asset.Name);
            var progress=new Progress<double>(p=>{
                if(!busy || task!=current)return;
                var bar=Find<ProgressBar>("Progress");
                bar.IsIndeterminate=false;bar.Value=p;
                Text("Note",(p<.8?"正在下载":"正在整理文件")+"  "+p.ToString("0%")+"   ·   "+asset.Name);
            });
            Game game=null;
            try {game=await store.Install(release,asset,progress,current.Token);}
            catch(OperationCanceledException){Text("Note","安装已取消或超时。");}
            catch(Exception e) {Text("Note","安装未完成。"); Text("Warning",e.Message);}
            finally {SetBusy(false);}
            if(game!=null) {
                var previous=items.Find(g=>Same(g.Repo,game.Repo));
                if(previous!=null)game.Title=previous.Title;
                Manage(game);
            }
            return;
        }
        if(mode!="manage" || pending==null)return;
        if(pending==bundled){Dismiss();return;}
        var title=Find<TextBox>("Rename").Text.Trim();
        if(choices.SelectedItem==null || title.Length==0){Text("Warning","请输入名称并选择一个启动文件。");return;}
        var next=new Game {Title=title,Repo=pending.Repo,Entry=(string)choices.SelectedItem,
            Folder=pending.Folder,Hash=pending.Hash,Tag=pending.Tag};
        try {
            store.LaunchPath(next);
            int old=IndexOfRepo(next.Repo);
            Game prev=old>=0?items[old]:null;
            if(prev!=null)items[old]=next;else items.Add(next);
            try{Save();}
            catch{if(prev!=null)items[old]=prev;else items.Remove(next);throw;}
            Dismiss();search.Clear();Refresh(next);games.ScrollIntoView(games.SelectedItem);
            Text("Status","已保存 "+next.Title+"。点击「开始游戏」即可启动。");
        }catch(Exception e){Text("Warning",e.Message);}
    }
    void Manage(Game g) {
        mode="manage";
        bool builtin=g==bundled;
        bool installed=items.Contains(g);
        BeginPane(builtin?"游戏信息":installed?"管理游戏":"确认启动文件",
            builtin?"随启动器提供的服务器版。使用「游戏目录」查看玩法、角色数据和许可。":
            installed&&IsRumble(g)?"移出后将恢复内置 "+BundledTag+"，已下载的文件仍会保留。":
            installed?"修改显示名称或选择要打开的文件。移出游戏库后，安装文件仍会保留。":"安装文件已保存。选择主程序或网页入口，确认后会添加到游戏库。");
        pending=g;
        Show("Remove",!builtin&&installed);
        Show("Rename",!builtin);
        Find<TextBox>("Rename").Text=g.Title;
        Text("Note",g.Repo+"   ·   "+g.Tag);
        if(!builtin)Text("Warning","本地附件 SHA-256   "+g.Hash);
        try {
            string[] names=builtin?new[]{g.Entry}:store.Entries(g);
            if(IsRumble(g))names=names.Where(file=>!Same(Path.GetFileName(file),"角色数据.html")).ToArray();
            foreach(string file in names) choices.Items.Add(file);
            choices.SelectedIndex=Array.FindIndex(names,name=>Same(name,g.Entry));
            if(choices.SelectedIndex<0 && IsRumble(g))choices.SelectedIndex=Array.FindIndex(names,
                name=>Same(Path.GetFileName(name),bundled.Entry)||Same(Path.GetFileName(name),"EmojiRumble.exe"));
            if(choices.SelectedIndex<0 && names.Length==1)choices.SelectedIndex=0;
            Btn("Confirm").Content=builtin?"知道了":"保存到游戏库";
            Show("Confirm",true);
        }catch(Exception e){Text("Warning",e.Message);}
    }
    void RemoveGame(){
        if(busy || pending==null || pending==bundled)return;
        int i=items.IndexOf(pending);
        if(i<0)return;
        bool restore=IsRumble(pending);
        if(restore)items[i]=bundled;else items.RemoveAt(i);
        try{Save();}
        catch(Exception e){if(restore)items[i]=pending;else items.Insert(i,pending);Text("Warning",e.Message);return;}
        Dismiss();search.Clear();Refresh(items[0]);
        Text("Status",restore?"已恢复内置 "+BundledTag+"，下载的文件仍保留在本机。":"已移出游戏库，原安装目录已保留。");
    }
#if QA
    void Snapshot(string file) {
        var grid=Find<Grid>("Surface");
        grid.Measure(new Size(1080,690));grid.Arrange(new Rect(0,0,1080,690));grid.UpdateLayout();
        var img=new RenderTargetBitmap(1080,690,96,96,PixelFormats.Pbgra32);img.Render(grid);
        var enc=new PngBitmapEncoder();enc.Frames.Add(BitmapFrame.Create(img));
        using(var fs=File.Create(file)){enc.Save(fs);}
    }
    void Smoke(string dir) {
        Locate(bundled);
        Snapshot(Path.Combine(dir,"library.png"));
        OpenLookup(null);
        Snapshot(Path.Combine(dir,"add.png"));
        Dismiss();
        Manage(bundled);
        Snapshot(Path.Combine(dir,"info.png"));
        Dismiss();
        search.Text="QiYe0426";if(games.Items.Count!=1)throw new Exception("author lookup");
        search.Text="empty-query";if(games.Items.Count!=0)throw new Exception("empty");
        search.Clear();
        if(games.Items.Count!=1)throw new Exception("restore");
    }
#endif
    [STAThread]
    static int Main(string[] args){
        string dir=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"PlayDock");
        try{
            var app=new Application();
#if QA
            RunTests(args[0]);
            return 0;
#else
            var ui=new Shell(dir,Library.Store);
            return app.Run(ui.win);
#endif
        } catch(Exception e){
#if QA
            File.WriteAllText(Path.Combine(args[0],"error.txt"),e.ToString());
#else
            MessageBox.Show(e.Message,"无法打开 PlayDock",MessageBoxButton.OK,MessageBoxImage.Warning);
#endif
            return 1;
        }
    }
}
}
