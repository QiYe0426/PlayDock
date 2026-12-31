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
using System.Windows.Shell;
using System.Windows.Interop;
using System.Runtime.InteropServices;
using System.Windows.Shapes;
using Path = System.IO.Path;

[assembly: AssemblyProduct("PlayDock")]
[assembly: AssemblyTitle("PlayDock")]
[assembly: AssemblyVersion("1.1.0.0")]

namespace PlayDock {
internal sealed partial class Shell {
    readonly GameLibrary store;
    const string HomeRepo = "QiYe0426/EmojiRumble";
    const string BundleFolder = @"Games\EmojiRumble";
    const string BundleEntry = "疯狂 emoji 乱斗.exe";
    string BundledTag {get{return bundled.Tag;}}
    const string Site = "https://qiye0426.github.io/EmojiRumble/";
    readonly string data;
    readonly Window win;
    readonly BrandMotion brandMotion;
    readonly List<Game> items = new List<Game>();
    readonly Game bundled;
    readonly JavaScriptSerializer json = new JavaScriptSerializer();
    readonly ItemsControl games;
    readonly ListBox choices;
    readonly GitHubIdentity identity;
    string loadWarning, web, savedIndex;
    readonly TextBox search, repo;
    Game selected, pending;
    string mode;
    Release release;
    CancellationTokenSource task;
    bool busy;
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
    int IndexOfRepo(string id) {return items.FindIndex(g=>Same(g.Repo,id));}
    void Restore(Game game) {
        // A custom bundled entry follows the launcher if its directory moves.
        // Never take the absolute path, version or identity from this record.
        if(IsRumble(game)&&Same(game.Folder,BundleFolder)){
            bundled.Entry=game.Entry;return;
        }
        int index=IndexOfRepo(game.Repo);
        if(index<0){items.Add(game);return;}
        // Keep the user's chosen entry and folder when the bundle catches up.
        var order=UpdateCheck.CompareTags(game.Tag,items[index].Tag);
        if(order>0 || ((order==null || order==0) && items[index]==bundled))items[index]=game;
    }
    string FileIndex { get {return Path.Combine(data, "library.json");} }
    internal Shell(string root, GameLibrary storage,GitHubIdentity account=null,Artwork images=null) {
        store=storage;
        data = root;
        win = (Window)Load("Shell.xaml");
        win.Title="PlayDock  v"+Assembly.GetExecutingAssembly().GetName().Version.ToString(3);
        SetTheme(true);
        brandMotion=new BrandMotion(Find<System.Windows.Shapes.Path>("BrandFace"),Find<System.Windows.Shapes.Path>("BrandTrail"));
        ConnectWindow();
        win.Height=Math.Min(win.Height,SystemParameters.WorkArea.Height);
        win.Width=Math.Min(win.Width,SystemParameters.WorkArea.Width);
        identity=account??new GitHubIdentity(data);
        artwork=images??new Artwork(data);
        store.SetAuthorization(()=>identity.AccessToken, rejected=>{
            identity.InvalidateToken(rejected);
            win.Dispatcher.BeginInvoke(new Action(()=>{AccountSummary();}));
        });
        games=Find<ItemsControl>("Games"); choices=Find<ListBox>("Options");
        search=Find<TextBox>("Search"); repo=Find<TextBox>("Repo");
        bundled=new Game{Repo=HomeRepo, Title="疯狂 emoji 乱斗", Entry=BundleEntry, Tag="v1.6.0",
            Folder=Path.Combine(AppDomain.CurrentDomain.BaseDirectory,BundleFolder)};
        string bundleExe=Path.Combine(bundled.Folder,bundled.Entry);
        if(File.Exists(bundleExe)) {
            var v=FileVersionInfo.GetVersionInfo(bundleExe);
            if(v.FileMajorPart>0)bundled.Tag=String.Format("v{0}.{1}.{2}",v.FileMajorPart,v.FileMinorPart,v.FileBuildPart);
        }
        items.Add(bundled);
        if (File.Exists(FileIndex)) {
            try {
                savedIndex=File.ReadAllText(FileIndex);
                foreach (Game g in json.Deserialize<List<Game>>(savedIndex)) {
                    if(g==null || !Same(g.Repo,Library.ParseRepo(g.Repo)) || String.IsNullOrWhiteSpace(g.Title) || String.IsNullOrWhiteSpace(g.Entry)) continue;
                    Restore(g);
                }
            } catch(Exception e) {
                loadWarning="无法载入游戏库，原文件保持不变。"+e.Message;
            }
        }
        ConnectDiscovery();
        ConnectSettings();
        ConnectPlay();
        ConnectLauncherUpdate();
        Btn("Find").Click+=async (s,e)=>await Fetch();
        Btn("Confirm").Click+=async (s,e)=>await Accept();
        Btn("Cancel").Click+=(s,e)=>Dismiss();
        Btn("ClosePane").Click+=(s,e)=>Dismiss();
        Btn("Remove").Click+=(s,e)=>RemoveGame();
        Btn("CancelUninstall").Click+=(s,e)=>Dismiss();
        Btn("ConfirmUninstall").Click+=async(s,e)=>await Accept();
        win.PreviewKeyDown+=async (s,e)=>{
            if(e.IsRepeat||e.Handled||menuRow!=null)return;
            if(Find<Grid>("Overlay").Visibility!=Visibility.Visible) {
                if(e.Key==Key.Escape && page==Page.Results){e.Handled=true;Navigate(Page.Home);}
                return;
            }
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
        win.Closing+=(s,e)=>{
            if(installingLauncher){e.Cancel=true;return;}
            if(busy){task.Cancel();e.Cancel=true;Text("Warning","正在结束操作，请稍后再关闭。");}
            else StopDiscovery();
        };
        selected=items[0]; Navigate(Page.Home);
    }
    [DllImport("user32.dll")]
    static extern bool InvalidateRect(IntPtr hwnd,IntPtr rect,bool erase);
    bool paintPending;
    void RequestFullPaint() {
        if(paintPending)return;
        paintPending=true;
        // Let layout and the native size change finish. Coalesce notifications,
        // then invalidate this HWND once, without erasing the client area first.
        win.Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Background,new Action(()=>{
            paintPending=false;
            var source=PresentationSource.FromVisual(win) as HwndSource;
            if(source==null||source.IsDisposed||!win.IsVisible||win.WindowState==WindowState.Minimized)return;
            var hwnd=source.Handle;
            if(hwnd!=IntPtr.Zero)InvalidateRect(hwnd,IntPtr.Zero,false);
        }));
    }
    IntPtr OnDisplayChange(IntPtr hwnd,int message,IntPtr wParam,IntPtr lParam,ref bool handled) {
        const int WM_EXITSIZEMOVE=0x232, WM_DISPLAYCHANGE=0x7E, WM_DPICHANGED=0x2E0, WM_DWMCOMPOSITIONCHANGED=0x31E;
        if(message==WM_EXITSIZEMOVE || message==WM_DISPLAYCHANGE || message==WM_DPICHANGED || message==WM_DWMCOMPOSITIONCHANGED)
            RequestFullPaint();
        return IntPtr.Zero;
    }
    void ConnectWindow() {
        // WindowChrome passes the uniform corner size to a native region as
        // an ellipse diameter. Keep this in sync with the visible inset rim.
        double diameter=Find<Border>("WindowRim").CornerRadius.TopLeft*2;
        WindowChrome.SetWindowChrome(win,new WindowChrome{
            CaptionHeight=60,ResizeBorderThickness=new Thickness(6),
            GlassFrameThickness=new Thickness(0),CornerRadius=new CornerRadius(diameter),UseAeroCaptionButtons=false
        });
        win.SourceInitialized+=(s,e)=>{
            var source=HwndSource.FromHwnd(new WindowInteropHelper(win).Handle);
            // Keep WPF's device selection. The opaque target and full repaint
            // on transition still recover lost contents on either renderer.
            source.CompositionTarget.BackgroundColor=((SolidColorBrush)win.Resources["bg"]).Color;
            source.AddHook(ConstrainMaximize);
            source.AddHook(DismissMenusOnCaption);
            source.AddHook(OnDisplayChange);
            source.AddHook(brandMotion.OnWindowMessage);
        };
        win.ContentRendered+=(s,e)=>RequestFullPaint();
        win.Activated+=(s,e)=>RequestFullPaint();
        win.Deactivated+=(s,e)=>RequestFullPaint();
        win.Closed+=(s,e)=>brandMotion.Stop();
        win.AddHandler(Mouse.PreviewMouseDownEvent,new MouseButtonEventHandler(DismissAccountOutside),true);
        foreach(var name in new[]{"Home","LibraryTab","SettingsTab","Account","WindowButtons","Overlay","AccountMenu"})
            WindowChrome.SetIsHitTestVisibleInChrome(Find<UIElement>(name),true);
        var minimize=Btn("Minimize");
        minimize.PreviewMouseLeftButtonDown+=(s,e)=>brandMotion.StatePulse(WindowState.Minimized);
        minimize.PreviewKeyDown+=(s,e)=>{
            if(!e.IsRepeat && (e.Key==Key.Enter||e.Key==Key.Space))brandMotion.StatePulse(WindowState.Minimized);
        };
        minimize.Click+=(s,e)=>SystemCommands.MinimizeWindow(win);
        Btn("Maximize").Click+=(s,e)=>{
            if(win.WindowState==WindowState.Maximized)SystemCommands.RestoreWindow(win);
            else SystemCommands.MaximizeWindow(win);
        };
        win.StateChanged+=(s,e)=>{
            bool max=win.WindowState==WindowState.Maximized;
            Show("WindowRim",!max);
            if(win.WindowState==WindowState.Minimized)brandMotion.Stop();
            else {
                RequestFullPaint();
                brandMotion.StatePulse(win.WindowState);
            }
            Find<System.Windows.Shapes.Path>("FrameIcon").Data=Geometry.Parse(max?
                "M0 4 H9 V13 H0Z M3 4 V1 H12 V10 H9":"M1 1 H12 V12 H1Z");
            var title=max?"还原":"最大化";
            Btn("Maximize").ToolTip=title;
            System.Windows.Automation.AutomationProperties.SetName(Btn("Maximize"),title);
        };
        Btn("CloseWindow").Click+=(s,e)=>win.Close();
        Text("BuildInfo",win.Title);
    }
    void DismissAccountOutside(object sender,MouseButtonEventArgs e) {
        if(!AccountOpen)return;
        var target=e.OriginalSource as DependencyObject;
        while(target!=null){
            if(target==Btn("Account")||target==Find<Border>("AccountMenu"))return;
            target=target is Visual?VisualTreeHelper.GetParent(target):LogicalTreeHelper.GetParent(target);
        }
        Show("AccountMenu",false);
    }
    // The draggable part of our title bar receives native non-client clicks.
    IntPtr DismissMenusOnCaption(IntPtr hwnd,int message,IntPtr wParam,IntPtr lParam,ref bool handled) {
        const int WM_NCLBUTTONDOWN=0xA1, WM_NCRBUTTONDOWN=0xA4, WM_NCMBUTTONDOWN=0xA7;
        if(message==WM_NCLBUTTONDOWN||message==WM_NCRBUTTONDOWN||message==WM_NCMBUTTONDOWN){
            if(AccountOpen)Show("AccountMenu",false);
            ClosePlayMenu();
        }
        return IntPtr.Zero;
    }
    // A borderless window otherwise extends under the taskbar on secondary monitors.
    [StructLayout(LayoutKind.Sequential)]
    struct MinMaxInfo {
        public System.Drawing.Point Reserved, MaxSize, MaxPosition, MinTrackSize, MaxTrackSize;
    }
    static IntPtr ConstrainMaximize(IntPtr hwnd,int message,IntPtr wParam,IntPtr lParam,ref bool handled) {
        if(message==0x0024) { // WM_GETMINMAXINFO uses physical pixels relative to this monitor.
            var screen=System.Windows.Forms.Screen.FromHandle(hwnd);
            var work=screen.WorkingArea;
            var info=(MinMaxInfo)Marshal.PtrToStructure(lParam,typeof(MinMaxInfo));
            info.MaxPosition=new System.Drawing.Point(work.Left-screen.Bounds.Left,work.Top-screen.Bounds.Top);
            info.MaxSize=new System.Drawing.Point(work.Width,work.Height);
            Marshal.StructureToPtr(info,lParam,false);
        }
        return IntPtr.Zero;
    }
    bool CanEdit() {
        if(loadWarning==null)return true;
        Text("Status",loadWarning);return false;
    }
    static readonly string[] Hues={"#6558AC","#A34465","#207C7F","#A0592D","#37699B","#52753D"};
    string LaunchFolder(Game g) {return store.EntryFolder(g,g==bundled);}
    string Locate(Game g) {return store.LaunchPath(g,g==bundled);}
#if QA
    Func<string,bool> testOpen;
#endif
    bool Open(string file,string cwd) {
#if QA
        if(testOpen!=null)return testOpen(file);
#endif
        try {var psi=new ProcessStartInfo(file){UseShellExecute=true};if(cwd!=null)psi.WorkingDirectory=cwd;Process.Start(psi);return true;}
        catch(Exception ex){Text("Status","打开失败。"+ex.Message);return false;}
    }
    void LaunchFailed(Game game) {
        const string message="启动失败。请点击「启动位置」重新选择游戏主程序或网页文件，再保存设置。";
        if(!CanEdit()){Text("Status","启动失败，请在「管理」中更改启动位置。"+loadWarning);return;}
        Text("Status","");
        Manage(game);
        var warning=Find<TextBlock>("Warning").Text;
        Text("Warning",String.IsNullOrEmpty(warning)?message:
            "启动失败，请检查启动位置。"+(game==bundled?"请重新解压完整的 PlayDock。":"游戏目录不可用时，请重新下载。"));
        Btn("PickEntry").Focus();
    }
    void Launch() {
        var game=selected;
        bool started;
        try {
            string file=Locate(game);
            Text("Status","正在启动 "+game.Title+" …");
            started=Open(file,Path.GetDirectoryName(file));
        }catch{started=false;}
        if(started)RecordPlay(game);else LaunchFailed(game);
    }
    void CheckIndex() {
        var disk=File.Exists(FileIndex)?File.ReadAllText(FileIndex):null;
        if(disk!=savedIndex||loadWarning!=null)
            throw new IOException("游戏库已在其他窗口更改。请重新打开 PlayDock 再试。");
    }
    void Save() {
        Directory.CreateDirectory(data);
        using(File.Open(Path.Combine(data,"library.lock"),FileMode.OpenOrCreate,FileAccess.Write,FileShare.None)){
            CheckIndex();
            string tmp=Path.Combine(data,Guid.NewGuid().ToString("N")+".tmp");
            var saved=items.Where(g=>g!=bundled).ToList();
            if(!Same(bundled.Entry,BundleEntry))
                saved.Add(new Game{Repo=HomeRepo,Title=bundled.Title,Folder=BundleFolder,Entry=bundled.Entry});
            var next=json.Serialize(saved);
            try {
                File.WriteAllText(tmp,next);
                if(File.Exists(FileIndex))File.Replace(tmp,FileIndex,null);else File.Move(tmp,FileIndex);
                savedIndex=next;
            }finally{if(File.Exists(tmp))File.Delete(tmp);}
        }
    }
    void BeginPane(string title,string hint) {
        Show("LauncherChanges",false);
        Show("Hint",!String.IsNullOrEmpty(hint));Show("RenameLabel",false);Show("PickEntry",false);
        Show("UninstallPanel",false);Show("PaneContent",true);
        Find<TextBlock>("Note").SetResourceReference(TextBlock.ForegroundProperty,"fg");
        Find<UIElement>("MainPanel").IsEnabled=false;
        Show("AccountMenu",false);Show("VerifyPanel",false);
        Show("Overlay",true);
        Show("PathPanel",false);Show("Cancel",true);
        Btn("Cancel").Content="取消";
        Find<TextBox>("InstallPath").Clear();
        Find<ScrollViewer>("PaneScroll").ScrollToHome();
        Btn("ClosePane").Focus();
        Text("Heading",title);Text("Hint",hint);Text("Warning","");Text("Note","");
        Show("Lookup",false);Show("Remove",false);Show("Rename",false);Show("Progress",false);
        Show("Confirm",false);Show("SkipUpdate",false);
        choices.Items.Clear();
        release=null;pending=null;
    }
    void Dismiss() {
        if(installingLauncher)return;
        if (busy) { task.Cancel();return; }
        if(mode=="uninstall"){
            mode="manage";Show("UninstallPanel",false);Show("PaneContent",true);
            Btn("Remove").Focus();return;
        }
        Show("Overlay",false);
        Find<UIElement>("MainPanel").IsEnabled=true;
        mode=null;release=null;pending=null;web=null;
    }
    void InvalidateRelease() {
        release=null;Show("PathPanel",false);choices.Items.Clear();Show("Confirm",false);Text("Note","");Text("Warning","");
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
        Find<StackPanel>("PathPanel").IsEnabled=Btn("Remove").IsEnabled=Find<TextBox>("Rename").IsEnabled=!value;
        Btn("Find").IsEnabled=Btn("Confirm").IsEnabled=choices.IsEnabled=repo.IsEnabled=!value;
        Btn("PickEntry").IsEnabled=!value;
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
            PresentRelease();
        } catch(OperationCanceledException){Text("Note","查询已取消或超时。");}
          catch(Exception e){Text("Note","查询失败");Text("Warning",e.Message);}
        finally{SetBusy(false);}
    }

