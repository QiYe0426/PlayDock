using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

namespace PlayDock {
internal static class IdentityTests {
    const string App = "PlayDockTestClient";
    const string Service = "https://login.example.org/oauth";
    const string State = "abcdefghijklmnopqrstuvwxyz0123456789ABCDEFG";
    static readonly JavaScriptSerializer Json = new JavaScriptSerializer();

    static void Check(bool ok, string message) {
        if (!ok) throw new Exception(message);
    }

    sealed class Transport : HttpMessageHandler {
        public string Challenge;
        public int Port, Completions;
        public bool WrongState;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) {
            Check(request.Headers.Authorization == null, "no tokens");
            if (request.Method == HttpMethod.Get) {
                Check(request.RequestUri.Host == "avatars.githubusercontent.com", "avatar origin");
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            }
            var data = Json.DeserializeObject(await request.Content.ReadAsStringAsync()) as System.Collections.Generic.Dictionary<string,object>;
            if (request.RequestUri.AbsoluteUri == Service+"/start") {
                Challenge = (string)data["challenge"];
                Port = (int)data["port"];
                Check((string)data["clientId"] == App && Challenge.Length == 43, "PKCE start");
                return Reply(new { state=State });
            }
            Check(request.RequestUri.AbsoluteUri == Service+"/complete", "identity service origin");
            Check((string)data["state"] == State && (string)data["code"] == "test-code", "callback values");
            Check(GitHubIdentity.Challenge((string)data["verifier"]) == Challenge, "PKCE binding");
            Completions++;
            return Reply(new { state=WrongState ? new string('x',43) : State, id=1234567, login="test-user",
                avatarUrl="https://avatars.githubusercontent.com/u/1234567?v=4" });
        }
        static HttpResponseMessage Reply(object value) {
            return new HttpResponseMessage(HttpStatusCode.OK) { Content=new StringContent(Json.Serialize(value)) };
        }
    }

    static async Task<string> Callback(int port, string state) {
        using (var tcp = new TcpClient()) {
            await tcp.ConnectAsync(IPAddress.Loopback, port);
            var stream=tcp.GetStream();
            byte[] message=Encoding.ASCII.GetBytes("GET /callback?code=test-code&state="+state+
                " HTTP/1.1\r\nHost: 127.0.0.1:"+port+"\r\nConnection: close\r\n\r\n");
            await stream.WriteAsync(message,0,message.Length);
            using(var r=new StreamReader(stream))return await r.ReadToEndAsync();
        }
    }
    static async Task Browser(Transport handler,string url) {
        Check(url.StartsWith("https://github.com/login/oauth/authorize?client_id="+App), "browser host");
        Check(url.Contains("code_challenge_method=S256") && url.Contains("code_challenge="+handler.Challenge), "PKCE parameters");
        Check(url.Contains("state="+State) && url.Contains(Uri.EscapeDataString("http://127.0.0.1:"+handler.Port+"/callback")), "loopback binding");
        Check(!url.Contains("client_secret") && url.Contains("&scope=&"), "only public profile");
        int before=handler.Completions;
        var wrong=await Callback(handler.Port,"wrong");
        Check(!wrong.Contains("200 OK") && handler.Completions==before,"reject unrelated callback");
        var ok=await Callback(handler.Port,State);
        Check(ok.Contains("200 OK") && !ok.Contains(State) && !ok.Contains("test-code"),"complete callback");
    }

