using System;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Controls;
using System.Windows.Threading;
using System.Web.Script.Serialization;
namespace PlayDock {
internal sealed partial class Shell {
    sealed class FakeStore : HttpMessageHandler {
        public string version="v1";
        public int downloads;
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
            if(request.RequestUri.Host=="api.github.com") {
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
        var ui=new Shell(dir,library);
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
        ui=new Shell(dir,library);
        if(ui.items.Count!=count || ui.selected.Tag!="v1.7.0" || ui.selected.Title!=ui.bundled.Title ||
            !File.Exists(ui.Locate(ui.selected)))throw new Exception("ZIP should replace the single shelf entry");
        var older=ui.selected;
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
        ui=new Shell(dir,library);
        if(ui.items.Count!=count || ui.selected.Tag!="v1.10.0")throw new Exception("keep highest installed release");
        transport.version="v1.9.9";
        ui.OpenLookup(ui.selected);
        await ui.Fetch();
        if(ui.release!=null || ui.choices.Items.Count!=0)throw new Exception("installed version higher than GitHub");
        ui.Dismiss();
        ui.Manage(ui.selected);
        ui.RemoveGame();
        ui=new Shell(dir,library);
        if(ui.items.Count!=count || ui.selected!=ui.bundled || !File.Exists(ui.Locate(newer)))
            throw new Exception("restore bundled copy and retain newer files");
    }
    static void RunTests(string root){
        var transport=new FakeStore();
        var library=new GameLibrary(root,new HttpClient(transport));
        var dir=Path.Combine(root,"PlayDock");
        var ui=new Shell(dir,library);
        ui.Smoke(root);
        var frame=new DispatcherFrame();
        Exception error=null;
        Dispatcher.CurrentDispatcher.BeginInvoke(new Action(async delegate{
            try{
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
                var copy=new Shell(dir,library);
                if(copy.items.Count!=3 || copy.items[2].Tag!="v2" || copy.items[1].Tag!="v1")throw new Exception("reload after update");
                copy.Select(copy.items[2]);copy.games.SelectedIndex=2;
                copy.Snapshot(Path.Combine(root,"games.png"));
                copy.Manage(copy.selected);
                copy.RemoveGame();
                if(new Shell(dir,library).items.Count!=2)throw new Exception("remove");
                await CheckBundle(dir,library,transport);
            }catch(Exception e){error=e;}
            finally{frame.Continue=false;}
        }));
        Dispatcher.PushFrame(frame);
        if(error!=null)throw new Exception("PlayDock integration test failed",error);
    }
}
}
