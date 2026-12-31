using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace PlayDock {
internal sealed partial class Shell {
    readonly Dictionary<string,Release> updates=new Dictionary<string,Release>(StringComparer.OrdinalIgnoreCase);
    readonly Dictionary<string,Task<UpdateResult>> activeChecks=new Dictionary<string,Task<UpdateResult>>(StringComparer.OrdinalIgnoreCase);
    readonly CancellationTokenSource windowLifetime=new CancellationTokenSource();
    UpdateCheck checker;
    Row menuRow;
    Button menuAnchor;
    CardTransition menuCard;
    bool localAvailable;
    bool redrawAfterMenu;

    void ConnectPlay() {
        checker=new UpdateCheck(store);
        win.ContentRendered+=OnFirstRender;
        win.Closed+=(s,e)=>windowLifetime.Cancel();
        win.Deactivated+=(s,e)=>ClosePlayMenu();
        win.SizeChanged+=(s,e)=>ClosePlayMenu();
        win.PreviewKeyDown+=(s,e)=>{
            if(menuRow==null)return;
            if(e.Key==Key.Escape){ClosePlayMenu();e.Handled=true;}
            else if(e.Key==Key.Up||e.Key==Key.Down) {
                Btn(Btn("PlayPrimary").IsKeyboardFocused?"PlayWeb":"PlayPrimary").Focus();
                e.Handled=true;
            }
        };
        var flyout=Find<Grid>("PlayFlyout");
        flyout.MouseDown+=(s,e)=>{if(e.OriginalSource==flyout){ClosePlayMenu();e.Handled=true;}};
        flyout.MouseWheel+=(s,e)=>ClosePlayMenu();
        Btn("PlayPrimary").Click+=async(s,e)=>{
            var row=menuRow;
            if(row==null)return;
            ClosePlayMenu();
            if(localAvailable)await StartLocal(row.Local);
            else if(CanEdit())await DownloadGame(row);
        };
        Btn("PlayWeb").Click+=async(s,e)=>{
            var row=menuRow;
            if(row==null)return;
            ClosePlayMenu();
            await ChooseWeb(row);
        };
        Btn("SkipUpdate").Click+=(s,e)=>{
            if(mode!="upgrade"||pending==null)return;
            selected=pending;Dismiss();Launch();
        };
    }
    void ShowPlayMenu(Button anchor,Row row) {
        Show("AccountMenu",false);
        menuAnchor=anchor;menuRow=row;
        menuCard=CardTransition.ForButton(anchor);
        if(menuCard!=null)menuCard.SetMenuOpen(true);
        localAvailable=row.Local!=null;
        if(localAvailable)try{LaunchFolder(row.Local);}catch{localAvailable=false;}
        Btn("PlayPrimary").Content=localAvailable?"开始本地版":"下载游戏";
        Text("ChoiceIcon",localAvailable?"\uE768":"\uE896");
        var surface=Find<Grid>("Surface");
        var panel=Find<Border>("PlayPanel");
        var origin=anchor.TranslatePoint(new Point(0,0),surface);
        panel.Width=anchor.ActualWidth;
        panel.Margin=new Thickness(0);
        Show("PlayFlyout",true);
        panel.Measure(new Size(surface.ActualWidth,surface.ActualHeight));
        double y=origin.Y+anchor.ActualHeight+6;
        if(y+panel.DesiredSize.Height>surface.ActualHeight-8)y=origin.Y-panel.DesiredSize.Height-6;
        var x=Math.Min(origin.X,surface.ActualWidth-panel.Width-8);
        panel.Margin=new Thickness(Math.Max(8,x),Math.Max(8,y),0,0);
        Btn("PlayPrimary").Focus();
    }
    void ClosePlayMenu() {
        if(menuRow==null)return;
        Show("PlayFlyout",false);
        menuRow=null;
        if(menuCard!=null){
            menuCard.SetMenuOpen(false);
            if(menuAnchor.IsVisible)menuCard.FocusCard();
            menuCard=null;
        }else if(menuAnchor.IsVisible)menuAnchor.Focus();
        menuAnchor=null;
        if(redrawAfterMenu){redrawAfterMenu=false;RenderRows();}
    }
    async void OnFirstRender(object sender,EventArgs e) {
        win.ContentRendered-=OnFirstRender;
        var token=windowLifetime.Token;
        try{await Task.WhenAll(CheckLauncherUpdate(token),CheckLibrary(token),RefreshLibraryArt(token));}
        catch(OperationCanceledException){}
    }
    async Task CheckLibrary(CancellationToken ct) {
        var queue=new Queue<Game>(items);
        await Task.WhenAll(CheckNext(queue,ct),CheckNext(queue,ct));
    }
    async Task CheckNext(Queue<Game> queue,CancellationToken ct) {
        while(queue.Count!=0&&!ct.IsCancellationRequested){
            var game=queue.Dequeue();
            var current=Local(game.Repo);
            if(current!=null&&!activeChecks.ContainsKey(current.Repo))await CheckVersion(current,ct,12000);
        }
    }
    async Task<UpdateResult> CheckVersion(Game game,CancellationToken ct,int timeoutMs) {
        // A launch check supersedes an earlier background request for the same repository.
        var request=checker.Check(game,ct,timeoutMs);
        activeChecks[game.Repo]=request;
        Task<UpdateResult> active;
        try {
            var result=await request;
            ct.ThrowIfCancellationRequested();
            if(!activeChecks.TryGetValue(game.Repo,out active)||active!=request)return null;
            var current=Local(game.Repo);
            if(current!=null&&Same(current.Tag,game.Tag)&&result.Error==null) {
                if(result.Offer!=null)updates[game.Repo]=result.Offer;
                else if(!updates.Remove(game.Repo))return result;
                if(page!=Page.Settings)RenderRows();
            }
            return result;
        } finally {
            if(activeChecks.TryGetValue(game.Repo,out active)&&active==request)activeChecks.Remove(game.Repo);
        }
    }
    async Task StartLocal(Game game) {
        selected=game;
        try{Locate(game);}catch{LaunchFailed(game);return;}
        mode="starting";
        BeginPane("启动 "+game.Title,"正在核对发行版本。离线时将使用已安装的版本。");
        SetBusy(true);
        UpdateResult result;
        try{result=await CheckVersion(game,task.Token,3000);task.Token.ThrowIfCancellationRequested();}
        catch(OperationCanceledException){result=null;}
        finally{SetBusy(false);}
        Dismiss();
        if(result==null)return;
        var newer=result.Offer;
        if(loadWarning==null && newer!=null){
            mode="upgrade";
            BeginPane("发现新版本",game.Title+"  ·  "+game.Tag+"  →  "+newer.Tag);
            pending=game;release=newer;
            Text("Note","可以先选取新版安装包，也可以直接启动当前版本。");
            Btn("Confirm").Content="下载更新";
            Show("Confirm",true);Show("SkipUpdate",true);Show("Cancel",false);
            return;
        }
        Launch();
    }
    async Task DownloadGame(Row row) {
        var result=row.Match;
        if(result!=null && result.Offer!=null){ShowInstall(result.Offer);return;}
        var target=row.Local??new Game{Repo=result.Hit.Repo};
        mode="download";
        BeginPane("下载游戏","正在查找 "+target.Repo+" 的最新正式发行包。");
        SetBusy(true);
        UpdateResult metadata;
        try{metadata=await checker.Check(target,task.Token);}
        catch(OperationCanceledException){metadata=null;}
        finally{SetBusy(false);}
        if(metadata==null){Dismiss();return;}
        if(metadata.Latest==null){
            Text("Hint",target.Repo);
            Text("Note",metadata.Error??"作者尚未提供可下载的游戏。");
            Btn("Cancel").Content="关闭";return;
        }
        if(result!=null){result.Offer=metadata.Latest;result.Hit.Tag=metadata.Latest.Tag;RenderRows();}
        ShowInstall(metadata.Latest);
    }
    async Task ChooseWeb(Row row) {
        var target=row.Local??new Game{Repo=row.Match.Hit.Repo};
        string address=IsRumble(target)?Site:row.Match==null?null:row.Match.Hit.WebUrl;
        mode="web";
        BeginPane("打开网页版","请核对作者提供的网址。部分主页可能仅提供游戏说明。");
        if(String.IsNullOrEmpty(address)){
            SetBusy(true);Text("Note","正在查找网页版…");
            bool canceled=false;
            try{address=await catalog.WebUrl(target.Repo,task.Token);}
            catch(OperationCanceledException){canceled=true;}
            catch(Exception ex){Text("Warning",ex.Message);}
            finally{SetBusy(false);}
            if(canceled){Dismiss();return;}
        }
        if(String.IsNullOrEmpty(address)){
            Text("Hint",target.Repo);Text("Note","没有找到作者提供的网页版入口。");
            Btn("Cancel").Content="关闭";return;
        }
        pending=target;web=address;
        Text("Note",target.Repo+"  ·  "+address);
        Btn("Confirm").Content="在浏览器打开";Show("Confirm",true);
    }
    async Task CheckWebLaunch(Game game) {
        if(game==null)return;
        try {
            var result=await CheckVersion(game,windowLifetime.Token,6000);
            if(result==null||result.Latest==null||windowLifetime.IsCancellationRequested)return;
            var match=results.Find(x=>Same(x.Hit.Repo,game.Repo));
            if(match!=null){
                match.Hit.Tag=result.Latest.Tag;match.Offer=result.Latest;
                if(page==Page.Results)RenderRows();
            }
        }catch(OperationCanceledException){}
    }
}
}