    static async Task Run(string dir) {
        var handler=new Transport();
        using (var http=new HttpClient(handler)) {
            Task browser=null;
            var identity=new GitHubIdentity(dir,App,Service,http,url=>browser=Browser(handler,url));
            Check(identity.Configured && identity.Current==null,"initial state");
            Check(!identity.UsesDevice,"dedicated service wins");
            Check(!new GitHubIdentity(dir,null,null,http,null).Configured,"unconfigured login");
            Check(!new GitHubIdentity(dir,App,"http://login.example.org",http,null).Configured,"HTTPS required");
            Check(!new GitHubIdentity(dir,"",Service,http,null).Configured,"empty registration");
            using(var timer=new CancellationTokenSource(8000)) {
                var user=await identity.SignIn(timer.Token);
                await browser;
                Check(user.Login=="test-user" && user.Id==1234567 && identity.Current==user,"public identity");
                Check(identity.AccessToken==null,"profile-only browser service");
                Check(await identity.Avatar(timer.Token)==null,"avatar fallback");
                var restored=new GitHubIdentity(dir,App,Service,http,null);
                Check(restored.Current.Login==user.Login,"restore profile");
                restored.Current.AvatarUrl="https://other.example.org/u/1234567";
                Check(await restored.Avatar(timer.Token)==null,"reject other avatar origins");
                restored.SignOut();
                Check(restored.Current==null && !File.Exists(Path.Combine(dir,"profile.json")),"clear cached profile");
                handler.WrongState=true;
                try {
                    await identity.SignIn(timer.Token);
                    throw new Exception("accepted wrong response binding");
                } catch(InvalidDataException) {}
                await browser;
                Check(!File.Exists(Path.Combine(dir,"profile.json")),"failed sign-in not cached");
            }
            using (var cancel=new CancellationTokenSource()) {
                var listener=new GitHubIdentity(dir,App,Service,http,url=>cancel.Cancel());
                try {
                    await listener.SignIn(cancel.Token);
                    throw new Exception("cancel failed");
                } catch(OperationCanceledException) {}
            }
        }
    }
    const string DevicePage="https://github.com/login/device";
    sealed class DeviceTransport : HttpMessageHandler {
        public int Polls, Reads, Starts;
        public string Scenario;
        public string Url=DevicePage;
        public string Token="transient";
        public int? Lifetime;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) {
            var path=request.RequestUri.AbsoluteUri;
            Check(request.Headers.UserAgent.Count>0 && request.Headers.Accept.Count>0,"GitHub headers");
            if(path=="https://api.github.com/user") {
                Reads++;
                Check(request.Method==HttpMethod.Get && request.Headers.Authorization.ToString()=="Bearer "+Token,"GET /user only");
                return JsonResponse(new {id=7654321,login="device-user",avatar_url="https://avatars.githubusercontent.com/u/7654321?v=4",email="ignored@example.org"});
            }
            Check(request.Method==HttpMethod.Post && request.Headers.Authorization==null,"no default authorization");
            var body=Uri.UnescapeDataString(await request.Content.ReadAsStringAsync());
            if(path==DevicePage+"/code") {
                Starts++;
                Check(body=="client_id="+App,"client ID only");
                if(Scenario=="disabled")return JsonResponse(new {error="device_flow_disabled"});
                return JsonResponse(new {verification_uri=Url,device_code=new string('a',40),
                    user_code="ABCD-EFGH",expires_in=Scenario=="timeout"?1:900,interval=5});
            }
            Check(path=="https://github.com/login/oauth/access_token" && body.Contains("device_code="+new string('a',40))
                && body.Contains("client_id="+App) && body.Contains("grant_type=urn:ietf:params:oauth:grant-type:device_code")
                && !body.Contains("secret") && !body.Contains("scope"),"device grant parameters");
            Polls++;
            if(Scenario=="denied")return JsonResponse(new {error="access_denied"});
            if(Scenario=="expired")return JsonResponse(new {error="expired_token"});
            if(Polls==1)return JsonResponse(new {error="authorization_pending"});
            if(Polls==2)return JsonResponse(new {error="slow_down",interval=11});
            return JsonResponse(new {access_token=Token,expires_in=Lifetime,token_type="bearer",scope=Scenario=="scope"?"repo":"",refresh_token="ignored-refresh"});
        }
        static HttpResponseMessage JsonResponse(object data) {
            return new HttpResponseMessage(HttpStatusCode.OK){Content=new StringContent(Json.Serialize(data))};
        }
    }
    static async Task Device(string dir, string scenario) {
        var mock=new DeviceTransport{Scenario=scenario};
        if(scenario=="foreign")mock.Url="https://untrusted.example.org/";
        using(var client=new HttpClient(mock))
        using(var ct=new CancellationTokenSource(4000)) {
            string displayed=null, opened=null;
            var waits=new System.Collections.Generic.List<int>();
            var identity=new GitHubIdentity(dir,App,null,client,url=>{
                Check(displayed=="ABCD-EFGH","show code before browser");
                opened=url;
            },(ms,token)=>{
                waits.Add(ms);
                if(scenario=="cancel")ct.Cancel();
                if(scenario=="timeout")return Task.Delay(ms,token);
                token.ThrowIfCancellationRequested();
                return Task.FromResult(0);
            });
            Check(identity.Configured && identity.UsesDevice,"client ID enables device login");
            try {
                var user=await identity.SignIn(ct.Token,code=>displayed=code);
                Check(scenario=="ok" && user.Login=="device-user" && user.Id==7654321 &&
                    user.AvatarUrl=="https://avatars.githubusercontent.com/u/7654321?v=4","profile from authenticated endpoint");
                Check(String.Join(",",waits)=="5000,5000,11000" && mock.Polls==3 && mock.Reads==1,"pending and slow_down");
                var saved=File.ReadAllText(Path.Combine(dir,"profile.json"));
                Check(!saved.Contains("transient") && !saved.Contains("ignored") && !saved.Contains("ABCD-EFGH"),"no secrets saved");
                var noApp=new GitHubIdentity(dir,null,null,client,null);
                Check(noApp.Current.Id==user.Id && noApp.AccessToken==null,"preserve profile without app");
                Check(identity.AccessToken==mock.Token,"active device authorization");
                identity.SignOut();
                Check(identity.AccessToken==null && !File.Exists(Path.Combine(dir,"github.dat")),"remove credentials");
            } catch(OperationCanceledException) { Check(scenario=="cancel" || scenario=="denied","cancellation"); }
              catch(TimeoutException) { Check(scenario=="expired" || scenario=="timeout","expiry"); }
              catch(Exception error) {
                  Check((error is IOException || error is InvalidDataException) &&
                      (scenario=="scope" || scenario=="foreign" || scenario=="disabled"),"unexpected failure: "+error);
              }
            Check(mock.Starts==1 && (scenario=="ok" || mock.Reads==0),"never fetch private data");
            Check(opened==(scenario=="foreign" || scenario=="disabled"?null:DevicePage),"only open GitHub");
            if(scenario=="cancel" || scenario=="timeout")Check(mock.Polls==0,"no unwanted polling");
            Check(!File.Exists(Path.Combine(dir,"profile.json")),"no stale profile");
        }
    }
    static async Task Credentials(string dir) {
        var profile=Path.Combine(dir,"profile.json");
        var path=Path.Combine(dir,"github.dat");
        var mock=new DeviceTransport();
        using(var client=new HttpClient(mock)) {
            Func<GitHubIdentity> create=()=>new GitHubIdentity(dir,App,null,client,url=>{},(ms,ct)=>Task.FromResult(0));
            var identity=create();
            await identity.SignIn(CancellationToken.None,_=>{});
            Check(!Encoding.UTF8.GetString(File.ReadAllBytes(path)).Contains(mock.Token),"protected token file");
            var restarted=create();
            Check(restarted.AccessToken==mock.Token,"restore token");
            Check(new GitHubIdentity(dir,"AnotherClientId",null,client,null).AccessToken==null,"different client");
            var original=File.ReadAllText(profile);
            File.WriteAllText(profile,Json.Serialize(new {Id=1234,Login="other"}));
            Check(create().AccessToken==null,"different profile");
            File.WriteAllText(profile,original);
            var old=mock.Token;
            mock.Token="renewed";
            await restarted.SignIn(CancellationToken.None,_=>{});
            restarted.InvalidateToken(old);
            identity.InvalidateToken(old);
            Check(restarted.AccessToken==mock.Token && create().AccessToken==mock.Token,"old 401 cannot remove renewed token");
            restarted.InvalidateToken(mock.Token);
            Check(restarted.AccessToken==null && !File.Exists(path) && restarted.Current!=null,"401 keeps profile only");
            mock.Lifetime=1;
            await restarted.SignIn(CancellationToken.None,_=>{});
            await Task.Delay(1150);
            Check(restarted.AccessToken==null && create().AccessToken==null,"expired grant");
            mock.Lifetime=null;
            await restarted.SignIn(CancellationToken.None,_=>{});
            File.WriteAllText(path,"not a protected credential");
            Check(create().AccessToken==null,"corrupt token file");
            restarted.SignOut();
            try {
                await restarted.SignIn(CancellationToken.None,_=>restarted.SignOut());
                throw new Exception("logout was undone by a late login");
            } catch(OperationCanceledException) {}
            Check(!File.Exists(path) && !File.Exists(profile) && restarted.Current==null,"logout wins");
        }
    }
    static int Main(string[] args) {
        string dir=Path.Combine(Path.GetTempPath(),"PlayDockIdentity-"+Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try {
            if (args.Length==1 && args[0]=="--embedded") {
                var registered=new GitHubIdentity(dir);
                Check(registered.Configured && registered.UsesDevice,"embedded client ID");
            }
            Run(dir).GetAwaiter().GetResult();
            foreach(var test in new[]{"ok","scope","cancel","denied","expired","timeout","foreign","disabled"})
                Device(dir,test).GetAwaiter().GetResult();
            Credentials(dir).GetAwaiter().GetResult();
            Console.WriteLine("IdentityTests passed");
            return 0;
        } catch(Exception ex) {
            Console.Error.WriteLine(ex);
            return 1;
        } finally {
            File.Delete(Path.Combine(dir,"profile.json"));
            File.Delete(Path.Combine(dir,"github.dat"));
            Directory.Delete(dir);
        }
    }
}
}
