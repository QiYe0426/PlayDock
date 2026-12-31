using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

namespace PlayDock {
internal static class LauncherUpdateTests {
    const string Latest="https://api.github.com/repos/QiYe0426/PlayDock/releases/latest";
    const string Page="https://github.com/QiYe0426/PlayDock/releases/tag/v1.0.16";
    const string Asset="https://github.com/QiYe0426/PlayDock/releases/download/v1.0.16/PlayDock-Windows-x64.zip";
    const string Redirect="https://release-assets.githubusercontent.com/github-production-release-asset/123/abc?sig=temporary";
    const string Notes="## 新功能\n- 图标缓存\n- 更快的启动";
    static readonly byte[] Bytes=Encoding.UTF8.GetBytes(new string('p',140000));
    static readonly CancellationToken None=CancellationToken.None;
    static readonly Version Current=new Version(1,0,15,0);
    static int checks;
    static void Assert(bool value,string label){
        if(!value)throw new Exception(label);
        checks++;
    }
    static string Digest(byte[] bytes){
        using(var sha=SHA256.Create())return BitConverter.ToString(sha.ComputeHash(bytes)).Replace("-","").ToLowerInvariant();
    }
    static string Metadata(bool duplicate=false){
        var asset=new {name="PlayDock-Windows-x64.zip",browser_download_url=Asset,size=Bytes.Length,
            digest="sha256:"+Digest(Bytes),state="uploaded"};
        return new JavaScriptSerializer().Serialize(new {
            draft=false,prerelease=false,tag_name="v1.0.16",html_url=Page,body=Notes,
            assets=duplicate?new[]{asset,asset}:new[]{asset}
        });
    }
    sealed class Observer:IProgress<int>{
        internal List<int> Values=new List<int>();
        internal CancellationTokenSource Stop;
        public void Report(int value){
            Values.Add(value);
            if(Stop!=null&&value>0)Stop.Cancel();
        }
    }
    sealed class Server:HttpMessageHandler{
        internal int requests;
        internal bool leaked;
        internal string json=Metadata(), redirect=Redirect;
        internal byte[] package=Bytes;
        internal bool loop;
        internal int limit,authorized;
        internal string remaining;
        internal HttpStatusCode authenticatedReply=HttpStatusCode.OK;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken ct){
            requests++;
            var url=request.RequestUri.AbsoluteUri;
            if(request.Headers.Contains("Cookie"))leaked=true;
            var auth=request.Headers.Authorization;
            if(auth!=null){
                authorized++;
                if(url!=Latest||remaining!="0"||limit==0||auth.Scheme!="Bearer"||auth.Parameter!="test-account")leaked=true;
            }
            if(url==Latest){
                var response=new HttpResponseMessage(auth!=null?authenticatedReply:limit==0?HttpStatusCode.OK:(HttpStatusCode)limit){
                    Content=new StringContent(json,Encoding.UTF8,"application/json")
                };
                if(remaining!=null)response.Headers.Add("X-RateLimit-Remaining",remaining);
                if(response.StatusCode==HttpStatusCode.Found)response.Headers.Location=new Uri(Redirect);
                return Task.FromResult(response);
            }
            if(url==Asset||loop){
                var reply=new HttpResponseMessage(HttpStatusCode.Found);
                reply.Headers.Location=new Uri(redirect);
                return Task.FromResult(reply);
            }
            if(url!=Redirect)leaked=true;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK){Content=new ByteArrayContent(package)});
        }
    }
    static async Task Reject(Func<Task> action,string reason){
        try{await action();}
        catch(IOException ex){
            Assert(!ex.Message.Contains("sig=")&&!ex.Message.Contains("https://"),reason+" exposed URL");
            return;
        }
        throw new Exception(reason);
    }
    static async Task CheckQuota(){
        var fake=new Server();
        using(var http=new HttpClient(fake)){
            int reads=0;
            string session="test-account";
            var service=new LauncherUpdate(http,()=>{reads++;return session;});
            await service.Check(Current,None);
            fake.limit=403;
            await Reject(()=>service.Check(Current,None),"403 without quota headers");
            fake.remaining="20";
            await Reject(()=>service.Check(Current,None),"non-quota 403");
            Assert(reads==0&&fake.requests==3,"only access token on exhausted quota");
            fake.remaining="0";
            var offer=await service.Check(Current,None);
            Assert(offer!=null&&reads==1&&fake.requests==5&&fake.authorized==1,"retry latest with account");
            LauncherUpdate.Cleanup(await service.Download(offer,null,None));
            Assert(!fake.leaked&&reads==1&&fake.authorized==1,"downloads stay anonymous");
            fake.limit=429;
            session=null;
            int before=fake.requests;
            await Reject(()=>service.Check(Current,None),"signed out");
            Assert(fake.requests==before+1&&reads==2&&fake.authorized==1,"honor live sign-out");
            session="test-account";
            foreach(var status in new[]{(HttpStatusCode)429,HttpStatusCode.Found}){
                fake.authenticatedReply=status;
                before=fake.requests;
                await Reject(()=>service.Check(Current,None),"no further retries or redirects");
                Assert(fake.requests==before+2&&!fake.leaked,"never follow an authenticated redirect");
            }
            using(var stop=new CancellationTokenSource()){
                var canceled=new LauncherUpdate(http,()=>{stop.Cancel();return session;});
                before=fake.requests;
                try{await canceled.Check(Current,stop.Token);throw new Exception("cancellation ignored");}
                catch(OperationCanceledException){Assert(fake.requests==before+1,"cancel before authenticated retry");}
            }
        }
    }
    static async Task Run(string temp){
        await CheckQuota();
        var fake=new Server();
        using(var http=new HttpClient(fake)){
            var service=new LauncherUpdate(http);
            var offer=await service.Check(Current,None);
            Assert(offer!=null&&offer.Version.ToString()=="1.0.16"&&offer.Sha256==Digest(Bytes)&&
                   offer.Size==Bytes.Length&&offer.Notes==Notes&&fake.requests==1,"metadata only");
            foreach(var version in new[]{"1.0.16","1.0.16.0","1.0.16.1","1.0.17","2.0.0.0"})
                Assert(await service.Check(new Version(version),None)==null,"no downgrade or repeat "+version);
            foreach(var bad in new[]{Metadata().Replace("false","true"),Metadata().Replace("v1.0.16","v1.0.16-beta"),
                Metadata().Replace("v1.0.16","v01.0.16"),Metadata().Replace("v1.0.16","v1.0.65535")}){
                fake.json=bad;
                Assert(await service.Check(Current,None)==null,"reject draft or invalid tag");
            }
            foreach(var bad in new[]{Metadata(true),Metadata().Replace(Page,Page+"-other"),Metadata().Replace(Asset,Asset+"?url=other"),
                Metadata().Replace("QiYe0426/PlayDock","other/PlayDock"),Metadata().Replace("sha256:","sha1:"),
                Metadata().Replace(Digest(Bytes),"abcd"),Metadata().Replace("uploaded","draft"),
                Metadata().Replace(Bytes.Length.ToString(),"900000000"),"{","null",new string('a',600000)}){
                fake.json=bad;
                await Reject(()=>service.Check(Current,None),"reject invalid release");
            }
            fake.limit=429;
            fake.remaining="0";
            await Reject(()=>service.Check(Current,None),"rate limit");
            var observer=new Observer();
            string file=await service.Download(offer,observer,None);
            try{
                Assert(File.ReadAllBytes(file).SequenceEqual(Bytes),"verified contents");
                Assert(observer.Values.First()==0&&observer.Values.Last()==100&&
                       observer.Values.SequenceEqual(observer.Values.OrderBy(x=>x)),"download progress");
            }finally{LauncherUpdate.Cleanup(file);}
            Assert(!Directory.Exists(Path.GetDirectoryName(file)),"clean after successful download");
            foreach(var redirect in new[]{"http://release-assets.githubusercontent.com/package","https://github.com/other/repo",
                "https://release-assets.githubusercontent.com.evil.invalid/package","https://user@objects.githubusercontent.com/package",
                "https://release-assets.githubusercontent.com:8443/package","https://127.0.0.1/test"}){
                fake.redirect=redirect;
                int before=fake.requests;
                await Reject(()=>service.Download(offer,null,None),"unsafe redirect");
                Assert(fake.requests==before+1,"contacted untrusted host");
            }
            fake.redirect=Redirect;
            fake.loop=true;
            await Reject(()=>service.Download(offer,null,None),"redirect loop");
            fake.loop=false;
            fake.package=new byte[Bytes.Length-1];
            await Reject(()=>service.Download(offer,null,None),"length mismatch");
            fake.package=new byte[Bytes.Length];
            observer=new Observer();
            await Reject(()=>service.Download(offer,observer,None),"digest mismatch");
            Assert(!observer.Values.Contains(100),"verified progress only");
            fake.package=Bytes;
            using(var stop=new CancellationTokenSource()){
                observer=new Observer{Stop=stop};
                try{await service.Download(offer,observer,stop.Token);throw new Exception("cancel ignored");}
                catch(OperationCanceledException){Assert(stop.IsCancellationRequested,"canceled token");}
            }
            Assert(!fake.leaked,"unexpected outgoing request");
            Assert(!Directory.EnumerateDirectories(temp,"PlayDock-update-*").Any(),"no partial files");
        }
        Console.WriteLine("PlayDock launcher update passed "+checks+" checks.");
    }
    public static void Main(string[] args){
        var old=Environment.GetEnvironmentVariable("TMP");
        string temp=Directory.CreateDirectory(Path.Combine(Path.GetTempPath(),"PlayDock-tests-"+Guid.NewGuid().ToString("N"))).FullName;
        try{
            Environment.SetEnvironmentVariable("TMP",temp);
            Run(temp).GetAwaiter().GetResult();
            if(args.Contains("--live")){
                var live=new LauncherUpdate().Check(new Version(0,0,0,0),None).GetAwaiter().GetResult();
                if(live==null)throw new Exception("Missing release");
                Console.WriteLine("GitHub v"+live.Version+" "+live.Size+" bytes sha256="+live.Sha256+" notes="+live.Notes.Length);
            }
        }catch(Exception ex){
            Console.Error.WriteLine(ex.GetType().Name+" "+ex.Message);
            Environment.ExitCode=1;
        }finally{
            Environment.SetEnvironmentVariable("TMP",old);
            Directory.Delete(temp);
        }
    }
}
}
