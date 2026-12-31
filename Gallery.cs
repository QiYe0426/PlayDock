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
    readonly GameBatch featured=new GameBatch();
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
        win.Closed+=(s,e)=>{
            CancelLoad(ref changingGames);
            featured.Discard();previousFeatured.Discard();
            results.Discard();previousResults.Discard();
            games.ItemsSource=null;
        };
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
    // Moving a batch into history transfers its in-flight requests too.
    sealed class GameBatch : List<Result> {
        internal Artwork Images;
        internal CancellationTokenSource Lifetime;
        internal void TakeFrom(GameBatch from){
            Discard();
            AddRange(from);
            Images=from.Images;Lifetime=from.Lifetime;
            from.Clear();from.Images=null;from.Lifetime=null;
        }
        internal void Discard(){
            var source=Lifetime;
            Lifetime=null;Images=null;
            if(source!=null){
                source.Cancel();
                var pending=this.SelectMany(r=>new[]{r.Poster,r.Icon}).Where(t=>t!=null&&!t.IsCompleted).ToArray();
                if(pending.Length==0)source.Dispose();
                else Task.WhenAll(pending).ContinueWith(t=>source.Dispose(),TaskScheduler.Default);
            }
            Clear();
        }
    }

    void LoadPictures(IEnumerable<Row> rows){
        var batch=page==Page.Home?featured:results;
        if(batch.Count==0)return;
        if(batch.Images==null){
            batch.Images=artwork.ForPage();
            batch.Lifetime=new CancellationTokenSource();
        }
        foreach(var row in rows)LoadPicture(row,batch.Images,batch.Lifetime.Token,gridMode);
    }
    async Task<ImageSource> ReadPoster(Row row,Artwork images,CancellationToken token){
        if(row.Rumble)return (await bundledArt).Cover;
        if(row.Local!=null)return (await artwork.InstalledArt(row.Repo,token)).Cover;
        return await images.Cover(row.Repo,row.Match.Hit.WebUrl,null,token);
    }
    async void LoadPicture(Row row,Artwork images,CancellationToken token,bool grid) {
        var result=row.Match;
        if(result==null)return;
        try{
            if(grid){
                var poster=await (result.Poster??(result.Poster=ReadPoster(row,images,token)));
                if(token.IsCancellationRequested)return;
                if(poster!=null){row.Poster=poster;return;}
            }
            if(row.Rumble||row.HasIcon||token.IsCancellationRequested)return;
            if(result.Icon==null){
                result.Icon=row.Local!=null
                    ?artwork.InstalledIcon(row.Repo,()=>GameFile(row.Local),token)
                    :images.Icon(row.Repo,result.Hit.WebUrl,null,token);
            }
            var icon=await result.Icon;
            if(!token.IsCancellationRequested)row.Icon=icon;
        }catch(OperationCanceledException){}
    }
}
}
