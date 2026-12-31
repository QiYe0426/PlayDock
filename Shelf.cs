using System;
using System.Linq;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace PlayDock {
internal sealed partial class Shell {
    ListBox shelfList;
    TextBox filterBox;
    readonly Artwork artwork;
    CancellationTokenSource pictures;
    void ConnectShelf(){
        shelfList=Find<ListBox>("ShelfList");
        filterBox=Find<TextBox>("LibraryFilter");
        for(int i=0;i<3;i++){
            var frame=(Border)Find<Image>("LibraryShot"+i).Parent;
            frame.SizeChanged+=(s,e)=>{
                ((Border)s).Clip=new RectangleGeometry(new Rect(e.NewSize),5,5);
            };
        }
        filterBox.TextChanged+=(s,e)=>{
            Show("FilterHint",filterBox.Text.Length==0);
            Show("ClearFilter",filterBox.Text.Length!=0);
            if(page==Page.Library&&!resetFilter)RenderRows();
        };
        Btn("ClearFilter").Click+=(s,e)=>{filterBox.Clear();filterBox.Focus();};
        shelfList.SelectionChanged+=(s,e)=>SelectDetail(shelfList.SelectedItem as Row);
        shelfList.MouseDoubleClick+=async(s,e)=>{
            if(e.ChangedButton!=MouseButton.Left)return;
            var item=ItemsControl.ContainerFromElement(shelfList,e.OriginalSource as DependencyObject) as ListBoxItem;
            if(item==null||item.Content!=shelfList.SelectedItem)return;
            e.Handled=true;
            await LaunchSelection();
        };
        shelfList.PreviewKeyDown+=async(s,e)=>{
            if(e.Key==Key.Enter&&!e.IsRepeat){e.Handled=true;await LaunchSelection();}
        };
        Btn("LibraryPlay").Click+=(s,e)=>{
            var row=shelfList.SelectedItem as Row;
            if(row!=null)ShowPlayMenu(Btn("LibraryPlay"),row);
        };
        Btn("LibraryManage").Click+=(s,e)=>{if(selected!=null&&CanEdit())Manage(selected);};
        Btn("LibraryUpgrade").Click+=(s,e)=>{
            Release offer;
            if(selected!=null&&CanEdit()&&updates.TryGetValue(selected.Repo,out offer))ShowInstall(offer);
        };
        Btn("DetailSource").Click+=(s,e)=>{
            var row=shelfList.SelectedItem as Row;
            if(row!=null)Open(row.Source,null);
        };
        win.Closed+=(s,e)=>CancelLoad(ref pictures);
        PrepareShelf();
        previewGame=items[0];
        preview=ReadShelfArt(previewGame,windowLifetime.Token);
    }
    async Task LaunchSelection(){
        var row=shelfList.SelectedItem as Row;
        if(row==null||busy||mode!=null||page!=Page.Library)return;
        await StartLocal(row.Local);
    }
    static void CancelLoad(ref CancellationTokenSource owner){
        if(owner==null)return;
        var active=owner;
        owner=null;
        active.Cancel();
    }
    void CancelPictures(){
        CancelLoad(ref pictures);
    }
    string GameFile(Game g){
        if(g==null)return null;
        try{return Locate(g);}catch{return null;}
    }
    async Task LoadIcon(Row row,CancellationToken token){
        if(row.Rumble||row.HasIcon)return;
        try{
            var hit=row.Match==null?null:row.Match.Hit;
            var repoId=row.Local!=null?row.Local.Repo:hit.Repo;
            var icon=await artwork.Icon(repoId,hit==null?null:hit.WebUrl,GameFile(row.Local),token);
            if(!token.IsCancellationRequested&&icon!=null)row.Icon=icon;
        }catch(OperationCanceledException){}
    }
    List<Row> shelfRows;
    Game previewGame;
    Task<GameArt> preview;
    bool resetFilter;
    string UpgradeFor(Game game) {
        Release offer;
        return updates.TryGetValue(game.Repo,out offer)?"更新到 "+offer.Tag:null;
    }
    // Keep the list and its decoded icons until an installation or version changes.
    void PrepareShelf() {
        bool unchanged=shelfRows!=null && shelfRows.Count==items.Count;
        for(int i=0;unchanged && i<items.Count;i++){
            var row=shelfRows[i];
            var game=items[i];
            unchanged=row.Local==game && row.Title==game.Title && row.Upgrade==UpgradeFor(game);
        }
        if(unchanged)return;
        var previous=shelfRows==null?null:shelfRows.ToDictionary(r=>r.Local);
        shelfRows=new List<Row>(items.Count);
        foreach(var game in items) {
            Row row;
            if(previous==null || !previous.TryGetValue(game,out row) || row.Title!=game.Title || row.Upgrade!=UpgradeFor(game)){
                row=MakeRow(game,null);
                if(!row.Rumble)ReadShelfIcon(row);
            }
            shelfRows.Add(row);
        }
    }
    async void ReadShelfIcon(Row row) {
        try{
            var icon=await artwork.InstalledIcon(row.Repo,()=>GameFile(row.Local),windowLifetime.Token);
            if(!row.HasIcon)row.Icon=icon;
        }
        catch(OperationCanceledException){}
    }
    void RenderShelf(){
        PrepareShelf();
        var query=filterBox.Text.Trim();
        var rows=query.Length==0?shelfRows:shelfRows.Where(r=>(r.Title+" "+r.Repo).IndexOf(query,StringComparison.OrdinalIgnoreCase)>=0).ToList();
        Text("LibraryCount",rows.Count.ToString());
        var match=rows.Find(r=>r.Local==selected)??rows.FirstOrDefault();
        if(shelfList.ItemsSource!=rows)shelfList.ItemsSource=rows;
        Show("NothingSelected",match==null);Show("Details",match!=null);
        if(match==null){SetAmbient(null);return;}
        if(shelfList.SelectedItem!=match){
            shelfList.SelectedItem=match;
            shelfList.ScrollIntoView(match);
        }else if(previewGame!=match.Local){
            SelectDetail(match);
        }else{
            ShowLastPlayed(match.Local);
            SetAmbient(Find<Image>("Cover").Source);
        }
    }
    void ShowCover(ImageSource art){
        var image=Find<Image>("Cover");
        image.Source=art;
        bool portrait=art!=null&&art.Width<art.Height*1.25;
        image.Stretch=portrait||art!=null&&art.Width>=art.Height*1.95?Stretch.Uniform:Stretch.UniformToFill;
        image.HorizontalAlignment=HorizontalAlignment.Center;
        image.VerticalAlignment=image.Stretch==Stretch.UniformToFill?VerticalAlignment.Top:VerticalAlignment.Center;
        Show("LargeIcon",art==null);
        if(page==Page.Library)SetAmbient(art);
    }
    void ShowStills(ImageSource[] screenshots){
        int count=0;
        for(int i=0;i<3;i++){
            var still=Find<Image>("LibraryShot"+i);
            still.Source=screenshots!=null&&i<screenshots.Length?screenshots[i]:null;
            if(still.Source!=null)count++;
            ((Border)still.Parent).Visibility=still.Source==null?Visibility.Collapsed:Visibility.Visible;
        }
        Show("StillStrip",count>0);
        Find<Grid>("Details").RowDefinitions[2].Height=count>0?new GridLength(28,GridUnitType.Star):new GridLength(0);
    }
    void ShowLastPlayed(Game game) {
        long ticks;
        var last="还没玩过";
        if(played.TryGetValue(game.Repo,out ticks)){
            var date=new DateTime(ticks,DateTimeKind.Utc).ToLocalTime();
            last=When(ticks)+(date.Date>=DateTime.Today.AddDays(-1)?" "+date.ToString("HH:mm"):"");
        }
        Text("LastPlayed",last);
    }
    async void SelectDetail(Row row){
        if(row==null)return;
        selected=row.Local;
        Text("DetailVersion",row.Local.Tag);
        Text("DetailRepo",row.Local.Repo);Btn("DetailSource").ToolTip=row.Source;
        ShowLastPlayed(selected);
        Show("LibraryUpgrade",row.HasUpgrade);Text("UpgradeText",row.Upgrade??"");
        Find<ContentControl>("LargeIcon").Content=row;
        if(previewGame!=selected){
            previewGame=selected;
            preview=ReadShelfArt(selected,windowLifetime.Token);
        }
        var pendingArt=preview;
        if(!pendingArt.IsCompleted){
            var fallback=row.Rumble&&bundledArt.Status==TaskStatus.RanToCompletion?bundledArt.Result:null;
            ShowStills(fallback==null?null:fallback.Stills);
            ShowCover(fallback==null?null:fallback.Cover);
        }
        try{
            var album=await pendingArt.ConfigureAwait(false);
            Action display=()=>{
                if(windowLifetime.IsCancellationRequested||pendingArt!=preview||previewGame!=row.Local||row!=shelfList.SelectedItem)return;
                ShowCover(album.Cover);
                ShowStills(album.Stills);
            };
            if(win.Dispatcher.CheckAccess())display();
            else await win.Dispatcher.InvokeAsync(display);
        }catch(OperationCanceledException){}
    }

    async Task<GameArt> ReadShelfArt(Game game,CancellationToken token){
        var album=await artwork.InstalledArt(game.Repo,token).ConfigureAwait(false);
        if(IsRumble(game)){
            var fallback=await bundledArt.ConfigureAwait(false);
            if(album.Cover==null)album.Cover=fallback.Cover;
            if(album.Stills.Length==0)album.Stills=fallback.Stills;
        }
        return album;
    }

    // The startup queue is independent of tab navigation and release checks.
    async Task RefreshLibraryArt(CancellationToken token){
        var queue=new Queue<Game>(items);
        await Task.WhenAll(RefreshNextArt(queue,token),RefreshNextArt(queue,token));
    }
    async Task RefreshNextArt(Queue<Game> queue,CancellationToken token){
        while(queue.Count!=0&&!token.IsCancellationRequested){
            var game=queue.Dequeue();
            if(Local(game.Repo)==game)await RefreshGameArt(game,token);
        }
    }
    async void CacheInstalledArt(Game game){
        await RefreshGameArt(game,windowLifetime.Token);
    }
    async Task RefreshGameArt(Game game,CancellationToken token){
        try{
            await artwork.Stills(game.Repo,token,true);
            if(Local(game.Repo)!=game||token.IsCancellationRequested)return;
            if(previewGame==game){
                var album=await ReadShelfArt(game,token);
                if(previewGame==game&&Local(game.Repo)==game&&!token.IsCancellationRequested){
                    // Publish the completed album in one pass. Do not clear the
                    // displayed image or restart selection while refreshing it.
                    preview=Task.FromResult(album);
                    var row=shelfList.SelectedItem as Row;
                    if(row!=null&&row.Local==game){
                        ShowCover(album.Cover);
                        ShowStills(album.Stills);
                    }
                }
            }
            if(IsRumble(game)||token.IsCancellationRequested)return;
            var icon=await artwork.RefreshIcon(game.Repo,()=>GameFile(game),token);
            var entry=shelfRows.FirstOrDefault(r=>r.Local==game);
            if(icon!=null&&entry!=null&&!token.IsCancellationRequested)entry.Icon=icon;
        }catch(OperationCanceledException){}
    }
}
}
