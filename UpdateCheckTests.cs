using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

namespace PlayDock {
internal static class UpdateCheckTests {
    static void Expect(bool ok, string test) {
        if (!ok) throw new Exception(test);
    }

    sealed class FakeGitHub : HttpMessageHandler {
        public string Tag="v1.10";
        public string[] Files={"Game-linux.zip","Game-macos.zip","角色数据.html","Game-Windows.zip","Game.html"};
        public int Calls;
        public TaskCompletionSource<bool> Slow;
        public readonly TaskCompletionSource<bool> Started=new TaskCompletionSource<bool>();
        public CancellationToken Token;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken ct) {
            Interlocked.Increment(ref Calls);
            Expect(request.Method==HttpMethod.Get &&
                request.RequestUri.AbsoluteUri=="https://api.github.com/repos/A/Game/releases/latest","metadata only");
            Token=ct;
            if (Slow!=null) {
                Started.TrySetResult(true);
                await Slow.Task; // Simulates a transport that ignores cancellation.
            }
            if (Tag==null) return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
            const string url="https://github.com/A/Game/releases/";
            var data=new {
                tag_name=Tag, html_url=url+"tag/"+Tag,
                assets=Files.Select(name=>new {name,size=250,state="uploaded",
                    browser_download_url=url+"download/"+Tag+"/"+name}).ToArray()
            };
            return new HttpResponseMessage(HttpStatusCode.OK) {
                Content=new StringContent(new JavaScriptSerializer().Serialize(data))
            };
        }
    }
    static async Task Cases() {
        Expect(UpdateCheck.CompareTags("v1.10","1.9")>0,"numeric ordering");
        Expect(UpdateCheck.CompareTags("1.9","V1.10.0")<0,"older");
        Expect(UpdateCheck.CompareTags("v1","1.0.0+build.2")==0,"normalized release");
        Expect(UpdateCheck.CompareTags("alpha","beta")==null,"not lexicographic");
        Expect(UpdateCheck.CompareTags("v2.0-beta","1.0")==null,"do not promote an unknown tag");
        var game=new Game{Repo="A/Game",Tag="v1.9"};
        var github=new FakeGitHub();
        var ct=CancellationToken.None;
        using (var client=new HttpClient(github)) {
            var service=new UpdateCheck(new GameLibrary(Path.GetTempPath(),client));
            var check=await service.Check(game,ct);
            Expect(check.Offer!=null && check.Latest==check.Offer && check.Error==null,"higher version");
            Expect(check.Offer.Assets.Select(a=>a.Name).SequenceEqual(new[]{"Game-Windows.zip","Game.html"}),"compatible assets only");
            github.Tag="v1.9.0";
            check=await service.Check(game,ct);
            Expect(check.Offer==null && check.Latest.Tag=="v1.9.0" && check.Error==null,"same version");
            github.Tag="v1.8";
            check=await service.Check(game,ct);
            Expect(check.Offer==null && check.Latest.Tag=="v1.8" && check.Error==null,"no downgrade");
            github.Tag="release-next";
            check=await service.Check(game,ct);
            Expect(check.Offer==null && check.Latest.Tag=="release-next" && check.Error!=null,"unknown version");
            check=await service.Check(new Game{Repo=game.Repo},ct);
            Expect(check.Offer==null && check.Latest.Tag=="release-next" && check.Error==null,"lookup without installation");
            github.Tag="v2";
            github.Files=new[]{"Game-linux.zip","角色数据.html"};
            check=await service.Check(game,ct);
            Expect(check.Offer==null && check.Latest==null && check.Error!=null,"unavailable on this platform");
            github.Tag=null;
            check=await service.Check(game,ct);
            Expect(check.Offer==null && check.Latest==null && check.Error!=null,"network failure");
            Expect(github.Calls==7 && game.Tag=="v1.9","fresh checks without mutating game");
        }
    }

    static async Task Deadline(bool cancel) {
        var github=new FakeGitHub{Slow=new TaskCompletionSource<bool>()};
        using (var client=new HttpClient(github))
        using (var user=new CancellationTokenSource()) {
            try {
                var service=new UpdateCheck(new GameLibrary(Path.GetTempPath(),client));
                var clock=Stopwatch.StartNew();
                var pending=service.Check(new Game{Repo="A/Game",Tag="v1.9"},user.Token,cancel?12000:300);
                Expect(await Task.WhenAny(github.Started.Task,Task.Delay(2000))==github.Started.Task,"started");
                if (cancel) user.Cancel();
                Expect(await Task.WhenAny(pending,Task.Delay(2000))==pending,"bounded wait");
                try {
                    var result=await pending;
                    Expect(!cancel && result.Offer==null && result.Latest==null && result.Error!=null,"timed out");
                } catch(OperationCanceledException) { Expect(cancel,"user cancellation"); }
                Expect(github.Token.IsCancellationRequested && clock.ElapsedMilliseconds<2300,"cancel request");
            } finally { github.Slow.TrySetResult(true); }
        }
    }

    static void Main() {
        Cases().GetAwaiter().GetResult();
        Deadline(false).GetAwaiter().GetResult();
        Deadline(true).GetAwaiter().GetResult();
        Console.WriteLine("UpdateCheckTests passed");
    }
}
}
