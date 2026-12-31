// The default test run is entirely offline. --live only reads public metadata.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

namespace PlayDock
{
    internal static class SearchTests
    {
        static int checks;
        static readonly CancellationToken None = CancellationToken.None;
        static void Check(bool pass, string label)
        {
            if (!pass) throw new Exception("FAIL " + label);
            checks++;
        }
        static async Task Throws<T>(Task operation, string label) where T : Exception
        {
            try { await operation; }
            catch (T) { checks++; return; }
            throw new Exception("Expected " + typeof(T).Name + " " + label);
        }
        sealed class Mock : HttpMessageHandler
        {
            public readonly Queue<HttpResponseMessage> Responses = new Queue<HttpResponseMessage>();
            public readonly List<Uri> Requests = new List<Uri>();
            public void Json(object value)
            {
                Responses.Enqueue(new HttpResponseMessage(HttpStatusCode.OK)
                    { Content = new StringContent(new JavaScriptSerializer().Serialize(value)) });
            }
            public void Status(int status, string location = null)
            {
                var response = new HttpResponseMessage((HttpStatusCode)status);
                if (location != null) response.Headers.Location = new Uri(location);
                Responses.Enqueue(response);
            }
            public void Build(string repo)
            {
                string prefix = "https://github.com/" + repo + "/releases/";
                Json(new { tag_name = "v2", html_url = prefix + "tag/v2", assets = new [] {
                    new { name = "game-win64.zip", size = 100, state = "uploaded", browser_download_url = prefix + "download/v2/game-win64.zip" }
                } });
            }
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
            {
                Check(request.Method == HttpMethod.Get && request.Headers.Authorization == null &&
                    (request.RequestUri.Host == "api.github.com" || request.RequestUri.Host == "github.com"),
                    "public GitHub requests only");
                Requests.Add(request.RequestUri);
                return Task.FromResult(Responses.Dequeue());
            }
        }
        static async Task Offline()
        {
            var mock = new Mock();
            using (var client = new HttpClient(mock))
            {
                var service = new GameSearch(new GameLibrary(Path.GetTempPath(), client));
                var game = new { full_name = "A/Go", homepage = "https://a.github.io/Go/", description = "跑酷  游戏" };
                mock.Json(new { items = new object[] {
                    new { full_name = "A/Tutorial", description = "game tutorial" },
                    new { full_name = "A/Local", description = "game", homepage = "http://127.0.0.1/" },
                    game, game,
                    new { full_name = "A/Old", description = "game", archived = true },
                    new { full_name = "A/Trick", description = "game", homepage = "https://a.github.io.evil.org/Trick/" },
                    new { full_name = "A/Other", description = "game", homepage = "https://b.github.io/Other/" },
                    new { full_name = "A/Tiny", description = "game", homepage = "https://tiny.vercel.app" },
                    new { full_name = "A/../sample", description = "game" }
                } });
                var hits = await service.Search(" 跑酷 ", None);
                Check(hits.Count == 5 && hits[0].Repo == "A/Go" && hits[0].Description == "跑酷 游戏", "rank, normalize and deduplicate");
                string q = Uri.UnescapeDataString(mock.Requests[0].Query);
                Check(q.Contains("跑酷") && q.Contains("endless runner") && q.Contains("parkour game"), "one bilingual request");
                Check(hits.Count(h => h.WebUrl.Length > 0) == 2 && hits[1].Repo == "A/Tiny", "limit web destinations");
                var first = hits[0];
                Check(first.Tag == "" && await service.WebUrl("A/Go", None) == game.homepage
                    && await service.WebUrl("A/Other", None) == "" && mock.Requests.Count == 1,
                    "reuse author web metadata without looking up releases or inventing links");
                hits.Clear();
                Check((await service.Search("跑酷", None)).Count == 5 && mock.Requests.Count == 1, "query cache");
                await Throws<OperationCanceledException>(service.Search("跑酷", new CancellationToken(true)), "cancel cached search");
                await Throws<ArgumentException>(service.Search("https://fake.github.com/a/b", None), "disallow unrelated link");
                mock.Json(game);
                Check((await service.Search("https://github.com/A/Go/releases", None))[0].WebUrl == game.homepage
                    && mock.Requests.Last().AbsolutePath == "/repos/A/Go", "exact repo");
                mock.Status(404);
                await Throws<IOException>(service.Search("Unknown/Game", None), "unknown repo");
                mock.Status(429);
                await Throws<IOException>(service.Search("racing", None), "search rate limit");
                int count = mock.Requests.Count;
                await Throws<IOException>(service.Search("tetris", None), "respect search cooldown");
                Check(count == mock.Requests.Count, "no request during cooldown");
                mock.Json(new { tag_name = "v1", html_url = "https://github.com/A/Go/releases/tag/v1",
                    assets = new[] { "go-linux.zip", "source.zip", "go-windows.zip", "index.html", "a.apk",
                        "角色数据.html", "用户手册.zip", "README.HTM", "game-docs.zip", "changelog.html" }.Select(name =>
                        new { name, size = 3, state = "uploaded", browser_download_url = "https://github.com/A/Go/releases/download/v1/" + Uri.EscapeDataString(name) }).ToArray() });
                var release = await service.Probe("A/Go", None);
                Check(release.Assets.Count == 2 && release.Assets[0].Name == "go-windows.zip", "supported release assets");
                Check(first.Tag == "v1" && (await service.Search("A/Go", None)).Single().Tag == "v1",
                    "propagate only release tags discovered during probes");
                Check(GameSearch.Compatible(new Asset { Name = "EmojiRumble.html", Size = 1024 }) &&
                    GameSearch.Compatible(new Asset { Name = "EmojiRumble-Windows.zip", Size = 1024 }) &&
                    !GameSearch.Compatible(new Asset { Name = "data.pck", Size = 1024 }), "shared updater attachment policy");
                Check(release == await service.Probe("a/go", None), "release cache");
                mock.Status(404);
                Check(await service.Probe("A/No", None) == null && await service.Probe("A/No", None) == null, "cache missing build");
                mock.Status(503);
                await Throws<IOException>(service.Probe("A/Retry", None), "network errors are not empty results");
                mock.Status(403);
                mock.Status(302, "https://github.com/A/Retry/releases");
                Check(await service.Probe("A/Retry", None) == null, "no public release on fallback page");
                Check((await service.Search("B/Game", None)).Single().Repo == "B/Game", "preserve pasted repository during quota exhaustion");
                service = new GameSearch(new GameLibrary(Path.GetTempPath(), client));
                mock.Status(403);
                mock.Json(new { items = new[] { game } });
                Check((await service.Search("A/Go", None)).Single().WebUrl == game.homepage
                    && Uri.UnescapeDataString(mock.Requests.Last().Query).Contains("repo:A/Go"), "exact Pages URL using search quota");
                Check(mock.Responses.Count == 0, "all replies used");
            }
        }
        static async Task Pagination()
        {
            var mock = new Mock();
            using (var client = new HttpClient(mock))
            {
                var service = new GameSearch(new GameLibrary(Path.GetTempPath(), client));
                await Throws<ArgumentOutOfRangeException>(service.SearchPage("塔防", 0, None), "page starts at one");
                await Throws<ArgumentOutOfRangeException>(service.SearchPage("塔防", 11, None), "respect GitHub search cap");
                var projects = Enumerable.Range(0, 18).Select(n => new { full_name = "Web/Game" + n,
                    description = "tower-defense game", language = "HTML", homepage = "https://web.github.io/Game" + n + "/play/" }).ToArray();
                var sources = Enumerable.Range(0, 15).Select(n => new { full_name = "Code/Project" + n, description = "塔防游戏" });
                mock.Json(new { total_count = 122, items = sources.Cast<object>().Concat(new object[] {
                    projects[0], new { full_name = "Dot/Defense", description = "塔防游戏 Windows 桌面版", language = "C#" },
                    new { full_name = "Dot/Guide", description = "塔防游戏教程" },
                    new { full_name = "Dot/Engine", description = "tower defense game engine" },
                    new { full_name = "Dot/Tools", description = "tower-defense tools" }
                }).ToArray() });
                mock.Json(new { total_count = 24, items = projects.Cast<object>().Concat(new object[] {
                    new { full_name = "Dot/Castle", description = "Play here https://dot.github.io/Castle/demo/index.html", language = "JavaScript" },
                    new { full_name = "Dot/Fort", homepage = "https://fort-sigma.vercel.app", language = "TypeScript" },
                    new { full_name = "Dot/FortMirror", homepage = "https://fort-sigma.vercel.app", language = "TypeScript" },
                    new { full_name = "Dot/Credit", homepage = "https://dot.github.io/Credit/docs/", language = "HTML" },
                    new { full_name = "Dot/Manual", homepage = "https://dot.github.io/Manual/readme.html", language = "HTML" },
                    new { full_name = "Dot/Offline", homepage = "https://offline.games/", language = "C++" },
                    new { full_name = "Dot/Festival", homepage = "https://festival.io/", language = "JavaScript" },
                    new { full_name = "Dot/Trap", homepage = "https://trap.vercel.app.evil.test", language = "HTML" },
                    new { full_name = "Dot/Cheat", homepage = "https://foo@cheat.vercel.app/", language = "HTML" }
                }).ToArray() });
                var first = await service.SearchPage("塔防游戏", 1, None);
                Check(first.HasMore && first.Hits[1].Repo == "Dot/Defense", "favor Windows candidates");
                Check(first.Hits.All(h => h.Repo != "Dot/Guide" && h.Repo != "Dot/Engine"), "exclude tools and tutorials");
                Check(mock.Requests.Count == 1 && Uri.UnescapeDataString(mock.Requests[0].Query).Contains("tower defense"), "one bilingual metadata request");
                var run = service.Start("塔防", null);
                var a = await run.Next(None);
                Check(a.Hits.Count == 10 && a.HasMore && a.Hits.All(h => h.WebUrl != "") && mock.Requests.Count == 2,
                    "ten known web links without probing any release");
                Check(Uri.UnescapeDataString(mock.Requests[1].Query).Contains("language:TypeScript"), "genre search prioritizes web");
                await Throws<OperationCanceledException>(run.Next(new CancellationToken(true)), "cancel buffered page");
                var b = await run.Next(None);
                Check(b.Hits.Count == 10 && b.HasMore && mock.Requests.Count == 2 &&
                    !a.Hits.Select(h => h.Repo).Intersect(b.Hits.Select(h => h.Repo)).Any(), "load next ten from memory");
                var web = await service.SearchPage("tower-defense", 1, None, true);
                Check(web.Hits.Count(h => h.WebUrl != "") == 21 && mock.Requests.Count == 2, "cache aliases and validate links");
                mock.Status(404);
                var tail = await run.Next(None);
                Check(tail.Hits.Count == 1 && tail.Hits[0].WebUrl != "" && tail.HasMore && mock.Requests.Count == 3,
                    "last buffered web link plus one unavailable release");
                var sparse = service.Start("tiny", null);
                mock.Json(new { total_count = 122, items = new object[] {
                    projects[0], new { full_name = "Dot/Defense", description = "tower defense game" }
                } });
                mock.Build("Dot/Defense");
                mock.Json(new { total_count = 122, items = new object[] {
                    projects[0], new { full_name = "dot/defense", description = "塔防" },
                    new { full_name = "B/Dungeon", description = "塔防", homepage = "https://b.github.io/Dungeon/" }
                } });
                var second = await sparse.Next(None);
                Check(!second.HasMore && second.Hits.Count == 3 && second.Hits.Last().Repo == "B/Dungeon",
                    "supplement a sparse page without duplicates");
                Check(second.Hits.Any(h => h.Offer != null && h.Tag == "v2"), "mix confirmed release with web entry");
                Check(mock.Requests.Last().Query.Contains("page=2") && mock.Responses.Count == 0, "one supplemental page on demand");
            }
        }
        static async Task FillGaps()
        {
            var mock = new Mock();
            using (var client = new HttpClient(mock))
            {
                var service = new GameSearch(new GameLibrary(Path.GetTempPath(), client));
                var sites = Enumerable.Range(0, 35).Select(n => new { full_name = "Studio/Title" + n,
                    description = "multiplayer game", language = "HTML", homepage = "https://studio.github.io/Title" + n + "/" }).ToArray();
                mock.Json(new { total_count = 230, items = sites.Take(7).Cast<object>().Concat(new object[] {
                    new { full_name = "Potential/Install", description = "Windows game" }
                }) });
                mock.Json(new { total_count = 230, items = sites.Skip(6).Take(12) });
                mock.Json(new { total_count = 230, items = sites.Skip(17).Take(14) });
                var run = service.Start("多人联机", null);
                var first = await run.Next(None);
                Check(first.Hits.Count == 10 && mock.Requests.Count == 2 && mock.Requests.Last().Query.Contains("page=2") &&
                    Uri.UnescapeDataString(mock.Requests.Last().Query).Contains("language:JavaScript"),
                    "top up seven web games with one browser page");
                var second = await run.Next(None);
                Check(second.Hits.Count == 10 && mock.Requests.Count == 3 && mock.Requests.Last().Query.Contains("page=3"),
                    "top up buffered eight games with only one request");
                var third = await run.Next(None);
                Check(third.Hits.Count == 10 && mock.Requests.Count == 3 &&
                    first.Hits.Concat(second.Hits).Concat(third.Hits).Select(x => x.Repo).Distinct().Count() == 30,
                    "ten buffered means no metadata, polls or asset probes");
                mock.Json(new { total_count = 500, items = new object[0] });
                mock.Json(new { total_count = 500, items = new object[0] });
                var empty = await service.Start("sparse", null).Next(None);
                Check(empty.Hits.Count == 0 && empty.HasMore && mock.Requests.Count == 5, "stop after two sparse pages");
                mock.Json(new { items = Enumerable.Range(0, 11).Select(i => new { full_name = "Rare/Demo" + i, description = "Windows game" }) });
                for (int i = 0; i < 10; i++) mock.Status(404);
                mock.Build("Rare/Demo10");
                var rare = service.Start("rare", null);
                var zero = await rare.Next(None);
                Check(zero.Hits.Count == 0 && zero.HasMore && mock.Responses.Count == 1, "bound unsuccessful release probes");
                var last = await rare.Next(None);
                Check(!last.HasMore && last.Hits.Single().Repo == "Rare/Demo10", "keep later candidates for explicit load");
            }
        }
        static async Task Session()
        {
            var mock = new Mock();
            using (var client = new HttpClient(mock))
            {
                var service = new GameSearch(new GameLibrary(Path.GetTempPath(), client));
                var local = new[] { new Game { Repo = "Local/Game", Title = "Cave Run", Tag = "v3" } };
                var localHit = await service.Start("https://github.com/local/game", local).Next(None);
                Check(localHit.Hits.Single().Repo == "Local/Game" && !localHit.HasMore && mock.Requests.Count == 0,
                    "local repository link works without network");
                var games = Enumerable.Range(0, 8).Select(n => new { full_name = "Play/Run" + n, description = "game",
                    homepage = "https://play.github.io/Run" + n + "/" });
                mock.Json(new { items = games.Cast<object>().Concat(new object[] {
                    new { full_name = "Local/Game", description = "game" },
                    new { full_name = "Windows/Cave", description = "Windows game" },
                    new { full_name = "Other/Runner", description = "game" },
                    new { full_name = "Paper/Empty", description = "game" }
                }).ToArray() });
                mock.Build("Windows/Cave");
                var run = service.Start("Cave", local);
                var page = await run.Next(None);
                Check(page.Hits.Count == 10 && page.HasMore && page.Hits.First().Repo == "Local/Game" &&
                    page.Hits.Last().Offer != null && mock.Requests.Count == 2, "one slot means one probe only");
                mock.Status(404);
                mock.Status(503);
                var remaining = await run.Next(None);
                Check(!remaining.HasMore && remaining.Hits.Count == 0 && remaining.Warning.Length > 0,
                    "hide source-only and network-failed candidates");
                var cached = await service.Start("cave", local).Next(None);
                Check(cached.Hits.Count == 10 && cached.Hits[9].Offer != null && mock.Requests.Count == 4,
                    "reuse metadata and release across sessions");
                mock.Json(new { full_name = "Dot/Space", description = "game" });
                mock.Build("Dot/Space");
                var found = await service.Start("Dot/Space", null).Next(None);
                Check(found.Hits.Single().Offer.Tag == "v2" && !found.HasMore, "direct downloadable repository");
                mock.Status(429);
                var limited = await service.Start("Run", local).Next(None);
                Check(limited.Hits.Count == 1 && limited.Warning.Length > 0, "retain local games when GitHub is unavailable");
            }
        }
        static async Task Live(string term, bool more)
        {
            var service = new GameSearch(Library.Store);
            var run = service.Start(term, null);
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (int page = 1; page <= (more ? 3 : 1); ++page)
            {
                var timer = System.Diagnostics.Stopwatch.StartNew();
                var results = await run.Next(None);
                timer.Stop();
                foreach (var result in results.Hits) Console.WriteLine(result.Repo + " " + result.WebUrl);
                Console.WriteLine("{0}[{1}]: {2} web, {3} downloads, more={4}, {5}ms", term, page,
                    results.Hits.Count(h => h.WebUrl.Length > 0), results.Hits.Count(h => h.Offer != null),
                    results.HasMore, timer.ElapsedMilliseconds);
                Check((page > 1 || results.Hits.Count > 0) && results.Hits.Count <= 10 &&
                    results.Hits.All(h => seen.Add(h.Repo) && (h.WebUrl.Length > 0 || h.Offer != null)), "live playable search");
                if (!results.HasMore) break;
            }
            var release = await service.Probe("QiYe0426/EmojiRumble", None);
            Check(release != null && release.Assets.Count > 0, "live release");
            Console.WriteLine(release.Repo + " " + release.Tag + ": " + String.Join(", ", release.Assets.Select(a => a.Name)));
        }
        public static int Main(string[] args)
        {
            try
            {
                Console.OutputEncoding = Encoding.UTF8;
                Offline().GetAwaiter().GetResult();
                Pagination().GetAwaiter().GetResult();
                Session().GetAwaiter().GetResult();
                FillGaps().GetAwaiter().GetResult();
                if (args.Length > 0 && args[0] == "--live")
                    Live(args.Length > 1 ? args[1] : "跑酷", args.Contains("--more")).GetAwaiter().GetResult();
                Console.WriteLine("PlayDock search passed {0} checks.", checks);
                return 0;
            }
            catch (Exception error) { Console.Error.WriteLine(error); return 1; }
        }
    }
}
