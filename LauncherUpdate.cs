using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

namespace PlayDock {
internal sealed class LauncherOffer {
    internal readonly Version Version;
    internal readonly long Size;
    internal readonly string Sha256, Notes;

    internal LauncherOffer(Version version, long size, string sha256, string notes) {
        Version=version;
        Size=size;
        Sha256=sha256;
        Notes=notes??String.Empty;
    }
}

internal sealed class LauncherUpdate {
    const string Repository="QiYe0426/PlayDock";
    const string Latest="https://api.github.com/repos/"+Repository+"/releases/latest";
    const string Releases="https://github.com/"+Repository+"/releases/";
    const string Package="PlayDock-Windows-x64.zip";
    const int MaxMetadata=512*1024, MaxPackage=256*1024*1024;
    static readonly TimeSpan IdleLimit=TimeSpan.FromMinutes(2);
    // Use per-request headers only. Never forward a GitHub credential to an asset host.
    static readonly HttpClient Client=new HttpClient(new HttpClientHandler {
        AllowAutoRedirect=false, UseCookies=false, UseDefaultCredentials=false, SslProtocols=SslProtocols.Tls12
    }){Timeout=Timeout.InfiniteTimeSpan};
    readonly HttpClient http;

    readonly Func<string> accountToken;
    internal LauncherUpdate():this(Client,null){}
    internal LauncherUpdate(Func<string> getToken):this(Client,getToken){}
    internal LauncherUpdate(HttpClient client, Func<string> getToken=null){
        http=client;
        accountToken=getToken;
    }

    sealed class ReleaseInfo {
        public string tag_name {get;set;}
        public string html_url {get;set;}
        public string body {get;set;}
        public bool? draft {get;set;}
        public bool? prerelease {get;set;}
        public AssetInfo[] assets {get;set;}
    }
    sealed class AssetInfo {
        public string name {get;set;}
        public string state {get;set;}
        public long size {get;set;}
        public string digest {get;set;}
        public string browser_download_url {get;set;}
    }
    sealed class UpdateError:IOException {
        internal UpdateError(string message):base(message){}
    }

    static string PackageUrl(Version version) {
        return Releases+"download/v"+version+"/"+Package;
    }
    static LauncherOffer ReadOffer(string json, Version current) {
        var parser=new JavaScriptSerializer{MaxJsonLength=MaxMetadata,RecursionLimit=20};
        var info=parser.Deserialize<ReleaseInfo>(json);
        if(info==null||!info.draft.HasValue||!info.prerelease.HasValue)
            throw new UpdateError("无法识别 PlayDock 的发行信息。");
        if(info.draft.Value||info.prerelease.Value)return null;
        string tag=info.tag_name??"";
        if(!Regex.IsMatch(tag,@"\Av[0-9]{1,5}\.[0-9]{1,5}\.[0-9]{1,5}\z"))return null;
        var version=Version.Parse(tag.Substring(1));
        if(tag!="v"+version||version.Major>=65535||version.Minor>=65535||version.Build>=65535||
           version.CompareTo(current)<=0)return null;
        if(info.html_url!=Releases+"tag/"+tag||info.assets==null)
            throw new UpdateError("PlayDock 发行地址与官方仓库不匹配。");
        var assets=info.assets.Where(a=>a!=null&&a.name==Package).ToArray();
        if(assets.Length!=1||assets[0].state!="uploaded"||assets[0].browser_download_url!=PackageUrl(version))
            throw new UpdateError("未找到匹配的 PlayDock Windows 64 位发行包。");
        var asset=assets[0];
        if(asset.size<=0||asset.size>MaxPackage||!Regex.IsMatch(asset.digest??"",@"\Asha256:[a-fA-F0-9]{64}\z"))
            throw new UpdateError("PlayDock 发行包的大小或 SHA-256 校验值无效。");
        return new LauncherOffer(version,asset.size,asset.digest.Substring(7).ToLowerInvariant(),info.body);
    }

