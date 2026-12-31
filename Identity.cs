using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

namespace PlayDock {
internal sealed class IdentityProfile {
    public long Id { get; set; }
    public string Login { get; set; }
    public string AvatarUrl { get; set; }
}

// The public profile is for display only. Device credentials are protected
// separately with DPAPI and bound to the OAuth client and verified GitHub user.
internal sealed class GitHubIdentity {
    sealed class Settings {
        public string ClientId { get; set; }
        public string ServiceUrl { get; set; }
    }
    sealed class Reply {
        public string State { get; set; }
        public long Id { get; set; }
        public string Login { get; set; }
        public string AvatarUrl { get; set; }
    }

    static readonly HttpClient Client = new HttpClient(new HttpClientHandler {
        AllowAutoRedirect=false, UseCookies=false, SslProtocols=SslProtocols.Tls12
    }) { Timeout=TimeSpan.FromSeconds(20), MaxResponseContentBufferSize=512*1024 };
    readonly HttpClient http;
    readonly Action<string> browse;
    readonly string clientId, service, profilePath;
    internal bool Configured { get; private set; }
    internal bool UsesDevice { get; private set; }
    readonly Func<int,CancellationToken,Task> wait;
    static readonly object SessionLock=new object();
    readonly string tokenPath;
    IdentityProfile current;
    int generation;
    sealed class Credential {
        public string Token { get; set; }
        public long Expires { get; set; }
    }
    Credential credential;
    byte[] sealedCredential;
    internal IdentityProfile Current { get { lock(SessionLock) return current; } }

    byte[] Binding(IdentityProfile user) {
        return Encoding.UTF8.GetBytes("PlayDock/GitHub/1/"+clientId+"/"+user.Id+"/"+user.Login.ToLowerInvariant());
    }
    static bool ValidToken(string value) {
        return Regex.IsMatch(value??"", @"\A[A-Za-z0-9._~-]{1,2048}\z");
    }
    void RestoreCredential() {
        if (!UsesDevice || current==null) return;
        try {
            var f=new FileInfo(tokenPath);
            if (!f.Exists || f.Length>8192) return;
            var bytes=File.ReadAllBytes(tokenPath);
            var plain=ProtectedData.Unprotect(bytes,Binding(current),DataProtectionScope.CurrentUser);
            try {
                var saved=new JavaScriptSerializer().Deserialize<Credential>(Encoding.UTF8.GetString(plain));
                if (saved==null || !ValidToken(saved.Token)) return;
                sealedCredential=bytes;
                credential=saved;
            } finally { Array.Clear(plain,0,plain.Length); }
        } catch (CryptographicException) {} catch (IOException) {} catch (UnauthorizedAccessException) {}
          catch (ArgumentException) {} catch (InvalidOperationException) {} catch (FormatException) {}
    }
    bool StillSaved() {
        var file=new FileInfo(tokenPath);
        return sealedCredential!=null && file.Exists && file.Length==sealedCredential.Length &&
            sealedCredential.SequenceEqual(File.ReadAllBytes(tokenPath));
    }
    internal string AccessToken {
        get {
            lock(SessionLock) {
                if (credential==null) return null;
                if (credential.Expires!=0 && credential.Expires<=DateTime.UtcNow.Ticks) {
                    InvalidateToken(credential.Token);
                    return null;
                }
                // Another running copy may have signed out or changed accounts.
                try { return StillSaved()?credential.Token:null; }
                catch(IOException) {return null;} catch(UnauthorizedAccessException) {return null;}
            }
        }
    }
    internal void InvalidateToken(string rejected) {
        lock(SessionLock) {
            if (credential==null || credential.Token!=rejected) return;
            credential=null;
            try { if (StillSaved()) File.Delete(tokenPath); }
            catch(IOException) {} catch(UnauthorizedAccessException) {}
            sealedCredential=null;
        }
    }

