using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

namespace PlayDock
{
    internal static class FeaturedTests
    {
        static void Check(bool pass, string label)
        {
            if (!pass) throw new Exception("Failed: " + label);
        }

        static void Prefer(string repo, string decoy, string correct)
        {
            var release = new Release { Repo = repo.ToUpperInvariant() };
            release.Assets.Add(new Asset { Name = decoy, Size = 1 });
            Check(Featured.PreferredAsset(release) == -1, "reject " + decoy);
            release.Assets.Add(new Asset { Name = correct, Size = 1 });
            Check(GameSearch.Compatible(release.Assets[1]), "supported " + correct);
            Check(Featured.PreferredAsset(release) == 1, "prefer " + correct);
            release.Repo = "someone/other";
            Check(Featured.PreferredAsset(release) == -1, "unrelated repo");
        }

        sealed class Feed : HttpMessageHandler
        {
            internal int Requests, Count = 50;
            internal bool Offline, RateLimited, Fixed, Mixed;
            internal readonly HashSet<string> Queries = new HashSet<string>();
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
            {
                Requests++;
                var query = Uri.UnescapeDataString(request.RequestUri.Query);
                Check(request.RequestUri.AbsolutePath == "/search/repositories" && query.Contains("q=topic:"),
                    "discover via GitHub repository search");
                Queries.Add(query);
                if (Offline) throw new HttpRequestException("offline");
                if (RateLimited) return Task.FromResult(new HttpResponseMessage((HttpStatusCode)429));
                if (Mixed)
                {
                    var games = Enumerable.Range(0, 60).Select(i => new {
                        full_name = "dev" + (i % 10) + "/game" + i, description = "browser game", language = "HTML",
                        homepage = "https://dev" + (i % 10) + ".github.io/game" + i + "/"
                    }).ToArray();
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) {
                        Content = new StringContent(new JavaScriptSerializer().Serialize(new { items = games }))
                    });
                }
                var names = new[] { "installed", "current" }.Concat(Enumerable.Range(Fixed ? 0 : Requests * 50, Count)
                    .Select(i => "game" + i)).Concat(new[] { "alias", "ALIAS", "duplicate" });
                var items = names.Select(name => new { full_name = "author/" + name, description = "browser game",
                    language = "HTML", homepage = name == "duplicate" ? "https://js13kgames.com/games/shared/" :
                        name.ToLowerInvariant() == "alias" ? "https://js13kgames.com/games/shared" :
                        "https://author.github.io/" + name + "/" }).ToArray();
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) {
                    Content = new StringContent(new JavaScriptSerializer().Serialize(new { items }))
                });
            }
        }

        static async Task TestFeed()
        {
            var mock = new Feed();
            using (var client = new HttpClient(mock))
            {
                var service = new GameSearch(new GameLibrary(Path.GetTempPath(), client));
                var hits = Featured.Seeds();
                Check(hits.Count >= 20 && hits.Select(h => h.Repo).Distinct(StringComparer.OrdinalIgnoreCase).Count() == hits.Count,
                    "two complete batches without network");
                Check(hits.All(h => Library.ParseRepo(h.Repo) == h.Repo && !String.IsNullOrEmpty(h.Description) &&
                    !String.IsNullOrEmpty(Featured.Title(h.Repo)) && h.Offer == null && h.Tag == ""), "no pinned versions");
                foreach (var web in hits.Where(h => h.WebUrl != ""))
                {
                    var id = web.Repo.Split('/');
                    Check(web.WebUrl == "https://" + id[0].ToLowerInvariant() + ".github.io/" + id[1] + "/",
                        "web launch is hosted by its own project");
                    Check(Featured.PreferredAsset(new Release { Repo = web.Repo }) == -1, "web project has no preferred asset");
                }
                Check(Featured.Title("SUPERTUXKART/STK-CODE") == "SuperTuxKart" && Featured.Title("other/stk-code") == null,
                    "trust the full repo identity");
                hits[0].Tag = "changed";
                Check(Featured.Seeds()[0].Tag == "", "independent launchers");
                var rotation = new Featured.Rotation(null);
                var current = rotation.Initial();
                var local = new[] { new Game { Repo = "AUTHOR/installed" } };
                var ct = CancellationToken.None;
                Check(current.Count == 10 && mock.Requests == 0, "instant first view");
                mock.Offline = true;
                var empty = await rotation.Next(service, local, current, ct);
                Check(empty.Hits.Count == 0 && empty.Warning != "", "offline without surplus retains the existing page");
                mock.Offline = false;
                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "author/installed" };
                var links = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                for (int i = 0; i < 10; ++i)
                {
                    int requests = mock.Requests;
                    var page = await rotation.Next(service, local, current, ct);
                    Check(mock.Requests == requests + 1 && page.Hits.Count == 10 && page.Warning == "", "live full batch");
                    Check(page.Hits.All(h => h.Repo.StartsWith("author/") && seen.Add(h.Repo) &&
                        h.WebUrl != "" && links.Add(h.WebUrl.TrimEnd('/'))), "new games and unique launch URLs");
                    current = page.Hits;
                    rotation.Remember(current);
                }
                Check(mock.Queries.Count == 11, "rotate search topics even after failure");
                try
                {
                    await rotation.Next(service, local, current, new CancellationToken(true));
                    throw new Exception("cancelled discovery succeeded");
                }
                catch (OperationCanceledException) { }
                mock.Mixed = true;
                var varied = await rotation.Next(service, local, current, ct);
                Check(varied.Hits.Select(h => h.Repo.Split('/')[0]).Distinct().Count() == 10, "prefer different authors");
                mock.RateLimited = true;
                var cached = await rotation.Next(service, local, current, ct);
                Check(cached.Hits.Count == 10 && cached.Warning.Contains("上限") &&
                    cached.Hits.All(h => seen.Add(h.Repo) && links.Add(h.WebUrl.TrimEnd('/'))), "unseen surplus on quota error");
            }

            var dir = Path.Combine(Path.GetTempPath(), "PlayDock-feed-" + Guid.NewGuid().ToString("N"));
            mock = new Feed { Fixed = true, Count = 8 };
            try
            {
                using (var client = new HttpClient(mock))
                {
                    var service = new GameSearch(new GameLibrary(dir, client));
                    var rotation = new Featured.Rotation(dir);
                    var current = new[] { new SearchHit { Repo = "author/current" } };
                    var local = new[] { new Game { Repo = "author/installed" } };
                    var ct = CancellationToken.None;
                    var sparse = await rotation.Next(service, local, current, ct);
                    Check(sparse.Hits.Count == 0 && sparse.Warning != "" && mock.Requests == 3,
                        "no short batch, duplicate URL, installed or on-screen game");
                    mock.Count = 9;
                    var full = await rotation.Next(service, local, current, ct);
                    Check(full.Hits.Count == 10, "retry after sparse results");
                    rotation.Remember(full.Hits);
                    var restarted = new Featured.Rotation(dir);
                    var repeated = await restarted.Next(service, local, current, ct);
                    Check(repeated.Hits.Count == 0, "history survives restart");
                    restarted.Remember(Enumerable.Range(0, 510).Select(i => new SearchHit { Repo = "extra/game" + i }));
                    Check(File.ReadAllLines(Path.Combine(dir, "discovery-history.txt")).Length == 500, "bounded history");
                }
            }
            finally
            {
                File.Delete(Path.Combine(dir, "discovery-history.txt"));
                if (Directory.Exists(dir)) Directory.Delete(dir);
            }
        }

        static void Main()
        {
            TestFeed().GetAwaiter().GetResult();
            Prefer("QiYe0426/EmojiRumble", "EmojiRumble.html", "EmojiRumble-Windows.zip");
            Prefer("JGRennison/OpenTTD-patches", "openttd-jgrpp-0.74.0-windows-win32.zip", "openttd-jgrpp-0.74.0-windows-win64.zip");
            Prefer("supertuxkart/stk-code", "SuperTuxKart-1.5-switch.zip", "SuperTuxKart-1.5-win.zip");
            Prefer("flareteam/flare-game", "flare-engine-win-v1.15.zip", "flare-win-v1.15.zip");
            Prefer("endless-sky/endless-sky", "EndlessSky-win32-v0.11.4.zip", "EndlessSky-win64-v0.11.4.zip");
            Prefer("luanti-org/luanti", "luanti-5.18.1-win32.zip", "luanti-5.18.1-win64.zip");
            Prefer("Warzone2100/warzone2100", "warzone2100_win_x86_archive.zip", "warzone2100_win_x64_archive.zip");
            Prefer("yairm210/Unciv", "linuxFilesForJar.zip", "Unciv-Windows64.zip");
            Prefer("redeclipse/base", "redeclipse_2.0.0_win.exe", "redeclipse_2.0.0_win.zip");
            Prefer("crawl/crawl", "dcss-0.35.0-win32-console.zip", "dcss-0.35.0-win32-tiles.zip");
            Console.WriteLine("Featured games tests passed");
        }
    }
}