    static bool TrustedAsset(Uri url, string original) {
        if(url.Scheme!=Uri.UriSchemeHttps||!url.IsDefaultPort||url.UserInfo!=""||url.Fragment!=""||
           url.OriginalString.Contains("\\")||!url.IsWellFormedOriginalString())return false;
        return url.AbsoluteUri==original||url.Host=="release-assets.githubusercontent.com"||
               url.Host=="objects.githubusercontent.com"||url.Host=="github-releases.githubusercontent.com";
    }

    async Task<HttpResponseMessage> Get(string original, CancellationToken token) {
        var url=new Uri(original);
        bool metadata=original==Latest;
        for(int attempt=0;attempt<=(metadata?1:4);attempt++){
            token.ThrowIfCancellationRequested();
            using(var request=new HttpRequestMessage(HttpMethod.Get,url)){
                request.Headers.UserAgent.ParseAdd("PlayDock/"+typeof(LauncherUpdate).Assembly.GetName().Version);
                if(metadata){
                    request.Headers.Accept.ParseAdd("application/vnd.github+json");
                    // Only the fixed API endpoint can retry, and it never follows redirects.
                    // Read the live session at retry time so sign-out takes effect immediately.
                    if(attempt==1){
                        string access=accountToken();
                        token.ThrowIfCancellationRequested();
                        if(String.IsNullOrWhiteSpace(access))throw new UpdateError("GitHub 暂时限制了请求，请稍后重试。");
                        request.Headers.Authorization=new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer",access);
                    }
                }
                var reply=await http.SendAsync(request,HttpCompletionOption.ResponseHeadersRead,token).ConfigureAwait(false);
                if(reply.StatusCode==HttpStatusCode.OK&&reply.Content!=null)return reply;
                using(reply){
                    int code=(int)reply.StatusCode;
                    if(code==403||code==429){
                        IEnumerable<string> remaining;
                        if(metadata&&attempt==0&&accountToken!=null&&
                           reply.Headers.TryGetValues("X-RateLimit-Remaining",out remaining)&&remaining.Contains("0"))continue;
                        throw new UpdateError("GitHub 暂时限制了请求，请稍后重试。");
                    }
                    if(metadata||!(code==301||code==302||code==303||code==307||code==308))
                        throw new UpdateError("GitHub 暂时无法提供 PlayDock 更新，请稍后重试。");
                    var location=reply.Headers.Location;
                    if(location==null||!Uri.TryCreate(url,location,out url)||!TrustedAsset(url,original))
                        throw new UpdateError("已拒绝不受信任的更新地址。");
                }
            }
        }
        throw new UpdateError("PlayDock 下载地址重定向次数过多。");
    }

    internal async Task<LauncherOffer> Check(Version current, CancellationToken ct) {
        if(current==null)throw new ArgumentNullException("current");
        using(var budget=CancellationTokenSource.CreateLinkedTokenSource(ct)){
            budget.CancelAfter(15000);
            var token=budget.Token;
            try{
                using(var response=await Get(Latest,token).ConfigureAwait(false))
                using(token.Register(response.Dispose))
                using(var input=await response.Content.ReadAsStreamAsync().ConfigureAwait(false))
                using(var data=new MemoryStream()){
                    if(response.Content.Headers.ContentLength>MaxMetadata)
                        throw new UpdateError("PlayDock 发行信息过大。");
                    var buffer=new byte[16384];
                    int count;
                    while((count=await input.ReadAsync(buffer,0,buffer.Length,token).ConfigureAwait(false))>0){
                        if(data.Length+count>MaxMetadata)throw new UpdateError("PlayDock 发行信息过大。");
                        data.Write(buffer,0,count);
                    }
                    token.ThrowIfCancellationRequested();
                    return ReadOffer(Encoding.UTF8.GetString(data.ToArray()),current);
                }
            }catch(Exception e){
                ct.ThrowIfCancellationRequested();
                if(token.IsCancellationRequested)throw new UpdateError("检查 PlayDock 更新超时。");
                if(e is UpdateError)throw;
                throw new UpdateError("无法检查 PlayDock 更新，请检查网络后重试。");
            }
        }
    }