    static T Read<T>(string path) where T : class {
        try {
            if (File.Exists(path) && new FileInfo(path).Length<8192)
                return new JavaScriptSerializer().Deserialize<T>(File.ReadAllText(path));
        } catch(IOException) {} catch(UnauthorizedAccessException) {}
          catch(ArgumentException) {} catch(InvalidOperationException) {} catch(FormatException) {}
        return null;
    }
    static string EmbeddedClientId() {
        using (var stream=typeof(GitHubIdentity).Assembly.GetManifestResourceStream("PlayDock.ClientId")) {
            if (stream==null || stream.Length>256) return null;
            using (var reader=new StreamReader(stream,Encoding.UTF8)) return reader.ReadToEnd().Trim();
        }
    }
    static Settings LoadSettings() {
        var settings=Read<Settings>(Path.Combine(AppDomain.CurrentDomain.BaseDirectory,"identity.json")) ?? new Settings();
        settings.ClientId=Environment.GetEnvironmentVariable("PLAYDOCK_GITHUB_CLIENT_ID") ?? settings.ClientId ?? EmbeddedClientId();
        settings.ServiceUrl=Environment.GetEnvironmentVariable("PLAYDOCK_IDENTITY_URL") ?? settings.ServiceUrl;
        return settings;
    }
    internal GitHubIdentity(string dataDir) : this(dataDir,LoadSettings()) {}
    GitHubIdentity(string dir,Settings s) : this(dir,s.ClientId,s.ServiceUrl,Client,
        url=>Process.Start(new ProcessStartInfo(url){UseShellExecute=true})) {}
    internal GitHubIdentity(string dir,string id,string baseUrl,HttpClient client,Action<string> openBrowser,
        Func<int,CancellationToken,Task> delay=null) {
        http=client;
        browse=openBrowser;
        wait=delay??Task.Delay;
        clientId=(id??"").Trim();
        service=(baseUrl??"").Trim().TrimEnd('/');
        Uri uri;
        bool registered=Regex.IsMatch(clientId, @"\A[A-Za-z0-9_-]{8,64}\z");
        UsesDevice=registered && String.IsNullOrWhiteSpace(baseUrl);
        Configured=UsesDevice || (registered && Uri.TryCreate(service,UriKind.Absolute,out uri) && uri.Scheme=="https" &&
            uri.UserInfo=="" && uri.Fragment=="" && uri.Query=="" && !service.Contains("\\"));
        profilePath=Path.Combine(dir,"profile.json");
        tokenPath=Path.Combine(dir,"github.dat");
        lock(SessionLock) {
            var profile=Read<IdentityProfile>(profilePath);
            if (Valid(profile)) current=profile;
            RestoreCredential();
        }
    }
    static bool Valid(IdentityProfile profile) {
        return profile!=null && profile.Id>0 && Regex.IsMatch(profile.Login??"", @"\A[a-zA-Z0-9-]{1,39}\z");
    }
    internal void SignOut() {
        lock(SessionLock) {
            ++generation;
            current=null; credential=null; sealedCredential=null;
            try { File.Delete(tokenPath); }
            finally { File.Delete(profilePath); }
        }
    }
    internal async Task<byte[]> Avatar(CancellationToken ct) {
        Uri uri;
        var profile=Current;
        if (profile==null || !Uri.TryCreate(profile.AvatarUrl,UriKind.Absolute,out uri) ||
            uri.Scheme!="https" || uri.Host!="avatars.githubusercontent.com" || !uri.IsDefaultPort ||
            uri.UserInfo!="" || uri.Fragment!="" || uri.AbsolutePath!="/u/"+profile.Id) return null;
        try {
            using (var response=await http.GetAsync(uri.GetLeftPart(UriPartial.Path)+"?s=64",ct).ConfigureAwait(false)) {
                if (response.StatusCode!=HttpStatusCode.OK || response.Content==null) return null;
                var type=response.Content.Headers.ContentType;
                if (type==null || (type.MediaType!="image/png" && type.MediaType!="image/jpeg")) return null;
                return await response.Content.ReadAsByteArrayAsync().ConfigureAwait(false);
            }
        } catch(HttpRequestException) { return null; }
          catch(OperationCanceledException) { return null; }
    }

