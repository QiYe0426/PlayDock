using System;
using System.Collections.Generic;
using System.Reflection;
using System.Linq;
using System.Threading.Tasks;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace PlayDock {
// These are captures from the game distributed alongside this executable.
// Other repositories can only use images returned for their own repo id.
internal static class Art {
    // Decode once, off the dispatcher. Only frozen bitmaps cross threads.
    internal static readonly Task<GameArt> Bundle=Task.Run(()=>new GameArt {
        Cover=Read("First.png",0),
        Stills=new ImageSource[]{Read("RumbleCover.png",640),Read("Hit.png",640),Read("Shadow.png",640)}
    });
    static BitmapSource Read(string name,int width) {
        using(var stream=Assembly.GetExecutingAssembly().GetManifestResourceStream(name)){
            if(stream==null)return null;
            var bitmap=new BitmapImage();
            bitmap.BeginInit();
            bitmap.CacheOption=BitmapCacheOption.OnLoad;
            if(width>0)bitmap.DecodePixelWidth=width;
            bitmap.StreamSource=stream;
            bitmap.EndInit();bitmap.Freeze();
            return bitmap;
        }
    }
}

// Measure against the available width, including when the vertical scrollbar
// appears. An incomplete page keeps exactly the same tile size and alignment.
public sealed class CoverGrid : Panel {
    int columns;
    double height;
    protected override Size MeasureOverride(Size available){
        double width=Double.IsInfinity(available.Width)?1000:available.Width;
        columns=width>=840?5:4;
        double cell=width/columns;
        height=Math.Max(168,Math.Min(308,Math.Round(cell*.97)));
        foreach(UIElement item in InternalChildren)item.Measure(new Size(cell,height));
        int rows=(InternalChildren.Count+columns-1)/columns;
        return new Size(width,rows*height);
    }
    protected override Size ArrangeOverride(Size size){
        double width=size.Width/columns;
        for(int i=0;i<InternalChildren.Count;i++){
            int col=i%columns;
            double left=Math.Round(col*width);
            var presenter=InternalChildren[i];
            presenter.Arrange(new Rect(left,(i/columns)*height,Math.Round((col+1)*width)-left,height));
            // Clip the artwork together with its hover treatment at the true
            // arranged size (including Windows per-monitor DPI rounding).
            if(VisualTreeHelper.GetChildrenCount(presenter)>0){
                var tile=VisualTreeHelper.GetChild(presenter,0) as FrameworkElement;
                if(tile==null)continue;
                var bounds=new Rect(tile.RenderSize);
                var clip=tile.Clip as RectangleGeometry;
                if(clip==null&&tile is Grid)new CardTransition((ContentPresenter)presenter,(Grid)tile);
                if(clip==null||clip.Rect!=bounds)tile.Clip=new RectangleGeometry(bounds,5,5);
            }
        }
        return size;
    }
}

internal sealed partial class Shell {
    readonly Task<GameArt> bundledArt=Art.Bundle;
    bool gridMode=true;
    readonly List<Result> featured=new List<Result>();
    Featured.Rotation rotation;
    CancellationTokenSource changingGames;
    string discoveryMessage="";
    void SetAmbient(ImageSource image){
        var ambient=Find<Image>("Ambient");
        if(ambient.Source==image)return;
        ambient.Source=image;
        Show("AmbientLayer",image!=null);
    }
    void ConnectGallery(){
        Find<Image>("WindowLight").Source=Glass.Window;
        Find<Image>("ShelfLight").Source=Glass.Shelf;
        rotation=new Featured.Rotation(data);
        win.Loaded+=FirstDiscovery;
        win.Closed+=(s,e)=>CancelLoad(ref changingGames);
        foreach(var hit in rotation.Initial())featured.Add(new Result{Hit=hit});
        Btn("GridView").Click+=(s,e)=>SetGalleryView(true);
        Btn("ListView").Click+=(s,e)=>SetGalleryView(false);
        SetGalleryView(true);
    }
    async void FirstDiscovery(object sender,RoutedEventArgs e){
        win.Loaded-=FirstDiscovery;
        if(page!=Page.Home)return;
        // Publish just one initial batch. Keep the offline fallback out of view
        // until we know whether the first GitHub search can fill the page.
        games.Visibility=Visibility.Hidden;
        try{await RefreshFeatured(false);}
        finally{games.Visibility=Visibility.Visible;}
    }
    async Task RefreshFeatured(bool keepPrevious){
        if(changingGames!=null||page!=Page.Home)return;
        var owner=changingGames=CancellationTokenSource.CreateLinkedTokenSource(windowLifetime.Token);
        discoveryMessage=FindingGames;
        Text("Searching",discoveryMessage);
        UpdateBatchButtons();
        try{
            var found=await rotation.Next(catalog,items,featured.Select(r=>r.Hit),owner.Token);
            if(owner!=changingGames||page!=Page.Home)return;
            discoveryMessage=found.Warning;
            if(found.Hits.Count==10){
                ReplaceBatch(featured,found.Hits,keepPrevious);
                rotation.Remember(found.Hits);
                RenderRows();
            }
        }catch(OperationCanceledException){}
        catch(Exception){
            if(owner==changingGames)discoveryMessage="暂时无法搜索 GitHub，已保留当前列表，请稍后重试。";
        }finally{
            if(owner==changingGames){
                changingGames=null;
                Text("Searching",discoveryMessage);
                UpdateBatchButtons();
            }
            owner.Dispose();
        }
    }
    void SetGalleryView(bool grid){
        bool changed=gridMode!=grid;
        gridMode=grid;
        Btn("GridView").Tag=grid?"active":null;
        Btn("ListView").Tag=grid?null:"active";
        games.ItemTemplate=(DataTemplate)win.Resources[grid?"GameCard":"GameRow"];
        games.ItemsPanel=new ItemsPanelTemplate(new FrameworkElementFactory(grid?typeof(CoverGrid):typeof(StackPanel)));
        if(!changed)return;
        Find<ScrollViewer>("Scroller").ScrollToHome();
        LoadPictures(games.Items.Cast<Row>());
    }
    async void LoadPictures(IEnumerable<Row> rows){
        CancelLoad(ref pictures);
        var owner=pictures=new CancellationTokenSource();
        try {
            await Task.WhenAll(rows.Select(row=>LoadPicture(row,owner.Token)));
        } finally {
            // A queued image may still register the token while a view change
            // cancels it. Dispose only once all thumbnail tasks have finished.
            if(pictures==owner)pictures=null;
            owner.Dispose();
        }
    }
    async Task LoadPicture(Row row,CancellationToken token) {
        if(token.IsCancellationRequested)return;
        if(row.Rumble){
            var art=await bundledArt;
            if(!token.IsCancellationRequested)row.Poster=art.Cover;
            return;
        }
        // Temporary startup cards must not race the installed artwork refresh.
        if(row.Local!=null&&page==Page.Home){
            try{
                if(gridMode)row.Poster=(await artwork.InstalledArt(row.Repo,token)).Cover;
                if(!row.HasPoster)row.Icon=await artwork.InstalledIcon(row.Repo,()=>GameFile(row.Local),token);
            }catch(OperationCanceledException){}
            return;
        }
        if(!gridMode){await LoadIcon(row,token);return;}
        if(row.HasPoster)return;
        try{
            var hit=row.Match==null?null:row.Match.Hit;
            var repoId=row.Local!=null?row.Local.Repo:hit.Repo;
            var poster=await artwork.Cover(repoId,hit==null?null:hit.WebUrl,null,token);
            if(token.IsCancellationRequested)return;
            if(poster==null)await LoadIcon(row,token);
            else row.Poster=poster;
        }catch(OperationCanceledException){}
    }
}
}
