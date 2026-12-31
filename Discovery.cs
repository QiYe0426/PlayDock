using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace PlayDock {
internal sealed partial class Shell {
    enum Page { Home, Results, Library, Settings }
    Page page, discoveryPage=Page.Home;
    GameSearch catalog;
    CancellationTokenSource finding;
    const string FindingGames="正在寻找十款游戏";
    SearchSession session;
    bool morePages;
    string message;
    readonly GameBatch results=new GameBatch();
    readonly GameBatch previousFeatured=new GameBatch();
    readonly GameBatch previousResults=new GameBatch();
    GameBatch PreviousBatch {get{return page==Page.Home?previousFeatured:previousResults;}}

    sealed class Result {
        public Task<ImageSource> Poster,Icon;
        public SearchHit Hit;
        public Release Offer;
        public bool Web { get {return !String.IsNullOrEmpty(Hit.WebUrl);} }
    }
    sealed class Row : INotifyPropertyChanged {
        internal Game Local;
        internal Result Match;
        public string Title {get;set;}
        public string Subtitle {get;set;}
        public string Source {get;set;}
        public string Description {get;set;}
        public string CardDescription {
            get{return Local!=null?(Local.Tag+"   "+(HasHint?Hint:"已安装")):Description;}
        }
        public string Hint {get;set;}
        public string Tip {get;set;}
        public string Action {get;set;}
        public bool Enabled {get;set;}
        public string Upgrade {get;set;}
        public bool HasUpgrade {get{return !String.IsNullOrEmpty(Upgrade);}}
        public bool HasMenu {get{return Action=="开始游戏";}}
        public bool Rumble {get;set;}
        ImageSource image,poster;
        public string Repo {get;set;}
        public bool HasPoster {get{return poster!=null;}}
        // Gameplay screenshots can bleed to the sides. Keep wordmarks intact.
        public bool FillPoster {
            get{return Rumble||Same(Repo,"luanti-org/luanti")||Same(Repo,"flareteam/flare-game")||
                Same(Repo,"yairm210/Unciv")||poster!=null&&poster.Width>=poster.Height*.94&&poster.Width<=poster.Height*1.05;}
        }
        public ImageSource Poster {
            get{return poster;}
            set{
                poster=value;
                var handler=PropertyChanged;
                if(handler!=null){
                    handler(this,new PropertyChangedEventArgs("Poster"));
                    handler(this,new PropertyChangedEventArgs("HasPoster"));
                    handler(this,new PropertyChangedEventArgs("FillPoster"));
                }
            }
        }
        public event PropertyChangedEventHandler PropertyChanged;
        public bool HasIcon {get{return image!=null;}}
        public ImageSource Icon {
            get{return image;}
            set{
                image=value;
                var handler=PropertyChanged;
                if(handler!=null){
                    handler(this,new PropertyChangedEventArgs("Icon"));
                    handler(this,new PropertyChangedEventArgs("HasIcon"));
                }
            }
        }
        public Brush Tile {get;set;}
        public Thickness Divider {get;set;}
        public bool HasDescription {get{return !String.IsNullOrWhiteSpace(Description);}}
        public bool HasHint {get{return !String.IsNullOrEmpty(Hint);}}
    }

    void SetTheme(bool dark) {
        var names="bg fg sub surface line lime quiet green warn".Split(' ');
        var colors=(dark?
            "0C1120 F7F9FF B7C1D4 161C2C 40ACBADD 9BED31 20B0C5EE ACF653 FFC193":
            "F6F7F9 191E2C 515E76 FFFFFF 458195AC 9BED31 1E476995 396914 994015").Split(' ');
        Show("Atmosphere",dark);
        for(int i=0;i<names.Length;i++) win.Resources[names[i]]=BrushOf("#"+colors[i]);
    }
    void ConnectDiscovery() {
        catalog=new GameSearch(store);
        ConnectShelf();
        ConnectGallery();
        Btn("Home").Click+=(s,e)=>{if(page!=discoveryPage)Navigate(discoveryPage);};
        Btn("BackHome").Click+=(s,e)=>{Navigate(Page.Home);search.Focus();};
        Btn("LibraryTab").Click+=(s,e)=>{if(page!=Page.Library)Navigate(Page.Library);};
        Btn("SettingsTab").Click+=(s,e)=>Navigate(Page.Settings);
        Btn("LoadMore").Click+=async(s,e)=>await LoadNextPage();
        Btn("PreviousBatch").Click+=(s,e)=>ShowPreviousBatch();
        Btn("Clear").Click+=(s,e)=>{Navigate(Page.Home);search.Focus();};
        search.TextChanged+=(s,e)=>{
            Show("Placeholder",search.Text.Length==0);
            Show("Clear",search.Text.Length>0);
            if(page==Page.Results) {
                if(finding!=null && search.Text!=activeTerm)StopDiscovery();
                UpdateBatchButtons();
            }
        };
        search.GotKeyboardFocus+=(s,e)=>Find<Border>("SearchBox").SetResourceReference(Border.BorderBrushProperty,"green");
        search.LostKeyboardFocus+=(s,e)=>Find<Border>("SearchBox").SetResourceReference(Border.BorderBrushProperty,"line");
        search.KeyDown+=async(s,e)=>{
            if(e.Key==System.Windows.Input.Key.Enter && !e.IsRepeat){e.Handled=true;await Submit();}
        };
        Btn("Go").Click+=async(s,e)=>await Submit();
        games.AddHandler(Button.ClickEvent,new RoutedEventHandler(RowClick));
    }
    string activeTerm;
    async Task Submit() {
        if(page==Page.Library||page==Page.Settings)return;
        if(finding!=null){StopDiscovery();return;}
        if(String.IsNullOrWhiteSpace(search.Text)){Navigate(Page.Home);search.Focus();return;}
        await Discover(search.Text.Trim());
    }
    void Navigate(Page next) {
        ClosePlayMenu();
        if(changingGames!=null){
            CancelLoad(ref changingGames);
            games.Visibility=Visibility.Visible;
            discoveryMessage="";
        }
        StopDiscovery(false);
        bool returning=(page==Page.Library||page==Page.Settings)&&next==discoveryPage;
        if(next==Page.Home&&discoveryPage==Page.Results){
            results.Discard();previousResults.Discard();
            session=null;morePages=false;activeTerm=null;
        }
        page=next;
        bool library=page==Page.Library, settings=page==Page.Settings;
        if(!library&&!settings)discoveryPage=page;
        if(page==Page.Home&&!returning)search.Clear();
        Btn("Home").Tag=!library&&!settings?"active":null;
        Btn("LibraryTab").Tag=library?"active":null;
        Btn("SettingsTab").Tag=settings?"active":null;
        Show("Scroller",!library&&!settings);
        Show("LibraryPanel",library);
        Show("SettingsPanel",settings);
        Show("SearchBox",!library&&!settings);
        Show("BackHome",page==Page.Results);
        if(!library)SetAmbient(null);
        if(settings)Text("DefaultInfo",store.DefaultRoot);
        if(library && filterBox.Text.Length>0){
            resetFilter=true;
            try{filterBox.Clear();}finally{resetFilter=false;}
        }
        Text("Placeholder","搜索 GitHub 游戏、玩法，或粘贴仓库链接");
        Show("Clear",search.Text.Length>0);
        Show("Placeholder",search.Text.Length==0);
        Text("Status",loadWarning??"");Text("Searching","");
        if(!library&&!settings&&!returning)Find<ScrollViewer>("Scroller").ScrollToHome();
        RenderRows();
    }
    void StopDiscovery(bool redraw=true) {
        if(finding==null)return;
        var old=finding;finding=null;old.Cancel();
        message="已停止搜索";
        Btn("Go").Content="搜索";
        if(redraw)RenderRows();
    }
    async Task Discover(string query) {
        StopDiscovery(false);activeTerm=query;search.Text=query;
        results.Discard();previousResults.Discard();morePages=false;
        session=catalog.Start(query,items);
        message=FindingGames;
        Navigate(Page.Results);
        await LoadNextPage();
    }
    void UpdateBatchButtons(){
        bool home=page==Page.Home;
        bool loading=changingGames!=null||finding!=null;
        bool valid=home||(page==Page.Results&&activeTerm==search.Text);
        Show("LoadMore",home||(valid&&morePages));
        Btn("LoadMore").IsEnabled=!loading;
        Btn("PreviousBatch").IsEnabled=valid&&!loading&&PreviousBatch.Count>0;
        Text("MoreLabel",loading?FindingGames:"换十款游戏");
    }
    void ReplaceBatch(GameBatch target,IEnumerable<SearchHit> hits,bool keepPrevious){
        if(keepPrevious)PreviousBatch.TakeFrom(target);
        else{PreviousBatch.Discard();target.Discard();}
        foreach(var hit in hits)target.Add(new Result{Hit=hit,Offer=hit.Offer});
        Find<ScrollViewer>("Scroller").ScrollToHome();
    }
    void ShowPreviousBatch(){
        if(PreviousBatch.Count==0||changingGames!=null||finding!=null)return;
        var current=page==Page.Home?featured:results;
        current.TakeFrom(PreviousBatch);
        if(page==Page.Home)discoveryMessage="";else message="";
        Find<ScrollViewer>("Scroller").ScrollToHome();
        RenderRows();
    }
    async Task LoadNextPage() {
        if(finding!=null)return;
        if(page==Page.Home){
            await RefreshFeatured(true);
            return;
        }
        if(page!=Page.Results||activeTerm!=search.Text)return;
        var owner=new CancellationTokenSource();finding=owner;
        Btn("Go").Content="停止";
        UpdateBatchButtons();
        message=FindingGames;
        Text("Searching",FindingGames);
        Show("Empty",false);
        string warning=null;
        try {
            var found=await session.Next(owner.Token,results.Count>0);
            if(owner!=finding)return;
            morePages=found.HasMore;
            warning=found.Warning;
            if(found.Hits.Count>0){
                ReplaceBatch(results,found.Hits,true);
            }else if(String.IsNullOrEmpty(warning)){
                warning=found.HasMore?"这批没有可用入口，可以再换一批。":"没有更多可用入口，请换个关键词试试。";
            }
        }catch(OperationCanceledException){warning="搜索超时，请重试。";}
         catch(Exception ex){warning="搜索失败。"+ex.Message;}
        finally {
            if(owner==finding){
                message=warning;
                finding=null;Btn("Go").Content="搜索";RenderRows();
            }
            owner.Dispose();
        }
    }
    Game Local(string repoId){return items.FirstOrDefault(g=>Same(g.Repo,repoId));}
    void RenderRows() {
        if(menuRow!=null){redrawAfterMenu=true;return;}
        if(page==Page.Settings)return;
        if(page==Page.Library){RenderShelf();return;}
        bool home=page==Page.Home;
        var rows=(home?featured:results).Select(r=>MakeRow(Local(r.Hit.Repo),r)).ToList();
        for(int i=1;i<rows.Count;i++)rows[i].Divider=new Thickness(0,1,0,0);
        games.ItemsSource=rows;
        Text("ResultLabel",home?"发现游戏":"GitHub 搜索结果");
        bool empty=rows.Count==0&&message!=FindingGames;
        Text("Searching",home?discoveryMessage:empty?"":String.IsNullOrEmpty(message)?rows.Count+" 个游戏入口":message);
        UpdateBatchButtons();
        Show("Empty",empty);
        Text("Empty",empty?message??"":"");
        LoadPictures(rows);
    }
    Row MakeRow(Game g,Result r) {
        string id=g==null?r.Hit.Repo:g.Repo, title=g==null?(Featured.Title(id)??id.Split('/')[1]):g.Title;
        bool island=Same(id,HomeRepo);
        var row=new Row{Local=g,Match=r,Title=title,Repo=id,Source="https://github.com/"+id,
            Rumble=island,Enabled=true,Description=r==null?"":r.Hit.Description,
            Tile=BrushOf(island?"#603625":Hues[(int)((uint)id.ToLowerInvariant().GetHashCode()%Hues.Length)])};
        if(r!=null){
            if(r.Poster!=null&&r.Poster.Status==TaskStatus.RanToCompletion)row.Poster=r.Poster.Result;
            if(r.Icon!=null&&r.Icon.Status==TaskStatus.RanToCompletion)row.Icon=r.Icon.Result;
        }
        row.Action="开始游戏";
        string version=g!=null?g.Tag:r.Offer!=null?r.Offer.Tag:r.Hit.Tag;
        row.Subtitle=(String.IsNullOrWhiteSpace(version)?"版本未标注":version)+"  来源："+id;
        if(g!=null) {
            row.Tip=g.Folder;
            row.Hint="已安装";
            if(page==Page.Home&&played.ContainsKey(id))row.Hint=When(played[id]);
            row.Upgrade=UpgradeFor(g);
            if(r!=null)try{Locate(g);}catch{row.Hint="文件缺失";row.Tip="点击重新下载或打开网页版。";}
        }else {
            row.Tip=r.Web?r.Hit.WebUrl:r.Offer==null?id:r.Offer.Tag;
            row.Hint=r.Web?"网页版":"可下载";
        }
        return row;
    }
    void RowClick(object sender,RoutedEventArgs e) {
        var button=e.OriginalSource as Button;
        var row=button==null?null:button.DataContext as Row;
        if(row==null||busy)return;
        Game g=row.Local;
        if(g!=null)selected=g;
        switch(button.Tag as string) {
            case "source":Open(row.Source,null);return;
            case "upgrade":
                Release newer;
                if(g!=null&&CanEdit()&&updates.TryGetValue(g.Repo,out newer))ShowInstall(newer);
                return;
            case "action":ShowPlayMenu(button,row);return;
        }
    }
}
}