    void ShowInstall(Release offer) {
        mode="add";
        BeginPane(Local(offer.Repo)==null?"安装游戏":"更新游戏","核对作者和发行附件，选择本次安装位置。下载完成后还需确认启动文件。");
        release=offer;
        PresentRelease();
    }
    void PresentRelease() {
        var installed=items.FirstOrDefault(x=>Same(x.Repo,release.Repo));
        var order=installed==null?null:UpdateCheck.CompareTags(release.Tag,installed.Tag);
        bool intact=false;
        if(order==0 && IsRumble(installed)){
            try{Locate(installed);intact=true;}catch(IOException){}catch(UnauthorizedAccessException){}catch(InvalidDataException){}
        }
        if(order<0 || intact) {
            Text("Note",order==0?"已是最新版本 "+installed.Tag+"，无需重复安装。":
                "本机版本 "+installed.Tag+" 高于 GitHub 上的 "+release.Tag+"，已保留本机版本。");
            release=null;
            return;
        }
        if(release.Assets.Count==0)throw new InvalidDataException("该版本没有支持的游戏附件。");
        Text("Note",release.Repo+"   ·   "+release.Tag+(installed==null?"":Same(installed.Tag,release.Tag)?"   ·   已是该版本，可重新安装":"   ·   当前 "+installed.Tag));
        foreach(var a in release.Assets) {
            var size=a.Size==0?"大小未知":a.Size<1024?a.Size+" B":a.Size<1048576?(a.Size/1024.0).ToString("0.#")+" KB":(a.Size/1048576.0).ToString("0.##")+" MB";
            var item=new TextBlock{Text=a.Name+"    ·    "+(a.EstimatedSize?"约 ":"")+size,
                FontSize=13,TextTrimming=TextTrimming.CharacterEllipsis,Foreground=(Brush)win.Resources["fg"]};
            item.ToolTip=a.Name;choices.Items.Add(item);
        }
        int best=Featured.PreferredAsset(release);
        if(best<0)best=release.Assets.FindIndex(a=>a.Name.EndsWith(".zip",StringComparison.OrdinalIgnoreCase)&&
            System.Text.RegularExpressions.Regex.IsMatch(a.Name,@"(^|[_.-])win(dows|64)?([_.-]|$)",System.Text.RegularExpressions.RegexOptions.IgnoreCase));
        if(best<0 && Same(release.Repo,HomeRepo))best=release.Assets.FindIndex(a=>Same(a.Name,"EmojiRumble.html"));
        choices.SelectedIndex=Math.Max(0,best);
        Btn("Confirm").Content="下载并安装";Show("Confirm",true);
        SetPath(installed==null||installed==bundled?store.DefaultRoot:store.RootFor(installed));
    }
    async Task Accept() {
        if(busy)return;
        if(mode=="launcher"){await InstallLauncherUpdate();return;}
        if(mode=="uninstall"){await Uninstall();return;}
        if(mode=="web"){var address=web;var target=pending;Dismiss();if(Open(address,null))await CheckWebLaunch(target);return;}
        if(mode=="upgrade"){var offer=release;Dismiss();ShowInstall(offer);return;}
        if(mode=="account"){await SignIn();return;}
        if(mode=="default"){
            try{
                store.SetDefaultRoot(Same(ChosenPath,store.BuiltinRoot)?null:ChosenPath);
                Dismiss();Text("DefaultInfo",store.DefaultRoot);Text("Status","已更新默认安装位置。");
            }catch(Exception ex){Text("Warning",ex.Message);}
            return;
        }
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
            try {game=await store.Install(release,asset,progress,current.Token,ChosenPath);}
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
        if(mode=="manage" && pending!=null)await SaveGame();
    }
    void Commit(Game next) {
        store.LaunchPath(next);
        int old=IndexOfRepo(next.Repo);
        Game prev=old>=0?items[old]:null;
        if(prev!=null)items[old]=next;else items.Add(next);
        try{Save();}
        catch{if(prev!=null)items[old]=prev;else items.Remove(next);throw;}
        if(prev!=null&&!Same(prev.Tag,next.Tag))updates.Remove(prev.Repo);
        selected=next;
        if(prev==null||!Same(prev.Tag,next.Tag))CacheInstalledArt(next);
    }
    void Manage(Game g) {
        mode="manage";
        bool builtin=g==bundled;
        bool installed=items.Contains(g);
        BeginPane(builtin?"管理内置游戏":installed?"管理游戏":"确认启动文件",
            builtin?"选择新的安装位置后，将复制到新目录并从那里启动。随包副本会保留。":
            installed?"":"安装文件已保存。选择主程序或网页入口，确认后会添加到游戏库。");
        pending=g;
        Show("Remove",!builtin&&installed);Show("Cancel",false);
        Show("Rename",!builtin);Show("RenameLabel",!builtin);
        Find<TextBox>("Rename").Text=g.Title;
        Text("Note","启动位置");
        Find<TextBlock>("Note").SetResourceReference(TextBlock.ForegroundProperty,"sub");
        SetPath(builtin?g.Folder:store.RootFor(g));
        Show("PickEntry",true);
        ShowEntry();
        try {
            string[] names=store.Entries(g,builtin);
            if(IsRumble(g))names=names.Where(file=>!Same(Path.GetFileName(file),"角色数据.html")).ToArray();
            foreach(string file in names) choices.Items.Add(file);
            choices.SelectedIndex=Array.FindIndex(names,name=>Same(name,g.Entry));
            if(!installed&&choices.SelectedIndex<0&&IsRumble(g))choices.SelectedIndex=Array.FindIndex(names,
                name=>Same(Path.GetFileName(name),BundleEntry)||Same(Path.GetFileName(name),"EmojiRumble.exe"));
            if(!installed&&choices.SelectedIndex<0&&names.Length==1)choices.SelectedIndex=0;
            ShowEntry();
            Show("Confirm",true);
        }catch(Exception e){Text("Warning",e.Message);}
    }
    void RemoveGame(){
        if(busy||mode!="manage"||pending==null||pending==bundled||!items.Contains(pending))return;
        mode="uninstall";
        Text("UninstallTitle","卸载「"+pending.Title+"」？");
        Text("UninstallMessage","将删除下方目录及其中的存档和修改。请先退出游戏，并备份需要保留的文件。"+
             (IsRumble(pending)?"卸载后仍可使用内置 "+BundledTag+"。":""));
        Text("UninstallPath",pending.Folder);
        Show("PaneContent",false);Show("UninstallPanel",true);Btn("CancelUninstall").Focus();
    }
    async Task Uninstall(){
        var game=pending;
        int index=items.IndexOf(game);
        if(game==null||game==bundled||index<0||!CanEdit())return;
        bool restore=IsRumble(game),saved=false;
        string error=null;
        SetBusy(true);
        Btn("ConfirmUninstall").Content="正在卸载…";
        Btn("ConfirmUninstall").IsEnabled=Btn("CancelUninstall").IsEnabled=false;
        try{
            CheckIndex();
            using(var plan=await Task.Run(()=>store.PrepareUninstall(game))){
                task.Token.ThrowIfCancellationRequested();
                if(restore)items[index]=bundled;else items.RemoveAt(index);
                try{Save();saved=true;}
                catch{if(restore)items[index]=game;else items.Insert(index,game);throw;}
                await Task.Run(()=>plan.Commit());
            }
        }catch(OperationCanceledException){error="已取消卸载。";}
         catch(Exception ex){error=ex.Message;}
        finally{
            SetBusy(false);Btn("ConfirmUninstall").Content="确认卸载";
            Btn("ConfirmUninstall").IsEnabled=Btn("CancelUninstall").IsEnabled=true;
        }
        Dismiss();
        if(!saved){Text("Warning","卸载未完成。"+error);return;}
        updates.Remove(game.Repo);
        Dismiss();selected=items[Math.Min(index,items.Count-1)];Navigate(Page.Library);
        Text("Status",error!=null?error:
            restore?"已卸载下载的版本，当前使用内置 "+BundledTag+"。":"已移除并卸载 "+game.Title+"。");
    }
#if QA
    void Snapshot(string file,int width=968,int height=626) {
        var grid=Find<Grid>("Surface");
        grid.Measure(new Size(width,height));grid.Arrange(new Rect(0,0,width,height));grid.UpdateLayout();
        var img=new RenderTargetBitmap(width,height,96,96,PixelFormats.Pbgra32);img.Render(grid);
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
        Navigate(Page.Library);filterBox.Text="QiYe0426";if(shelfList.Items.Count!=1)throw new Exception("author lookup");
        filterBox.Text="empty-query";if(shelfList.Items.Count!=0)throw new Exception("empty");
        filterBox.Clear();
        if(shelfList.Items.Count!=1)throw new Exception("restore");
    }
#endif
    [STAThread]
    static int Main(string[] args){
        string dir=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"PlayDock");
        try{
#if QA
            new Application();
            RunTests(args[0]);
            return 0;
#else
            if(LauncherInstaller.RunHelper(args))return 0;
            string id;
            using(var user=System.Security.Principal.WindowsIdentity.GetCurrent())id=user.User.Value;
            return SingleInstance.Run(@"Local\PlayDock.QiYe0426."+id,()=>new Shell(dir,Library.Store).win);
#endif
        } catch(Exception e){
#if QA
            File.WriteAllText(Path.Combine(args[0],"error.txt"),e.ToString());
#else
            // Let the waiting updater restore the previous version before displaying any error.
            if(!LauncherInstaller.IsRestart(args))MessageBox.Show(e.Message,"无法打开 PlayDock",MessageBoxButton.OK,MessageBoxImage.Warning);
#endif
            return 1;
        }
    }
}
}
