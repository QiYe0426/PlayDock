using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace PlayDock {
internal sealed class UpdateResult {
    internal Release Latest, Offer;
    internal string Error;
}

internal sealed class UpdateCheck {
    readonly GameLibrary library;
    internal UpdateCheck(GameLibrary library) { this.library=library; }

    static Version VersionNumber(string tag) {
        string text=(tag??"").Trim().Split('+')[0];
        if (text.StartsWith("v",StringComparison.OrdinalIgnoreCase)) text=text.Substring(1);
        Version v;
        if (!Version.TryParse(text.Contains(".")?text:text+".0",out v)) return null;
        return new Version(v.Major,v.Minor,Math.Max(0,v.Build),Math.Max(0,v.Revision));
    }

    internal static int? CompareTags(string candidate,string current) {
        if (String.Equals(candidate,current,StringComparison.OrdinalIgnoreCase)) return 0;
        var a=VersionNumber(candidate);
        var b=VersionNumber(current);
        if (a==null || b==null) return null;
        return a.CompareTo(b);
    }

    internal async Task<UpdateResult> Check(Game game,CancellationToken ct,int timeoutMs=12000) {
        ct.ThrowIfCancellationRequested();
        if (timeoutMs<=0) throw new ArgumentOutOfRangeException("timeoutMs");
        string repo=game.Repo, installed=game.Tag;
        using (var stop=CancellationTokenSource.CreateLinkedTokenSource(ct)) {
            var token=stop.Token;
            // Keep a hard deadline even if a transport fails to honor cancellation.
            // The losing request cannot write to the game or publish a late offer.
            var deadline=Task.Delay(timeoutMs,token);
            var request=Task.Run(()=>Fetch(repo,installed,token),token);
            var finished=await Task.WhenAny(request,deadline).ConfigureAwait(false);
            stop.Cancel();
            ct.ThrowIfCancellationRequested();
            if (finished==deadline) return new UpdateResult {Error="检查版本超时，请稍后重试。"};
            return await request.ConfigureAwait(false);
        }
    }

    async Task<UpdateResult> Fetch(string repo,string installed,CancellationToken ct) {
        try {
            // Never use the discovery cache for an explicit version check.
            var release=await library.Latest(repo,ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            GameSearch.FilterAssets(release);
            if (release.Assets.Count==0)
                return new UpdateResult {Error="最新发行版没有可用的 Windows 程序或单文件网页。"};
            var result=new UpdateResult {Latest=release};
            if (String.IsNullOrWhiteSpace(installed)) return result;
            var order=CompareTags(release.Tag,installed);
            if (order>0) result.Offer=release;
            if (order==null) result.Error="无法比较这两个版本，请手动检查。";
            return result;
        } catch (GameLibrary.NoReleaseException) {
            return new UpdateResult {Error="未找到正式发行版。"};
        } catch (OperationCanceledException) {
            ct.ThrowIfCancellationRequested();
            return new UpdateResult {Error="检查版本超时，请稍后重试。"};
        } catch (Exception e) {
            return new UpdateResult {Error=e is IOException ? e.Message : "无法检查 GitHub 版本，请稍后重试。"};
        }
    }
}
}
