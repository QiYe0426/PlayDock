using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Effects;
using System.Windows.Threading;
using System.Web.Script.Serialization;
namespace PlayDock {
internal sealed partial class Shell {
    static Button RowButton(System.Windows.DependencyObject parent,string tag,string id) {
        var button=parent as Button;
        var row=button==null?null:button.DataContext as Row;
        if(row!=null && (string)button.Tag==tag && row.Source.EndsWith("/"+id))return button;
        for(int index=0;index<System.Windows.Media.VisualTreeHelper.GetChildrenCount(parent);index++){
            var match=RowButton(System.Windows.Media.VisualTreeHelper.GetChild(parent,index),tag,id);
            if(match!=null)return match;
        }
        return null;
    }
    void ClickRow(string tag,string id){
        Find<Grid>("Surface").UpdateLayout();
        var button=RowButton(games,tag,id);
        if(button==null||!button.IsEnabled)throw new Exception("row action unavailable "+tag+" "+id);
        button.RaiseEvent(new System.Windows.RoutedEventArgs(Button.ClickEvent));
    }
    void Click(string name){
        var button=Btn(name);
        if(button.Visibility!=Visibility.Visible||!button.IsEnabled)throw new Exception("action unavailable "+name);
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
    }
    Rect Bounds(FrameworkElement element){
        return new Rect(element.TranslatePoint(new Point(),Find<Grid>("Surface")),element.RenderSize);
    }
    void CheckWindowSurface(){
        // Initialize a real target without showing another window on the desktop.
        win.ContentRendered-=OnFirstRender;
        win.Loaded-=FirstDiscovery;
        win.ShowInTaskbar=false;win.ShowActivated=false;
        win.WindowStartupLocation=WindowStartupLocation.Manual;
        win.Left=-30000;win.Top=-30000;
        win.Show();
        var handle=new System.Windows.Interop.WindowInteropHelper(win).Handle;
        var target=System.Windows.Interop.HwndSource.FromHwnd(handle).CompositionTarget;
        var background=(System.Windows.Media.SolidColorBrush)Find<Grid>("Surface").Background;
        var rim=Find<Border>("WindowRim");
        var chrome=System.Windows.Shell.WindowChrome.GetWindowChrome(win);
        var failures=new List<string>();
        if(win.AllowsTransparency||win.Opacity!=1||background.Color.A!=255||
           target.BackgroundColor!=background.Color||target.RenderMode!=System.Windows.Interop.RenderMode.Default)
            failures.Add("opaque accelerated surface not initialized");
        if(chrome.CornerRadius.TopLeft<=0||rim==null||rim.IsHitTestVisible||rim.BorderThickness.Left<=0)
            failures.Add("missing rounded, non-interactive window outline");
        win.Close();
        if(failures.Count>0)throw new Exception(String.Join(", ",failures));
    }
    void CheckBrandMotion(){
        var face=Find<System.Windows.Shapes.Path>("BrandFace");
        var trail=Find<System.Windows.Shapes.Path>("BrandTrail");
        var resting=face.Data.Bounds;
        var foot=trail.Data.Bounds;
        var brand=Bounds(Find<Viewbox>("Brand"));
        var navigation=Bounds(Btn("Home"));
        if(brand.Right>navigation.Left||resting.Width<30||foot.IsEmpty)throw new Exception("missing or crowded brand");
        foreach(int side in new[]{1,2,3,4,5,6,7,8}){
            var delta=new Vector(side==3||side==6?0:80,side<3?0:65);
            var initial=face.Data;
            brandMotion.Drag(side,delta);
            if(face.Data!=initial||face.Data.Bounds!=resting)throw new Exception("drawing during resize");
            brandMotion.Release();
            for(int i=0;i<5;i++)brandMotion.Step(1.0/60);
            Find<Grid>("Surface").UpdateLayout();
            var moved=face.Data.Bounds;
            if((delta.X>0 && moved.Width<=resting.Width)||(delta.Y>0 && moved.Height<=resting.Height)||
               trail.Data.Bounds==foot||moved.Right>=39.4||brand!=Bounds(Find<Viewbox>("Brand"))||navigation!=Bounds(Btn("Home")))
                throw new Exception("missing post-resize bounce or layout shift on edge "+side);
            for(int i=0;i<65;i++)brandMotion.Step(1.0/60);
            if(face.Data.Bounds!=resting||trail.Data.Bounds!=foot)throw new Exception("resize did not settle");
        }
        brandMotion.Move(new Vector(0,0),0);
        brandMotion.Move(new Vector(66,0),.08);
        brandMotion.Move(new Vector(62,0),.1);
        brandMotion.Release();
        brandMotion.Step(.05);
        if(face.Data.Bounds!=resting)throw new Exception("ordinary placement triggered a shake");
        brandMotion.Move(new Vector(0,0),1);
        brandMotion.Move(new Vector(66,0),1.08);
        brandMotion.Move(new Vector(15,0),1.16);
        brandMotion.Step(.05);
        if(face.Data.Bounds!=resting||trail.Data.Bounds!=foot)throw new Exception("premature shake");
        brandMotion.Release();
        brandMotion.Step(.05);
        if(face.Data.Bounds==resting||trail.Data.Bounds==foot)throw new Exception("missing post-move shake");
        brandMotion.Stop();
        if(!SystemParameters.ClientAreaAnimation)return;
        foreach(WindowState state in new[]{WindowState.Maximized,WindowState.Normal,WindowState.Minimized}){
            brandMotion.StatePulse(state);
            brandMotion.Step(.06);
            if(face.Data.Bounds==resting||trail.Data.Bounds==foot)throw new Exception("no brand response to "+state);
            for(int i=0;i<65;i++)brandMotion.Step(1.0/60);
            if(face.Data.Bounds!=resting||trail.Data.Bounds!=foot)throw new Exception("brand did not reset after "+state);
        }
    }
    void CheckNavigationLight(string active){
        foreach(var name in new[]{"Home","LibraryTab","SettingsTab"}){
            var button=Btn(name);
            var glow=button.Template.FindName("Underlight",button) as Grid;
            if(glow==null || !(glow.Background is System.Windows.Media.RadialGradientBrush) ||
               (glow.Visibility==Visibility.Visible)!=(name==active) || button.FocusVisualStyle!=null)
                throw new Exception("unexpected tab glow or focus frame: "+name);
        }
        var tint=Find<Viewbox>("AmbientLayer");
        if(active=="LibraryTab"){
            if(tint.Visibility!=Visibility.Visible||!tint.ClipToBounds||Bounds(tint).Top<Bounds(Btn(active)).Bottom)
                throw new Exception("game art overlaps the navigation background");
        }else if(tint.Visibility==Visibility.Visible)throw new Exception("leftover game artwork");
    }
    void CheckWindowEdges(){
        var surface=Bounds(Find<Grid>("Surface"));
        var content=Bounds(Find<Grid>("MainPanel"));
        if(content!=surface)throw new Exception("unexpected outer frame: "+content+" in "+surface);
        double right=surface.Left;
        foreach(var name in new[]{"Home","LibraryTab","SettingsTab","Account","Minimize","Maximize","CloseWindow"}){
            var button=Bounds(Btn(name));
            if(button.Width<=0||button.Height<=0||button.Left<right||!surface.Contains(button))
                throw new Exception("title bar control hidden, overlapping or clipped: "+name+" "+button);
            right=button.Right;
        }
        if(page==Page.Library){
            var side=Bounds(Find<Border>("LibrarySidebar"));
            if(side.Width<=0||side.Left!=surface.Left||side.Bottom!=surface.Bottom)
                throw new Exception("library sidebar must reach the left and bottom edges: "+side+" in "+surface);
            var play=Bounds(Btn("LibraryPlay"));
            foreach(var part in new[]{"LibraryPlayIcon","LibraryPlayLabel"}){
                var element=Find<FrameworkElement>(part);
                var center=Bounds(element).Top+element.DesiredSize.Height/2;
                if(element.ActualHeight<=0||Math.Abs(center-(play.Top+play.Height/2))>1)
                    throw new Exception("play button content off center: "+part);
            }
        }
    }
    ContentPresenter Card(int index){
        return (ContentPresenter)games.ItemContainerGenerator.ContainerFromIndex(index);
    }
    void CheckColumns(int columns){
        CheckWindowEdges();
        // At fractional DPI a poster can draw beyond its slot before clipping.
        // Compare the columns assigned by the panel, independent of the artwork.
        Func<int,Rect> slot=i=>System.Windows.Controls.Primitives.LayoutInformation.GetLayoutSlot(Card(i));
        var first=slot(0);
        if(first.Width<130||first.Height<100)throw new Exception("undersized game card "+first);
        for(int i=1;i<games.Items.Count;i++){
            var b=slot(i);
            if(i%columns==0){
                if(Math.Abs(first.X-b.X)>1 || b.Y<slot(i-columns).Bottom-1)
                    throw new Exception("card row did not wrap at "+columns+" columns: "+i+" "+b);
            }else{
                var previous=slot(i-1);
                if(b.X<previous.Right-1||Math.Abs(previous.Y-b.Y)>1)
                    throw new Exception("misaligned cards "+i+" "+previous+" "+b);
            }
        }
    }
    async Task CheckHover(string root){
        Snapshot(Path.Combine(root,"hover-start.png"),1100,700);
        var first=Card(0);
        var template=first.ContentTemplate;
        var tile=(Grid)template.FindName("TileRoot",first);
        var art=(Grid)template.FindName("CardArt",first);
        var info=(FrameworkElement)template.FindName("CardInfo",first);
        var shift=(System.Windows.Media.TranslateTransform)info.RenderTransform;
        Action<bool> hover=inside=>tile.RaiseEvent(new System.Windows.Input.MouseEventArgs(
            System.Windows.Input.Mouse.PrimaryDevice,0){RoutedEvent=inside?UIElement.MouseEnterEvent:UIElement.MouseLeaveEvent});
        hover(true);
        var blur=art.Effect as BlurEffect;
        if(shift.Y<=0||info.Opacity!=0||blur==null||blur.KernelType!=KernelType.Gaussian||blur.Radius!=0)
            throw new Exception("hover must begin below its destination without flashing");
        double partialRadius=0;
        for(int i=0;i<120&&shift.Y>0;i++){
            await Task.Delay(16);
            if(partialRadius==0&&info.Opacity>0&&info.Opacity<1)partialRadius=blur.Radius;
        }
        if(partialRadius<=0||partialRadius>=blur.Radius||blur.Radius<10||art.Effect!=blur||
           info.Opacity!=1||shift.Y!=0||!info.IsHitTestVisible)
            throw new Exception("incomplete reveal");
        Snapshot(Path.Combine(root,"hover-end.png"),1100,700);
        var veil=(FrameworkElement)template.FindName("CardVeil",first);
        if(Bounds(veil)!=Bounds(tile)||veil.Opacity!=1)throw new Exception("hover veil must cover the full tile");
        var play=(Button)template.FindName("CardPlay",first);
        play.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        hover(false);
        await Task.Delay(300);
        Snapshot(Path.Combine(root,"hover-menu.png"),1100,700);
        var panel=Bounds(Find<Border>("PlayPanel"));
        if(menuRow!=first.Content||info.Opacity!=1||art.Effect==null||Math.Abs(Bounds(play).Left-panel.Left)>.01||Math.Abs(Bounds(play).Width-panel.Width)>.01)
            throw new Exception("play menu lost hover or alignment: "+(menuRow==first.Content)+" "+info.Opacity+" "+art.Effect+" "+Bounds(play)+" "+panel);
        Find<Grid>("PlayFlyout").RaiseEvent(new System.Windows.Input.MouseButtonEventArgs(
            System.Windows.Input.Mouse.PrimaryDevice,0,System.Windows.Input.MouseButton.Left){RoutedEvent=UIElement.MouseDownEvent});
        for(int i=0;i<120&&art.Effect!=null;i++)await Task.Delay(16);
        if(menuRow!=null||art.Effect!=null||info.Opacity!=0)throw new Exception("outside click left a stuck card");
        hover(true);
        await Task.Delay(80);
        hover(false);
        await Task.Delay(65);
        hover(true);
        await Task.Delay(40);
        hover(false);
        for(int i=0;i<120&&art.Effect!=null;i++)await Task.Delay(16);
        if(info.IsHitTestVisible||info.Opacity!=0||shift.Y<=0||art.Effect!=null)
            throw new Exception("interrupted hover failed to release the artwork");
    }