    static string Encode(byte[] bytes) {
        return Convert.ToBase64String(bytes).TrimEnd('=').Replace('+','-').Replace('/','_');
    }
    internal static string Challenge(string verifier) {
        using (var sha=SHA256.Create()) return Encode(sha.ComputeHash(Encoding.ASCII.GetBytes(verifier)));
    }
    async Task<Reply> Post(string path,object payload,CancellationToken ct) {
        var json=new JavaScriptSerializer { MaxJsonLength=8192, RecursionLimit=6 };
        using (var body=new StringContent(json.Serialize(payload),Encoding.UTF8,"application/json"))
        using (var response=await http.PostAsync(service+path,body,ct).ConfigureAwait(false)) {
            if (response.StatusCode!=HttpStatusCode.OK)
                throw new IOException("GitHub 身份验证未完成，请重试或继续使用游客模式。");
            var answer=json.Deserialize<Reply>(await response.Content.ReadAsStringAsync().ConfigureAwait(false));
            if (answer==null || !Regex.IsMatch(answer.State??"", @"\A[A-Za-z0-9_-]{43}\z"))
                throw new InvalidDataException("身份验证服务返回了无效的请求标识。");
            return answer;
        }
    }
    const string DevicePage="https://github.com/login/device";
    sealed class DeviceReply {
        public string error {get;set;}
        public string verification_uri {get;set;}
        public string user_code {get;set;}
        public string device_code {get;set;}
        public int? expires_in {get;set;}
        public int interval {get;set;}
        public string token_type {get;set;}
        public string access_token {get;set;}
        public string scope {get;set;}
    }
    sealed class PublicUser {
        public long id {get;set;}
        public string login {get;set;}
        public string avatar_url {get;set;}
    }
    async Task<T> GitHub<T>(HttpRequestMessage request,CancellationToken ct) where T:class {
        using (request) {
            request.Headers.UserAgent.ParseAdd("PlayDock/1.0");
            request.Headers.Accept.ParseAdd("application/json");
            using (var response=await http.SendAsync(request,ct).ConfigureAwait(false)) {
                if (response.StatusCode!=HttpStatusCode.OK &&
                    !(request.Method==HttpMethod.Post && response.StatusCode==HttpStatusCode.BadRequest))
                    throw new IOException("GitHub 登录请求失败，HTTP "+(int)response.StatusCode+"。");
                var content=await response.Content.ReadAsStringAsync().ConfigureAwait(false);
                try {
                    var value=new JavaScriptSerializer{MaxJsonLength=65536,RecursionLimit=12}.Deserialize<T>(content);
                    if(value!=null)return value;
                } catch(Exception) { /* Never include a response body or token in a UI error. */ }
                throw new InvalidDataException("GitHub 登录响应无效。");
            }
        }
    }
    Task<DeviceReply> DevicePost(string device,CancellationToken ct) {
        var form=new Dictionary<string,string>{{"client_id",clientId}};
        string address=DevicePage+"/code";
        if (device!=null) {
            address="https://github.com/login/oauth/access_token";
            form["device_code"]=device;
            form["grant_type"]="urn:ietf:params:oauth:grant-type:device_code";
        }
        return GitHub<DeviceReply>(new HttpRequestMessage(HttpMethod.Post,address){
            Content=new FormUrlEncodedContent(form)
        },ct);
    }
    async Task<IdentityProfile> DeviceSignIn(CancellationToken ct,Action<string> showCode,int attempt) {
        if (showCode==null) throw new InvalidOperationException("请在登录窗口中查看 GitHub 验证码。");
        // Resume on the WPF dispatcher to display the code before opening the browser.
        var challenge=await DevicePost(null,ct);
        ct.ThrowIfCancellationRequested();
        if (challenge.error=="device_flow_disabled") throw new IOException("请在 GitHub OAuth 应用中启用设备登录。");
        if (challenge.error!=null || challenge.verification_uri!=DevicePage ||
            !Regex.IsMatch(challenge.user_code??"", @"\A[A-Z0-9]{4}-[A-Z0-9]{4}\z") ||
            !Regex.IsMatch(challenge.device_code??"", @"\A[A-Za-z0-9_-]{20,256}\z") ||
            challenge.expires_in.GetValueOrDefault()<1 || challenge.expires_in>3600 || challenge.interval<0 || challenge.interval>3600)
            throw new InvalidDataException("无法获取 GitHub 验证码，请检查登录配置。");
        using (var expiry=CancellationTokenSource.CreateLinkedTokenSource(ct)) {
            expiry.CancelAfter(TimeSpan.FromSeconds(challenge.expires_in.Value));
            var token=expiry.Token;
            try {
                showCode(challenge.user_code);
                token.ThrowIfCancellationRequested();
                lock(SessionLock) if(attempt!=generation) throw new OperationCanceledException();
                browse(DevicePage);
                int seconds=challenge.interval==0?5:challenge.interval;
                while (true) {
                    await wait(seconds*1000,token).ConfigureAwait(false);
                    token.ThrowIfCancellationRequested();
                    var answer=await DevicePost(challenge.device_code,token).ConfigureAwait(false);
                    if (answer.error=="authorization_pending") continue;
                    if (answer.error=="slow_down") {
                        if (answer.interval>3600) throw new TimeoutException("请稍后重新登录。");
                        seconds=Math.Max(seconds+5,answer.interval);
                        continue;
                    }
                    if (answer.error=="expired_token") throw new TimeoutException("GitHub 验证码已过期，请重新登录。");
                    if (answer.error=="access_denied") throw new OperationCanceledException("已取消 GitHub 授权。");
                    if (answer.error!=null || !String.Equals(answer.token_type,"bearer",StringComparison.OrdinalIgnoreCase) ||
                        !ValidToken(answer.access_token))
                        throw new IOException("GitHub 未完成授权，请重新登录。");
                    if (answer.scope!="") throw new InvalidDataException("授权包含额外权限，已停止登录。请先在 GitHub 中撤销旧授权。");
                    if (answer.expires_in<=0) throw new TimeoutException("授权已过期，请重新登录。");
                    var grant=new Credential{Token=answer.access_token,
                        Expires=answer.expires_in.HasValue?DateTime.UtcNow.AddSeconds(answer.expires_in.Value).Ticks:0};
                    var userRequest=new HttpRequestMessage(HttpMethod.Get,"https://api.github.com/user");
                    userRequest.Headers.Authorization=new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer",answer.access_token);
                    var user=await GitHub<PublicUser>(userRequest,token).ConfigureAwait(false);
                    return Save(new IdentityProfile{Id=user.id,Login=user.login,AvatarUrl=user.avatar_url},token,attempt,grant);
                }
            } catch(OperationCanceledException) {
                ct.ThrowIfCancellationRequested();
                if (expiry.IsCancellationRequested) throw new TimeoutException("GitHub 验证码已过期，请重新登录。");
                throw;
            }
        }
    }
    static void WriteAtomic(string path,byte[] data) {
        string temp=path+"."+Guid.NewGuid().ToString("N")+".tmp";
        try {
            File.WriteAllBytes(temp,data);
            if (File.Exists(path)) File.Replace(temp,path,null); else File.Move(temp,path);
        } finally { if (File.Exists(temp)) File.Delete(temp); }
    }
    IdentityProfile Save(IdentityProfile profile,CancellationToken ct,int attempt,Credential grant=null) {
        ct.ThrowIfCancellationRequested();
        if (!Valid(profile)) throw new InvalidDataException("无法确认 GitHub 账号。");
        var json=new JavaScriptSerializer();
        byte[] encrypted=null;
        if (grant!=null) {
            byte[] plain=Encoding.UTF8.GetBytes(json.Serialize(grant));
            try { encrypted=ProtectedData.Protect(plain,Binding(profile),DataProtectionScope.CurrentUser); }
            finally { Array.Clear(plain,0,plain.Length); }
        }
        lock(SessionLock) {
            ct.ThrowIfCancellationRequested();
            if (attempt!=generation) throw new OperationCanceledException();
            Directory.CreateDirectory(Path.GetDirectoryName(profilePath));
            WriteAtomic(profilePath,Encoding.UTF8.GetBytes(json.Serialize(profile)));
            current=profile;
            credential=null; sealedCredential=null;
            if (encrypted==null) File.Delete(tokenPath);
            else WriteAtomic(tokenPath,encrypted);
            credential=grant;
            sealedCredential=encrypted;
            return profile;
        }
    }
    internal Task<IdentityProfile> SignIn(CancellationToken ct) { return SignIn(ct,null); }
    internal async Task<IdentityProfile> SignIn(CancellationToken ct,Action<string> showCode) {
        ct.ThrowIfCancellationRequested();
        if (!Configured) throw new InvalidOperationException("尚未配置 GitHub 登录。");
        int attempt;
        lock(SessionLock) attempt=++generation;
        if (UsesDevice) return await DeviceSignIn(ct,showCode,attempt).ConfigureAwait(false);
        using (var timeout=CancellationTokenSource.CreateLinkedTokenSource(ct)) {
            timeout.CancelAfter(TimeSpan.FromMinutes(5));
            var token=timeout.Token;
            var listener=new TcpListener(IPAddress.Loopback,0) { ExclusiveAddressUse=true };
            try {
                listener.Start();
                int port=((IPEndPoint)listener.LocalEndpoint).Port;
                var random=new byte[32];
                using (var rng=RandomNumberGenerator.Create()) rng.GetBytes(random);
                string verifier=Encode(random), challenge=Challenge(verifier);
                var start=await Post("/start",new {clientId,port,challenge},token).ConfigureAwait(false);
                string state=start.State;
                string redirect="http://127.0.0.1:"+port+"/callback";
                token.ThrowIfCancellationRequested();
                browse("https://github.com/login/oauth/authorize?client_id="+clientId+
                    "&redirect_uri="+Uri.EscapeDataString(redirect)+"&scope=&state="+state+
                    "&code_challenge="+challenge+"&code_challenge_method=S256&prompt=select_account");
                string code;
                using (token.Register(listener.Stop))
                    code=await WaitForCode(listener,port,state,token).ConfigureAwait(false);
                listener.Stop();
                var reply=await Post("/complete",new {state,verifier,code},token).ConfigureAwait(false);
                var profile=new IdentityProfile { Id=reply.Id, Login=reply.Login, AvatarUrl=reply.AvatarUrl };
                if (reply.State!=state) throw new InvalidDataException("无法确认 GitHub 账号。");
                return Save(profile,token,attempt);
            } catch {
                ct.ThrowIfCancellationRequested();
                if (timeout.IsCancellationRequested) throw new TimeoutException("登录超时，请重新授权。");
                throw;
            } finally { listener.Stop(); }
        }
    }