    static void Report(IProgress<int> progress, int percent){
        if(progress!=null)progress.Report(percent);
    }
    internal async Task<string> Download(LauncherOffer offer, IProgress<int> progress, CancellationToken ct) {
        if(offer==null)throw new ArgumentNullException("offer");
        ct.ThrowIfCancellationRequested();
        string path=null;
        bool verified=false;
        using(var budget=CancellationTokenSource.CreateLinkedTokenSource(ct)){
            budget.CancelAfter(IdleLimit);
            var token=budget.Token;
            try{
                if(offer.Size<=0||offer.Size>MaxPackage)throw new UpdateError("PlayDock 发行包大小无效。");
                using(var response=await Get(PackageUrl(offer.Version),token).ConfigureAwait(false))
                using(token.Register(response.Dispose))
                using(var hash=SHA256.Create()){
                    var length=response.Content.Headers.ContentLength;
                    if(length.HasValue&&length.Value!=offer.Size)
                        throw new UpdateError("下载文件与发行包大小不符，已停止更新。");
                    var folder=Directory.CreateDirectory(Path.Combine(Path.GetTempPath(),"PlayDock-update-"+Guid.NewGuid().ToString("N")));
                    if((folder.Attributes&FileAttributes.ReparsePoint)!=0)
                        throw new UpdateError("无法创建安全的更新目录。");
                    path=Path.Combine(folder.FullName,Package);
                    using(var input=await response.Content.ReadAsStreamAsync().ConfigureAwait(false))
                    using(var output=new FileStream(path,FileMode.CreateNew,FileAccess.Write,FileShare.None,65536,true)){
                        var buffer=new byte[65536];
                        long total=0;
                        int count,percent=0;
                        Report(progress,0);
                        while((count=await input.ReadAsync(buffer,0,buffer.Length,token).ConfigureAwait(false))>0){
                            // Only stalled downloads time out. Slow but active transfers can finish.
                            budget.CancelAfter(IdleLimit);
                            total+=count;
                            if(total>offer.Size)throw new UpdateError("下载内容超出预期大小，已停止更新。");
                            hash.TransformBlock(buffer,0,count,null,0);
                            await output.WriteAsync(buffer,0,count,token).ConfigureAwait(false);
                            int next=Math.Min(99,(int)(total*100/offer.Size));
                            if(next!=percent)Report(progress,percent=next);
                        }
                        if(total!=offer.Size)throw new UpdateError("更新包下载不完整，请重试。");
                    }
                    hash.TransformFinalBlock(new byte[0],0,0);
                    string actual=BitConverter.ToString(hash.Hash).Replace("-","");
                    if(!String.Equals(actual,offer.Sha256,StringComparison.OrdinalIgnoreCase))
                        throw new UpdateError("更新包 SHA-256 校验失败，已停止更新。");
                }
                token.ThrowIfCancellationRequested();
                Report(progress,100);
                verified=true;
                return path;
            }catch(Exception e){
                ct.ThrowIfCancellationRequested();
                if(token.IsCancellationRequested)throw new UpdateError("下载 PlayDock 更新超时，请重试。");
                if(e is UpdateError)throw;
                throw new UpdateError("无法下载 PlayDock 更新，请检查网络和磁盘空间。");
            }finally{
                if(!verified)Cleanup(path);
            }
        }
    }

    internal static void Cleanup(string archive){
        if(String.IsNullOrEmpty(archive))return;
        try{
            var file=new FileInfo(archive);
            var dir=file.Directory;
            if(dir==null||dir.Parent==null||file.Name!=Package||
               !Regex.IsMatch(dir.Name,@"\APlayDock-update-[a-f0-9]{32}\z")||
               !String.Equals(dir.Parent.FullName.TrimEnd('\\'),Path.GetFullPath(Path.GetTempPath()).TrimEnd('\\'),StringComparison.OrdinalIgnoreCase)||
               !dir.Exists||(dir.Attributes&FileAttributes.ReparsePoint)!=0)return;
            if(file.Exists&&(file.Attributes&FileAttributes.ReparsePoint)==0)file.Delete();
            dir.Delete(false);
        }catch(IOException){}catch(UnauthorizedAccessException){}catch(ArgumentException){}catch(NotSupportedException){}
    }
}
}