    string[] VisibleRepos(){return games.Items.Cast<Row>().Select(row=>row.Repo).ToArray();}
    void AssertNewBatch(string[] previous){
        var next=VisibleRepos();
        if(next.Distinct(StringComparer.OrdinalIgnoreCase).Count()!=10||games.Items.Count!=10||
           previous.Intersect(next,StringComparer.OrdinalIgnoreCase).Any()||
           Find<TextBlock>("MoreLabel").Text!="换十款游戏"||Btn("LoadMore").Visibility!=Visibility.Visible)
            throw new Exception("expected ten distinct replacements");
    }
    void CheckDiscoveryTabs(FakeStore transport){
        var saved=VisibleRepos();
        var expectedPage=page;
        var term=search.Text;
        int requests=transport.searches;
        bool canReturn=Btn("PreviousBatch").IsEnabled;
        foreach(string tab in new[]{"LibraryTab","SettingsTab","Home"}){
            Click(tab);
            Click("Home");
            if(page!=expectedPage||search.Text!=term||!saved.SequenceEqual(VisibleRepos())||
               Btn("PreviousBatch").IsEnabled!=canReturn||transport.searches!=requests||changingGames!=null)
                throw new Exception("tab changed the active game batch or history: "+tab);
        }
    }
    async Task CheckRotation(string root){
        var back=Btn("PreviousBatch");
        if(back==null||back.IsEnabled)throw new Exception("unexpected previous batch on first view");
        var before=VisibleRepos();
        Snapshot(Path.Combine(root,"home-edge.png"),894,660);
        CheckColumns(5);
        var original=Enumerable.Range(0,10).Select(i=>Bounds(Card(i))).ToArray();
        await LoadNextPage();
        AssertNewBatch(before);
        if(VisibleRepos().Any(id=>!id.StartsWith("Random/")))throw new Exception("discovery used old seeds");
        var middle=VisibleRepos();
        var oldest=previousFeatured.Lifetime.Token;
        var pictures=featured.Images;
        var poster=featured[0].Poster;
        await LoadNextPage();
        AssertNewBatch(middle);
        if(!oldest.IsCancellationRequested||previousFeatured.Images!=pictures||featured.Images==pictures)
            throw new Exception("did not evict only the unreachable batch");
        var discarded=featured.Lifetime.Token;
        Click("PreviousBatch");
        if(!discarded.IsCancellationRequested||featured.Images!=pictures||featured[0].Poster!=poster||poster==null)
            throw new Exception("return did not retain the original batch image tasks");
        if(!middle.SequenceEqual(VisibleRepos())||back.IsEnabled)throw new Exception("one-level back changed order or remained enabled");
        await LoadNextPage();
        AssertNewBatch(middle);
        Snapshot(Path.Combine(root,"home-new.png"),894,660);
        if(!original.SequenceEqual(Enumerable.Range(0,10).Select(i=>Bounds(Card(i)))))
            throw new Exception("replacement batch shifted the grid");
        Snapshot(Path.Combine(root,"home-scroll.png"),894,548);
        var scroll=Find<ScrollViewer>("Scroller");
        var bar=(System.Windows.Controls.Primitives.ScrollBar)scroll.Template.FindName("PART_VerticalScrollBar",scroll);
        if(bar==null||bar.Visibility!=Visibility.Visible||Bounds(bar).Left<Bounds(Card(4)).Right||
           !original.SequenceEqual(Enumerable.Range(0,10).Select(i=>Bounds(Card(i)))))
            throw new Exception("scrollbar must occupy the gutter without shifting cards");
        scroll.ScrollToBottom();scroll.UpdateLayout();
        if(scroll.VerticalOffset<=0)throw new Exception("cannot scroll down");
        await LoadNextPage();scroll.UpdateLayout();
        if(scroll.VerticalOffset!=0)throw new Exception("replacement batch should start at the top");
    }