    // Accept only the temporary loopback callback for this request. Browsers
    // may open a speculative connection or request a favicon before redirecting.
    static async Task<string> WaitForCode(TcpListener listener,int port,string state,CancellationToken ct) {
        while (true) {
            ct.ThrowIfCancellationRequested();
            using (var peer=await listener.AcceptTcpClientAsync().ConfigureAwait(false))
            using (var deadline=CancellationTokenSource.CreateLinkedTokenSource(ct))
            using (deadline.Token.Register(peer.Close)) {
                deadline.CancelAfter(3000);
                try {
                    var stream=peer.GetStream();
                    var bytes=new byte[8192];
                    string headers="";
                    int used=0;
                    while (used<bytes.Length && !headers.Contains("\r\n\r\n")) {
                        int n=await stream.ReadAsync(bytes,used,bytes.Length-used,deadline.Token).ConfigureAwait(false);
                        if (n==0) break;
                        used+=n;
                        headers=Encoding.ASCII.GetString(bytes,0,used);
                    }
                    int end=headers.IndexOf("\r\n\r\n",StringComparison.Ordinal);
                    if (end<0) continue;
                    string code=ParseCallback(headers.Substring(0,end),port,state);
                    bool valid=code!=null;
                    var answer=Encoding.UTF8.GetBytes("HTTP/1.1 "+(valid?"200 OK":"400 Bad Request")+
                        "\r\nConnection: close\r\nContent-Type: text/plain; charset=utf-8\r\nCache-Control: no-store\r\nReferrer-Policy: no-referrer\r\n\r\n"+
                        (valid?"请返回 PlayDock 查看登录结果，可以关闭此页面。":"无效的登录请求。"));
                    await stream.WriteAsync(answer,0,answer.Length,deadline.Token).ConfigureAwait(false);
                    if (valid) {
                        if (code=="") throw new OperationCanceledException("GitHub 授权已取消。");
                        return code;
                    }
                } catch(IOException) {} catch(ObjectDisposedException) {}
                  catch(OperationCanceledException) { if(!deadline.IsCancellationRequested)throw; ct.ThrowIfCancellationRequested(); }
            }
        }
    }
    static string ParseCallback(string headers,int port,string expectedState) {
        string[] lines=headers.Split(new[]{"\r\n"},StringSplitOptions.None);
        var request=Regex.Match(lines[0],@"\AGET /callback\?([^ ]+) HTTP/1\.[01]\z");
        if (!request.Success) return null;
        bool host=false;
        for(int i=1;i<lines.Length;i++) {
            if (!lines[i].StartsWith("Host:",StringComparison.OrdinalIgnoreCase)) continue;
            if (host || lines[i].Substring(5).Trim()!="127.0.0.1:"+port) return null;
            host=true;
        }
        string state=null, code=null;
        bool error=false;
        foreach(string pair in request.Groups[1].Value.Split('&')) {
            var p=pair.Split(new[]{'='},2);
            if (p.Length!=2) return null;
            if (p[0]=="state") { if(state!=null)return null; state=p[1]; }
            if (p[0]=="code") { if(code!=null)return null; code=p[1]; }
            if (p[0]=="error") error=true;
        }
        if (!host || state!=expectedState) return null;
        if (error) return "";
        return Regex.IsMatch(code??"", @"\A[A-Za-z0-9_-]{1,512}\z")?code:null;
    }
}
}