    void CheckDiscovery(string root){
        if(games.Items.Count!=10||Btn("LoadMore").Visibility!=Visibility.Visible||
           Btn("BackHome").Visibility!=Visibility.Collapsed)
            throw new Exception("expected ten featured entries on first run");
        var sources=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach(Row row in games.Items){
            if(!sources.Add(row.Source))throw new Exception("duplicate featured game "+row.Source);
            if((row.Poster!=null)!=Same(row.Repo,HomeRepo))
                throw new Exception("offline discovery mixed up built-in and remote artwork: "+row.Repo);
        }
        Snapshot(Path.Combine(root,"home.png"),1100,700);
        CheckNavigationLight("Home");
        CheckColumns(5);
        CheckBrandMotion();
        var field=Bounds(Find<Border>("SearchBox"));
        if(field.Width<1000||Btn("RandomGame")!=null||Btn("InstalledToggle")!=null)
            throw new Exception("old discovery controls still present");
        Snapshot(Path.Combine(root,"home-narrow.png"),760,548);
        CheckColumns(4);
        Snapshot(Path.Combine(root,"home-wide.png"),1584,990);
        CheckColumns(5);

        var chosen=games.Items.Cast<Row>().Last(row=>row.Local==null);
        string id=chosen.Match.Hit.Repo;
        ClickRow("action",id);
        if(menuRow!=chosen||(string)Btn("PlayPrimary").Content!="下载游戏")
            throw new Exception("discovery action picked wrong game");
        Find<Grid>("Surface").UpdateLayout();
        var menu=Bounds(Find<Border>("PlayPanel"));
        if(menu.Top<0||menu.Bottom>990||menu.Left<0||menu.Right>1584)
            throw new Exception("game menu outside window "+menu);
        ClosePlayMenu();
        Click("ListView");
        Snapshot(Path.Combine(root,"home-list.png"),1100,700);
        if(games.Items.Count!=10||Bounds(Card(1)).Top<Bounds(Card(0)).Bottom-1)
            throw new Exception("list view should stack all ten games vertically");
        string opened=null;
        testOpen=url=>{opened=url;return false;};
        ClickRow("source",id);
        testOpen=null;
        if(opened!=chosen.Source)throw new Exception("source action picked wrong repository");
        Click("GridView");
        Snapshot(Path.Combine(root,"home-restored.png"),1100,700);
        if(games.Items.Count!=10)throw new Exception("failed to restore featured games");
        CheckColumns(5);
    }
    static void SampleLibrary(string root,GameLibrary library){
        // A preview-only shelf, independent of the installation and update tests.
        var sample=TestWindow(Path.Combine(root,"SampleShelf"),library);
        foreach(Row row in sample.games.Items){
            if(row.Local==null&&sample.items.Count<8)
                sample.items.Add(new Game{Title=row.Title,Repo=row.Match.Hit.Repo,Tag="v1.0",Entry="game.exe"});
        }
        sample.played[HomeRepo]=DateTime.Today.AddHours(20).AddMinutes(16).ToUniversalTime().Ticks;
        sample.Navigate(Page.Library);
        sample.Snapshot(Path.Combine(root,"library-sample.png"),1584,990);
        sample.CheckWindowEdges();
        if(sample.shelfList.Items.Count!=8)throw new Exception("sample library lost games");
        sample.Snapshot(Path.Combine(root,"library-default.png"),1100,700);
        sample.CheckWindowEdges();
        sample.Snapshot(Path.Combine(root,"library-narrow.png"),760,548);
        sample.CheckWindowEdges();
    }
    sealed class FakeLogin : HttpMessageHandler {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken ct){
            object response;
            switch(request.RequestUri.AbsolutePath){
                case "/login/device/code":
                    response=new {user_code="ABCD-1234", device_code=new string('B',40),
                         verification_uri="https://github.com/login/device", expires_in=300,interval=5};break;
                case "/login/oauth/access_token":
                    response=new {access_token="offline-test-only",token_type="bearer",scope=""};break;
                case "/user":response=new {id=101,login="player"};break;
                default:return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK){Content=new StringContent(new JavaScriptSerializer().Serialize(response))});
        }
    }
    static readonly HttpClient fakeHttp=new HttpClient(new FakeLogin());
    static Shell TestWindow(string dir,GameLibrary library,GitHubIdentity account=null){
        return new Shell(dir,library,account,new Artwork(null,fakeHttp));
    }
    sealed class FakeStore : HttpMessageHandler {
        internal TaskCompletionSource<HttpResponseMessage> pendingSearch;
        public bool authenticatedSearch,authenticatedRelease;
        public string version="v1";
        public bool offline;
        public int downloads, lookups, searches;
        static byte[] WindowsZip() {
            using(var output=new MemoryStream()) {
                using(var zip=new ZipArchive(output,ZipArchiveMode.Create,true)) {
                    foreach(var name in new[]{"A/角色数据.html","Game/疯狂 emoji 乱斗.exe"}) {
                        using(var file=zip.CreateEntry(name).Open())file.WriteByte(0);
                    }
                }
                return output.ToArray();
            }
        }
        readonly byte[] windows=WindowsZip();
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken ct) {
            var body=Encoding.UTF8.GetBytes("<!doctype html><title>Test file only</title>");
            bool authenticated=request.Headers.Authorization!=null&&request.Headers.Authorization.Parameter=="offline-test-only";
            if(request.RequestUri.AbsolutePath=="/search/repositories") {
                Interlocked.Increment(ref searches);
                authenticatedSearch=authenticated;
                if(pendingSearch!=null)return pendingSearch.Task;
                if(Uri.UnescapeDataString(request.RequestUri.Query).Contains("topic:")){
                    var hits=Enumerable.Range(100*searches,50).Select(i=>new{
                        full_name="Random/game"+i,description="HTML5 browser game",language="HTML",
                        homepage="https://random.github.io/game"+i+"/"
                    }).ToArray();
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK){
                        Content=new StringContent(new JavaScriptSerializer().Serialize(new{items=hits}))
                    });
                }
                var results=new { items=new object[]{
                    new {full_name=HomeRepo,description="好友联机游戏"},
                    new {full_name="Mint/Cloud",description="多人联机游戏"},
                    new {full_name="Night/Runner",description="在线跑酷游戏",homepage="https://night.github.io/Runner/"},
                    new {full_name="Paper/Code",description="跑酷游戏实验"}
                }};
                body=Encoding.UTF8.GetBytes(new JavaScriptSerializer().Serialize(results));
            } else if(request.RequestUri.Host=="api.github.com") {
                if(request.RequestUri.AbsolutePath.EndsWith("/releases/latest")){
                    authenticatedRelease=authenticated;
                    Interlocked.Increment(ref lookups);
                    if(offline)throw new HttpRequestException("offline");
                }
                if(request.RequestUri.AbsolutePath.StartsWith("/repos/Paper/Code/"))
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
                string repo=request.RequestUri.AbsolutePath.Split('/')[2]+"/"+request.RequestUri.AbsolutePath.Split('/')[3];
                string prefix="https://github.com/"+repo+"/releases/";
                string download=prefix+"download/"+version+"/";
                object[] files=Same(repo,HomeRepo)?new object[]{
                    new {name="EmojiRumble.html",size=body.Length,state="uploaded",browser_download_url=download+"EmojiRumble.html"},
                    new {name="EmojiRumble-Windows.zip",size=windows.Length,state="uploaded",browser_download_url=download+"EmojiRumble-Windows.zip"}
                }:new object[]{new {name="Game.html",size=body.Length,state="uploaded",browser_download_url=download+"Game.html"}};
                var metadata=new {tag_name=version,html_url=prefix+"tag/"+version,assets=files};
                body=Encoding.UTF8.GetBytes(new JavaScriptSerializer().Serialize(metadata));
            } else {
                downloads++;
                if(request.RequestUri.AbsolutePath.EndsWith(".zip")) body=windows;
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK){Content=new ByteArrayContent(body)});
        }
    }
    static async Task CheckBundle(string dir,GameLibrary library,FakeStore transport) {
        var ui=TestWindow(dir,library);
        int count=ui.items.Count, downloads=transport.downloads;
        foreach(string tag in new[]{"v1.6.0","1.6.0","v1.5.0"}) {
            transport.version=tag;
            ui.OpenLookup(null);
            ui.repo.Text=HomeRepo.ToLowerInvariant();
            await ui.Fetch();
            if(ui.release!=null || ui.choices.Items.Count!=0 || !ui.Find<TextBlock>("Note").Text.Contains("1.6.0"))
                throw new Exception("duplicate or downgrade offered "+tag);
            await ui.Accept();
            ui.Dismiss();
        }
        if(transport.downloads!=downloads || ui.selected.Tag!="v1.6.0")throw new Exception("bundle version");
        transport.version="v1.7.0";
        ui.OpenLookup(ui.selected);
        await ui.Fetch();
        if(ui.choices.SelectedIndex!=1)throw new Exception("prefer Windows attachment");
        await ui.Accept();
        if(!Same((string)ui.choices.SelectedItem,@"Game\疯狂 emoji 乱斗.exe"))throw new Exception("prefer EXE over role guide");
        await ui.Accept();
        ui=TestWindow(dir,library);
        if(ui.items.Count!=count || ui.selected.Tag!="v1.7.0" || ui.selected.Title!=ui.bundled.Title ||
            !File.Exists(ui.Locate(ui.selected)))throw new Exception("ZIP should replace the single shelf entry");
        var older=ui.selected;
        var originalTitle=older.Title;
        older.Title="旧版安装的同版本游戏";
        older.Root=null;
        older.Tag=ui.bundled.Tag;
        ui.Save();
        ui=TestWindow(dir,library);
        if(ui.selected.Title!=older.Title||ui.selected==ui.bundled)throw new Exception("legacy same-version installation lost");
        older=ui.selected;older.Title=originalTitle;older.Tag="v1.7.0";ui.Save();
        transport.version="v1.10.0";
        ui.OpenLookup(ui.selected);
        await ui.Fetch();
        ui.choices.SelectedIndex=0;
        await ui.Accept();
        await ui.Accept();
        if(ui.items.Count!=count || ui.selected.Entry!="EmojiRumble.html" || !File.Exists(ui.Locate(older)))
            throw new Exception("HTML attachment and preserved ZIP");
        var newer=ui.selected;
        // A previous launcher may have left several rows for one repository.
        ui.items.Add(older);
        ui.Save();
        ui=TestWindow(dir,library);
        if(ui.items.Count!=count || ui.selected.Tag!="v1.10.0")throw new Exception("keep highest installed release");
        transport.version="v1.9.9";
        ui.OpenLookup(ui.selected);
        await ui.Fetch();
        if(ui.release!=null || ui.choices.Items.Count!=0)throw new Exception("installed version higher than GitHub");
        ui.Dismiss();
        ui.Manage(ui.selected);
        ui.RemoveGame();
        if(ui.mode!="uninstall"||!Directory.Exists(newer.Folder))throw new Exception("must first confirm uninstall");
        await ui.Accept();
        ui=TestWindow(dir,library);
        if(ui.items.Count!=count||ui.selected!=ui.bundled||Directory.Exists(newer.Folder)||
           !File.Exists(ui.Locate(ui.bundled))||!File.Exists(ui.Locate(older)))
            throw new Exception("remove only the current installed version");
    }
    sealed class FakeLauncher : HttpMessageHandler {
        internal int checks,downloads;
        internal readonly TaskCompletionSource<bool> started=new TaskCompletionSource<bool>();
        internal readonly string tag="v"+new Version(LauncherVersion.Major,LauncherVersion.Minor,LauncherVersion.Build+1);
        internal bool hold;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken token){
            const string releases="https://github.com/QiYe0426/PlayDock/releases/";
            const string file="PlayDock-Windows-x64.zip";
            if(request.RequestUri.Host=="api.github.com"){
                Interlocked.Increment(ref checks);
                var data=new {
                    tag_name=tag,draft=false,prerelease=false,html_url=releases+"tag/"+tag,
                    body="## 更新内容\n\n- **找游戏**  切换标签后可直接查看缓存的封面和图标。\n- **启动器**  启动时检查新版，确认后才下载并重启。\n- **更新说明**  可在更新前查看本次改动。\n\n## 安装说明\n忽略其余章节",
                    assets=new[]{new{name=file,size=38731091,state="uploaded",digest="sha256:"+new string('a',64),
                        browser_download_url=releases+"download/"+tag+"/"+file}}
                };
                started.SetResult(true);
                return new HttpResponseMessage(HttpStatusCode.OK){Content=new StringContent(new JavaScriptSerializer().Serialize(data))};
            }
            Interlocked.Increment(ref downloads);
            await Task.Delay(hold?Timeout.Infinite:1,token);
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }
    }
    async Task CheckLauncherPrompt(string root){
        var handler=new FakeLauncher();
        using(var http=new HttpClient(handler)){
            launcherUpdates=new LauncherUpdate(http);
            OpenLookup(null);
            var check=CheckLauncherUpdate(windowLifetime.Token);
            await handler.started.Task;
            await Task.Delay(40);
            if(mode!="add"||handler.downloads!=0||check.IsCompleted)throw new Exception("update interrupted existing dialog");
            Dismiss();
            await check;
            string body=Find<TextBlock>("ReleaseBody").Text;
            if(mode!="launcher"||handler.checks!=1||handler.downloads!=0||!body.Contains("确认后才下载")||
               body.Contains("**")||body.Contains("忽略")||!Find<TextBlock>("Hint").Text.Contains(handler.tag)||
               (string)Btn("Confirm").Content!="立即更新"||(string)Btn("Cancel").Content!="暂不更新")
                throw new Exception("launcher version and changes not presented before download");
            Snapshot(Path.Combine(root,"launcher-update.png"),1100,700);
            Click("Cancel");
            if(mode!=null||handler.downloads!=0)throw new Exception("later triggered download");
            Navigate(Page.Settings);
            Click("ResumeLauncherUpdate");
            await Accept();
            if(busy||mode!="launcher"||handler.downloads!=1||Find<TextBlock>("Warning").Text=="")
                throw new Exception("failed update cannot retry");
            Click("ClosePane");
            Click("ResumeLauncherUpdate");
            handler.hold=true;
            var transfer=Accept();
            if(!busy||handler.downloads!=2)throw new Exception("download did not start");
            Click("Cancel");
            await transfer;
            if(mode!=null||busy)throw new Exception("download cancellation left the launcher blocked");
            launcherOffer=new LauncherOffer(launcherOffer.Version,38731091,new string('b',64),
                String.Join("\n",Enumerable.Repeat("- 本次更新说明 <TextBlock/>",40)));
            Click("ResumeLauncherUpdate");
            Snapshot(Path.Combine(root,"launcher-long.png"),760,548);
            if(Find<ScrollViewer>("ReleaseScroll").ScrollableHeight<=0||Bounds(Btn("Confirm")).Bottom>548||
               !Find<TextBlock>("ReleaseBody").Text.Contains("<TextBlock/>")||ReleaseNotes(" ")!="此版本未附更新说明。")
                throw new Exception("long release notes obscured actions or were parsed as markup");
            Click("Cancel");
            OpenLookup(null);
            if(Find<Border>("LauncherChanges").Visibility!=Visibility.Collapsed)throw new Exception("release notes leaked into another dialog");
            Dismiss();
        }
    }
    static void RunTests(string root){
        var transport=new FakeStore();
        var library=new GameLibrary(root,new HttpClient(transport));
        var dir=Path.Combine(root,"PlayDock");
        var ui=TestWindow(dir,library);
        foreach(string name in new[]{"Home","LibraryTab","SettingsTab","BackHome","LoadMore","Minimize","Maximize","CloseWindow","Go","Account","GridView","ListView","SignOut","InstallPage","ProfilePage"})
            if(ui.Btn(name)==null)throw new Exception("missing discovery action: "+name);
        if(ui.win.WindowStyle!=System.Windows.WindowStyle.None || System.Windows.Shell.WindowChrome.GetWindowChrome(ui.win)==null)
            throw new Exception("native white title bar still present");
        TestWindow(Path.Combine(root,"WindowSurface"),library).CheckWindowSurface();
        ui.CheckDiscovery(root);
        if(transport.searches!=0||transport.lookups!=0)throw new Exception("unexpected initial discovery query");
        SampleLibrary(root,library);
        ui.Smoke(root);
        var frame=new DispatcherFrame();
        Exception error=null;
        Dispatcher.CurrentDispatcher.BeginInvoke(new Action(async delegate{
            try{
                await TestWindow(Path.Combine(root,"Upgrade"),library).CheckLauncherPrompt(root);
                var home=TestWindow(dir,library);
                await home.CheckHover(root);
                await home.CheckRotation(root);
                if(transport.searches==0)throw new Exception("featured rotation did not request more games");
                home.CheckDiscoveryTabs(transport);
                var discoveryBatch=home.VisibleRepos();
                transport.pendingSearch=new TaskCompletionSource<HttpResponseMessage>();
                var searching=home.Discover("arcade");
                if(home.Find<TextBlock>("Searching").Text!="正在寻找十款游戏"||home.finding==null)
                    throw new Exception("search progress missing");
                var hits=Enumerable.Range(1,22).Select(i=>new {
                    full_name="arcade/runner"+i,description="Arcade runner game",homepage="https://arcade.github.io/runner"+i+"/"
                }).ToArray();
                transport.pendingSearch.SetResult(new HttpResponseMessage(HttpStatusCode.OK){
                    Content=new StringContent(new JavaScriptSerializer().Serialize(new { items=hits }))
                });
                await searching;
                transport.pendingSearch=null;
                var batch=home.VisibleRepos();
                if(batch.Length!=10)throw new Exception("search batch should be ten");
                await home.LoadNextPage();
                home.AssertNewBatch(batch);
                home.CheckDiscoveryTabs(transport);
                int requests=transport.searches;
                home.Click("PreviousBatch");
                if(!batch.SequenceEqual(home.VisibleRepos())||home.Btn("PreviousBatch").IsEnabled||transport.searches!=requests)
                    throw new Exception("search back must reuse exactly one page without searching");
                home.Click("BackHome");
                if(!discoveryBatch.SequenceEqual(home.VisibleRepos())||!home.Btn("PreviousBatch").IsEnabled||
                   transport.searches!=requests)throw new Exception("leaving search changed the discovery batch or its history");
                home.Click("PreviousBatch");
                home.AssertNewBatch(discoveryBatch);
                home.CheckDiscoveryTabs(transport);
                if(home.Btn("PreviousBatch").IsEnabled)throw new Exception("used history restored after switching tabs");
                foreach(string id in new[]{"Aster/Sideways","Kite/Sideways","Kite/Sideways"}){
                    if(ui.items.Count==3)transport.version="v2";
                    ui.OpenLookup(null);ui.repo.Text=id;
                    await ui.Fetch();
                    if(ui.choices.Items.Count!=1)throw new Exception("latest "+ui.Find<TextBlock>("Warning").Text);
                    await ui.Accept();
                    if(ui.pending==null || ui.pending.Repo!=id)throw new Exception("entry "+ui.Find<TextBlock>("Warning").Text);
                    ui.Find<TextBox>("Rename").Text=id.Split('/')[0]+" 测试游戏";
                    await ui.Accept();
                    if(ui.selected.Repo!=id || !File.Exists(ui.Locate(ui.selected)))throw new Exception("save and select");
                }
                var copy=TestWindow(dir,library);
                if(copy.items.Count!=3 || copy.items[2].Tag!="v2" || copy.items[1].Tag!="v1")throw new Exception("reload after update");
                copy.Navigate(Page.Library);
                copy.Snapshot(Path.Combine(root,"games.png"));
                copy.CheckNavigationLight("LibraryTab");
                if(copy.shelfList.Items.Count!=3||copy.selected!=copy.bundled||copy.Find<Image>("Cover").Source==null)
                    throw new Exception("selection or game cover");
                var source=copy.Bounds(copy.Btn("DetailSource"));
                var last=copy.Bounds(copy.Find<TextBlock>("LastPlayed"));
                var play=copy.Bounds(copy.Btn("LibraryPlay"));
                if(copy.Find<TextBlock>("DetailRepo").Text!=HomeRepo||
                    copy.Find<TextBlock>("DetailVersion").Text!=copy.bundled.Tag||copy.win.FindName("DetailTitle")!=null||
                    !copy.Bounds(copy.Find<Grid>("LibraryMeta")).Contains(copy.Bounds(copy.Find<TextBlock>("DetailVersion")))||
                    copy.win.FindName("FolderInfo")!=null||source.Top>play.Bottom||source.Left<=last.Right||Math.Abs(source.Top-last.Top)>2)
                    throw new Exception("source must follow last played: "+source+" "+last+" "+play);
                for(int i=0;i<3;i++){
                    var shot=copy.Find<Image>("LibraryShot"+i);
                    if(shot==null||shot.Source==null||shot.ActualWidth<60||copy.Bounds(shot).Top<source.Bottom)
                        throw new Exception("missing game preview "+i);
                }
                var readyRows=copy.shelfList.ItemsSource;
                var lastCover=copy.Find<Image>("Cover").Source;
                var lastStill=copy.Find<Image>("LibraryShot0").Source;
                copy.Click("SettingsTab");
                copy.Snapshot(Path.Combine(root,"settings-after-library.png"));
                copy.CheckNavigationLight("SettingsTab");
                copy.Click("LibraryTab");
                if(readyRows!=copy.shelfList.ItemsSource||lastCover!=copy.Find<Image>("Cover").Source||
                   lastStill!=copy.Find<Image>("LibraryShot0").Source)throw new Exception("unchanged shelf or art was rebuilt");
                if(!(((Grid)copy.Find<Image>("Ambient").Parent).CacheMode is System.Windows.Media.BitmapCache))
                    throw new Exception("ambient blur is rendered at window scale");
                copy.shelfList.SelectedIndex=1;
                if(copy.selected!=copy.items[1])throw new Exception("library selection");
                if(copy.Find<Image>("Cover").Source!=null||copy.Find<Image>("Ambient").Source!=null||
                   copy.Find<FrameworkElement>("StillStrip").Visibility==Visibility.Visible)
                    throw new Exception("previous game's art leaked into an offline selection");
                foreach(bool dark in new[]{false,true}){
                    copy.SetTheme(dark);
                    copy.Btn("LibraryManage").RaiseEvent(new System.Windows.RoutedEventArgs(Button.ClickEvent));
                    string screenshot=Path.Combine(root,dark?"manage-dark.png":"manage-light.png");
                    copy.Snapshot(screenshot);
                    if(copy.Find<TextBlock>("Hint").Visibility!=System.Windows.Visibility.Collapsed||
                        copy.Find<TextBlock>("RenameLabel").Text!="显示的游戏名"||
                        copy.Find<TextBlock>("Note").Text!="启动位置"||
                        copy.Find<TextBlock>("Warning").Text!=""||
                        copy.Find<TextBlock>("PathDetail").Visibility!=System.Windows.Visibility.Collapsed||
                        (string)copy.Btn("Remove").Content!="移除并卸载"||(string)copy.Btn("Confirm").Content!="保存设置")
                        throw new Exception("management labels");
                    if(copy.Btn("PickEntry").Visibility!=Visibility.Visible||copy.choices.Visibility!=Visibility.Collapsed||
                       copy.Btn("ResetPath").Visibility!=Visibility.Collapsed||copy.Btn("Cancel").Visibility!=Visibility.Collapsed||
                       (string)copy.Btn("Browse").Content!="移动游戏位置")
                        throw new Exception("incorrect management controls");
                    var pathBox=copy.Find<TextBox>("InstallPath");
                    var pathBounds=copy.Bounds(pathBox);
                    if(pathBox.Text!=copy.selected.Folder||pathBox.TextWrapping!=TextWrapping.NoWrap)
                        throw new Exception("expected current game folder");
                    pathBox.Text=new string('A',750);
                    copy.Find<Grid>("Surface").UpdateLayout();
                    if(copy.Bounds(pathBox)!=pathBounds)throw new Exception("long paths resized management");
                    if(copy.shelfList.IsEnabled||copy.mode!="manage")throw new Exception("management modal must block library input");
                    using(var pixels=new System.Drawing.Bitmap(screenshot)){
                        // Compare neighbours on either side of the list edge. A
                        // continuous backdrop can vary by a few shades across it.
                        var list=copy.Bounds(copy.shelfList);
                        int x=(int)list.Left, y=(int)list.Bottom-26;
                        var inside=pixels.GetPixel(x+6,y);
                        var outside=pixels.GetPixel(x-4,y);
                        if(Math.Abs(inside.R-outside.R)+Math.Abs(inside.G-outside.G)+Math.Abs(inside.B-outside.B)>65)
                            throw new Exception("disabled library changed background "+inside+" vs "+outside);
                    }
                    copy.Dismiss();
                    if(!copy.shelfList.IsEnabled||copy.selected!=copy.items[1])throw new Exception("restore library selection");
                }
                copy.shelfList.SelectedIndex=0;
                var first=(Row)copy.shelfList.Items[0];
                if(!first.Subtitle.StartsWith(first.Local.Tag+"  来源："+HomeRepo))throw new Exception("version then repository");
                copy.Btn("LibraryPlay").RaiseEvent(new System.Windows.RoutedEventArgs(Button.ClickEvent));
                if((string)copy.Btn("PlayPrimary").Content!="开始本地版"||(string)copy.Btn("PlayWeb").Content!="开始网页版")
                    throw new Exception("installed game menu");
                copy.Snapshot(Path.Combine(root,"menu.png"));
                var popup=copy.Bounds(copy.Find<Border>("PlayPanel"));
                var anchor=copy.Bounds(copy.Btn("LibraryPlay"));
                if(Math.Abs(anchor.Left-popup.Left)>.01||Math.Abs(anchor.Width-popup.Width)>.01)throw new Exception("library menu must align with the play button");
                copy.Btn("PlayWeb").RaiseEvent(new System.Windows.RoutedEventArgs(Button.ClickEvent));
                if(copy.mode!="web"||copy.web!=Site)throw new Exception("bundled web game");
                copy.Dismiss();
                var launches=new System.Collections.Generic.List<string>();
                copy.testOpen=path=>{launches.Add(path);return true;};
                int checks=transport.lookups, downloads=transport.downloads;
                await copy.CheckLibrary(CancellationToken.None);
                if(transport.lookups-checks!=copy.items.Count||copy.updates.Count!=2||
                   copy.updates.ContainsKey(copy.items[2].Repo)||transport.downloads!=downloads)
                    throw new Exception("startup should check every game without downloading");
                checks=transport.lookups;
                await copy.StartLocal(copy.bundled);
                if(copy.mode!="upgrade"||copy.release==null||copy.release.Tag!="v2"||
                   transport.lookups!=checks+1||launches.Count!=0)
                    throw new Exception("fresh check before starting a game");
                copy.Snapshot(Path.Combine(root,"upgrade.png"));
                copy.Btn("SkipUpdate").RaiseEvent(new System.Windows.RoutedEventArgs(Button.ClickEvent));
                if(launches.Count!=1||launches[0]!=copy.Locate(copy.bundled)||transport.downloads!=downloads)
                    throw new Exception("launch installed copy without downloading an update");
                copy.shelfList.SelectedIndex=2;await copy.LaunchSelection();
                if(launches.Count!=2||launches[1]!=copy.Locate(copy.items[2])||transport.lookups!=checks+2)
                    throw new Exception("current game should launch after one fresh check");
                await copy.CheckWebLaunch(copy.bundled);
                if(transport.lookups!=checks+3||transport.downloads!=downloads)
                    throw new Exception("web launch should check just one game");
                await copy.StartLocal(copy.bundled);
                await copy.Accept();
                if(copy.mode!="add"||copy.choices.SelectedIndex!=1||transport.downloads!=downloads)
                    throw new Exception("upgrade should open the Windows attachment choice");
                copy.Dismiss();
                transport.offline=true;
                await copy.StartLocal(copy.bundled);
                transport.offline=false;
                if(launches.Count!=3||launches[2]!=copy.Locate(copy.bundled)||copy.mode!=null)
                    throw new Exception("offline launch should ignore a cached offer");
                copy.selected=copy.items[2];
                copy.testOpen=path=>false;
                copy.Launch();
                if(copy.mode!="manage"||!copy.Find<TextBlock>("Warning").Text.Contains("启动位置"))
                    throw new Exception("failed launch must offer entry repair");
                copy.Snapshot(Path.Combine(root,"failed-launch.png"));
                copy.SelectEntry(copy.Locate(copy.selected));
                if(copy.Find<TextBlock>("EntryText").Text!=copy.selected.Entry)throw new Exception("entry picker");
                var removed=copy.selected;
                copy.Find<TextBox>("Rename").Text="测试保留修改";
                copy.RemoveGame();
                if(copy.mode!="uninstall"||!Directory.Exists(removed.Folder))throw new Exception("confirm uninstall");
                copy.Snapshot(Path.Combine(root,"uninstall.png"));
                copy.Dismiss();
                if(copy.mode!="manage"||copy.Find<TextBox>("Rename").Text!="测试保留修改"||!File.Exists(copy.Locate(removed)))
                    throw new Exception("cancel should retain game and form");
                copy.RemoveGame();
                await copy.Accept();
                if(Directory.Exists(removed.Folder)||TestWindow(dir,library).items.Count!=2)throw new Exception("remove");
                await CheckBundle(dir,library,transport);
                var view=TestWindow(dir,library);
                await view.Discover("跑酷");
                if(view.games.Items.Count!=3 || view.results.Count!=3)throw new Exception("find installed, web, download without source-only projects");
                view.Snapshot(Path.Combine(root,"results.png"));
                var back=view.Btn("BackHome");
                if(back.Visibility!=Visibility.Visible||back.ActualHeight<38||
                   view.Bounds(back).Right>view.Bounds(view.Find<Border>("SearchBox")).Left||
                   Math.Abs(back.ActualHeight-view.Find<Border>("SearchBox").ActualHeight)>1)
                    throw new Exception("search return control position");
                back.RaiseEvent(new System.Windows.RoutedEventArgs(Button.ClickEvent));
                if(view.page!=Page.Home||view.search.Text!="")throw new Exception("return did not go home");
                await view.Discover("跑酷");
                if(view.results.Exists(x=>x.Hit.Repo=="Paper/Code"))throw new Exception("source-only result leaked");
                view.ClickRow("action","Night/Runner");
                if((string)view.Btn("PlayPrimary").Content!="下载游戏")throw new Exception("uninstalled menu");
                view.Btn("PlayWeb").RaiseEvent(new System.Windows.RoutedEventArgs(Button.ClickEvent));
                if(view.mode!="web"||view.web!="https://night.github.io/Runner/")throw new Exception("web confirmation");
                view.Dismiss();
                view.ClickRow("action","Mint/Cloud");
                view.Btn("PlayPrimary").RaiseEvent(new System.Windows.RoutedEventArgs(Button.ClickEvent));
                if(view.choices.Items.Count!=1||view.mode!="add")throw new Exception("install result");
                var other=Path.Combine(root,"独立位置");
                Directory.CreateDirectory(other);
                view.SetPath(other);
                view.Snapshot(Path.Combine(root,"install.png"));
                var assetLabel=(TextBlock)view.choices.Items[0];
                if(!assetLabel.Foreground.ToString().Equals(view.win.Resources["fg"].ToString(),StringComparison.OrdinalIgnoreCase))
                    throw new Exception("attachment name is unreadable on current theme");
                await view.Accept();await view.Accept();
                if(view.selected.Repo!="Mint/Cloud"||library.RootFor(view.selected)!=other)throw new Exception("custom install");
                view.Navigate(Page.Library);
                if(view.Find<System.Windows.UIElement>("SettingsPanel").Visibility!=System.Windows.Visibility.Collapsed)
                    throw new Exception("settings shouldn't be in library");
                view.Btn("SettingsTab").RaiseEvent(new System.Windows.RoutedEventArgs(Button.ClickEvent));
                view.Snapshot(Path.Combine(root,"settings.png"));
                if(view.Find<System.Windows.UIElement>("SettingsPanel").Visibility!=System.Windows.Visibility.Visible||
                    view.Find<TextBlock>("DefaultInfo").Text.IndexOf(library.DefaultRoot,StringComparison.OrdinalIgnoreCase)<0||
                    view.Find<Border>("SearchBox").Visibility!=System.Windows.Visibility.Collapsed)
                    throw new Exception("settings navigation or path");
                view.Btn("ProfilePage").RaiseEvent(new System.Windows.RoutedEventArgs(Button.ClickEvent));
                if(view.Find<StackPanel>("ProfileSettings").Visibility!=System.Windows.Visibility.Visible)throw new Exception("settings menu");
                view.Btn("InstallPage").RaiseEvent(new System.Windows.RoutedEventArgs(Button.ClickEvent));
                view.Btn("Locations").RaiseEvent(new System.Windows.RoutedEventArgs(Button.ClickEvent));
                if(view.mode!="default")throw new Exception("default locations button");
                var future=Path.Combine(root,"后续新游戏");
                Directory.CreateDirectory(future);
                view.SetPath(future);
                view.Snapshot(Path.Combine(root,"default.png"));
                await view.Accept();
                if(library.DefaultRoot!=future||library.RootFor(view.selected)!=other)throw new Exception("default doesn't move games");
                view.Navigate(Page.Library);
                view.OpenLookup(view.selected);await view.Fetch();
                if(view.Find<TextBox>("InstallPath").Text!=other)throw new Exception("updates should preserve per-game path");
                view.Dismiss();
                var stale=TestWindow(dir,library);
                view.Manage(view.selected);
                view.SetPath(future);
                view.Snapshot(Path.Combine(root,"location.png"));
                await view.Accept();
                if(library.RootFor(view.selected)!=future||!File.Exists(view.Locate(view.selected)))throw new Exception("move existing game");
                view.Manage(view.selected);
                if(view.Find<TextBox>("InstallPath").Text!=view.selected.Folder)throw new Exception("location stale after move");
                view.Dismiss();
                bool refused=false;
                try{stale.Save();}catch(IOException){refused=true;}
                if(!refused)throw new Exception("stale library overwrote migration");
                view.RecordPlay(view.selected);
                view=TestWindow(dir,library);
                if(!view.played.ContainsKey("Mint/Cloud"))throw new Exception("lost last played date");
                view.Manage(view.bundled);view.SetPath(other);
                await view.Accept();
                view=TestWindow(dir,library);
                if(view.items[0]==view.bundled||library.RootFor(view.items[0])!=other||!File.Exists(view.Locate(view.bundled)))
                    throw new Exception("move bundled and preserve fallback");
                view.Manage(view.items[0]);view.RemoveGame();await view.Accept();
                if(view.items[0]!=view.bundled)throw new Exception("reset bundled");
                view.Navigate(Page.Library);
                view.filterBox.Text="Cloud";
                if(view.shelfList.Items.Count!=1)throw new Exception("local search after move");
                view.filterBox.Clear();
                view.Snapshot(Path.Combine(root,"small.png"),760,548);
                view.shelfList.SelectedIndex=view.shelfList.Items.Count-1;view.Btn("LibraryManage").RaiseEvent(new System.Windows.RoutedEventArgs(Button.ClickEvent));
                if(view.pending==null||view.pending.Repo!="Mint/Cloud")throw new Exception("manage picked wrong row");
                view.Dismiss();
                view.Navigate(Page.Home);
                view.SetTheme(false);view.Snapshot(Path.Combine(root,"light.png"));
                if(!view.win.Title.EndsWith("v"+typeof(Shell).Assembly.GetName().Version.ToString(3))||
                   view.Find<TextBlock>("BuildInfo").Text!=view.win.Title)
                    throw new Exception("launcher version");
                File.WriteAllText(Path.Combine(dir,"profile.json"),"{\"Id\":42,\"Login\":\"tester\"}");
                view=TestWindow(dir,library);
                view.Btn("Account").RaiseEvent(new System.Windows.RoutedEventArgs(Button.ClickEvent));
                if(view.mode!=null||view.Find<System.Windows.UIElement>("AccountMenu").Visibility!=System.Windows.Visibility.Visible)
                    throw new Exception("logout flyout");
                view.Snapshot(Path.Combine(root,"account.png"));
                view.Btn("Go").RaiseEvent(new System.Windows.Input.MouseButtonEventArgs(
                    System.Windows.Input.Mouse.PrimaryDevice,0,System.Windows.Input.MouseButton.Left){RoutedEvent=UIElement.PreviewMouseDownEvent});
                if(view.AccountOpen||view.identity.Current==null)throw new Exception("outside click should only dismiss account menu");
                view.Click("Account");
                view.Btn("SignOut").RaiseEvent(new System.Windows.RoutedEventArgs(Button.ClickEvent));
                if(view.identity.Current!=null||File.Exists(Path.Combine(dir,"profile.json")))throw new Exception("logout failed");
                bool opened=false;
                var login=new GitHubIdentity(dir,"simulation",null,fakeHttp,url=>{
                    opened=url=="https://github.com/login/device"&&view.Find<TextBox>("DeviceCode").Text=="ABCD-1234";
                    view.Snapshot(Path.Combine(root,"login.png"));
                },(ms,token)=>Task.FromResult(0));
                view=TestWindow(dir,library,login);
                await view.SignIn();
                if(!opened||view.identity.AccessToken==null||view.Find<TextBlock>("AccountLabel").Text!="@player")
                    throw new Exception("browser login integration");
                // The mock login has no avatar download. Reserve its normal width anyway.
                view.Show("Avatar",true);
                view.Snapshot(Path.Combine(root,"signed-in-narrow.png"),760,548);
                view.CheckWindowEdges();
                await view.Discover("跑酷");
                if(!transport.authenticatedSearch||!transport.authenticatedRelease)throw new Exception("account API quota not used");
                view.SignOut();
                await view.Discover("塔防");
                if(transport.authenticatedSearch||view.identity.AccessToken!=null||File.Exists(Path.Combine(dir,"github.dat")))
                    throw new Exception("logout must switch to guest");
            }catch(Exception e){error=e;}
            finally{frame.Continue=false;}
        }));
        Dispatcher.PushFrame(frame);
        if(error!=null)throw new Exception("PlayDock integration test failed",error);
    }
}
}
