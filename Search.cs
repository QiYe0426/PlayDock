using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace PlayDock
{
    internal sealed class SearchHit
    {
        public string Repo, Description, WebUrl;
        public string Tag = "";
        public Release Offer;
        internal bool WebProject;
    }

    internal sealed class SearchBatch
    {
        public List<SearchHit> Hits = new List<SearchHit>();
        public bool HasMore;
        public string Warning = "";
    }

    // One cursor per search. Results from a GitHub response stay in memory until
    // the user asks to see more. There is no timer or background prefetch.
    internal sealed class SearchSession
    {
        private const int Limit = 10;
        private readonly GameSearch catalog;
        private readonly string query;
        private readonly Dictionary<string, Game> local = new Dictionary<string, Game>(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> links = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private readonly Queue<SearchHit> ready = new Queue<SearchHit>();
        private readonly List<SearchHit> pending = new List<SearchHit>();
        private int allPage, webPage, busy;
        private bool direct, preferWeb, initialized;

        internal SearchSession(GameSearch catalog, string query, IEnumerable<Game> installed,
            IEnumerable<string> alreadyShown = null)
        {
            this.catalog = catalog;
            this.query = query;
            if (alreadyShown != null) seen.UnionWith(alreadyShown);
            foreach (var game in installed ?? Enumerable.Empty<Game>())
                if (game != null && !String.IsNullOrEmpty(game.Repo)) local[game.Repo] = game;
        }

        private void Initialize()
        {
            string term = GameSearch.NormalizeTerm(query);
            direct = term.Contains("/");
            preferWeb = !direct && GameSearch.IsGenre(term);
            webPage = preferWeb ? 1 : 0;
            allPage = 1;
            foreach (var game in local.Values)
            {
                bool matches = direct ? String.Equals(game.Repo, term, StringComparison.OrdinalIgnoreCase)
                    : (game.Title + " " + game.Repo).IndexOf(query.Trim(), StringComparison.OrdinalIgnoreCase) >= 0;
                if (!matches || !seen.Add(game.Repo)) continue;
                ready.Enqueue(new SearchHit { Repo = game.Repo, Tag = game.Tag ?? "", Description = "", WebUrl = "" });
                if (direct) allPage = 0;
            }
            initialized = true;
        }

        private async Task ReadMetadata(bool supplement, CancellationToken ct)
        {
            bool browser = webPage > 0 && (preferWeb || allPage == 0 || (supplement && ready.Count > 0));
            int page = browser ? webPage : allPage;
            var batch = await catalog.SearchPage(query, page, ct, browser).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            if (browser) webPage = batch.HasMore ? page + 1 : 0;
            else allPage = batch.HasMore ? page + 1 : 0;
            preferWeb = !browser;

            // Search aliases can match an installed game even when its local title doesn't.
            foreach (var hit in batch.Hits.OrderByDescending(h => local.ContainsKey(h.Repo)))
            {
                if (seen.Contains(hit.Repo)) continue;
                Game installed;
                Release offer;
                bool cached = catalog.TryOffer(hit.Repo, out offer);
                if (local.TryGetValue(hit.Repo, out installed) || !String.IsNullOrEmpty(hit.WebUrl) || offer != null)
                {
                    if (!String.IsNullOrEmpty(hit.WebUrl) && !links.Add(hit.WebUrl) && installed == null) continue;
                    seen.Add(hit.Repo);
                    ready.Enqueue(new SearchHit { Repo = hit.Repo, Description = hit.Description, WebUrl = hit.WebUrl,
                        Tag = installed != null ? installed.Tag : hit.Tag, Offer = offer });
                }
                else if (!cached && !(browser && hit.WebProject))
                {
                    seen.Add(hit.Repo);
                    pending.Add(hit);
                }
            }
        }

        private async Task<Release> Resolve(SearchHit hit, SearchBatch batch, CancellationToken token)
        {
            try { return await catalog.Probe(hit.Repo, token).ConfigureAwait(false); }
            catch (Exception e)
            {
                if (!(e is IOException || e is System.Net.Http.HttpRequestException || e is TimeoutException ||
                    e is OperationCanceledException || e is InvalidDataException)) throw;
                batch.Warning = direct ? e.Message : "部分仓库暂时无法核对版本，已保留可用结果。";
                return null;
            }
        }

        private async Task FillFromReleases(SearchBatch batch, CancellationToken ct)
        {
            // A wave can start at most as many probes as there are empty slots.
            // Keep exact repository lookups patient, but do not hold up known games.
            using (var budget = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                if (!direct) budget.CancelAfter(TimeSpan.FromSeconds(ready.Count == 0 ? 5 : 2));
                // Leave unexamined candidates for the next explicit load.
                int remaining = Limit;
                while (remaining > 0 && ready.Count < Limit && pending.Count > 0 && !budget.IsCancellationRequested)
                {
                    int count = Math.Min(Math.Min(2, remaining), Math.Min(pending.Count, Limit - ready.Count));
                    remaining -= count;
                    var checks = pending.Take(count).Select(x => Resolve(x, batch, budget.Token)).ToArray();
                    var offers = await Task.WhenAll(checks).ConfigureAwait(false);
                    ct.ThrowIfCancellationRequested();
                    for (int i = 0; i < count; ++i)
                    {
                        if (offers[i] == null) continue;
                        var hit = pending[i];
                        ready.Enqueue(new SearchHit { Repo = hit.Repo, Description = hit.Description,
                            WebUrl = "", Offer = offers[i], Tag = offers[i].Tag });
                    }
                    pending.RemoveRange(0, count);
                }
            }
        }

        internal async Task<SearchBatch> Next(CancellationToken ct, bool shuffle = false)
        {
            if (Interlocked.Exchange(ref busy, 1) != 0) throw new InvalidOperationException("搜索正在进行中。");
            try
            {
                ct.ThrowIfCancellationRequested();
                if (!initialized) Initialize();
                var batch = new SearchBatch();
                // One initial pool plus at most one supplemental pool per click.
                // If there is a buffered tail, that already counts as the first
                // pool. Never touch another page or release once all ten fit.
                int pools = ready.Count > 0 || pending.Count > 0 ? 1 : 0;
                bool checkedReleases = false;
                using (var budget = CancellationTokenSource.CreateLinkedTokenSource(ct))
                {
                    if (!direct) budget.CancelAfter(TimeSpan.FromSeconds(7));
                    try
                    {
                        while (ready.Count < Limit)
                        {
                            budget.Token.ThrowIfCancellationRequested();
                            // A browser page can fill multiple gaps in one round trip.
                            // Only probe releases if that would still leave free slots.
                            bool canTopUpWeb = webPage > 0 && pools < 2 && ready.Count > 0;
                            if (pending.Count > 0 && !checkedReleases && !canTopUpWeb)
                            {
                                checkedReleases = true;
                                await FillFromReleases(batch, budget.Token).ConfigureAwait(false);
                                continue;
                            }
                            if (pools >= 2 || (webPage == 0 && allPage == 0)) break;
                            await ReadMetadata(pools > 0, budget.Token).ConfigureAwait(false);
                            pools++;
                        }
                    }
                    catch (OperationCanceledException)
                    {
                        ct.ThrowIfCancellationRequested();
                        batch.Warning = ready.Count > 0 ? "查询超时，已保留可用结果。" : "查询超时，请重试。";
                    }
                    catch (Exception e)
                    {
                        ct.ThrowIfCancellationRequested();
                        if (ready.Count == 0 || !(e is IOException || e is System.Net.Http.HttpRequestException || e is TimeoutException)) throw;
                        batch.Warning = e.Message;
                    }
                }
                ct.ThrowIfCancellationRequested();
                if (shuffle && ready.Count > 1)
                {
                    // Stay within the user's query and never requeue an already shown game.
                    var random = new Random();
                    var buffer = ready.OrderBy(hit => random.Next()).ToArray();
                    ready.Clear();
                    foreach (var hit in buffer) ready.Enqueue(hit);
                }
                while (batch.Hits.Count < Limit && ready.Count > 0) batch.Hits.Add(ready.Dequeue());
                batch.HasMore = ready.Count > 0 || pending.Count > 0 || allPage > 0 || webPage > 0;
                if (direct && batch.Hits.Count == 0 && batch.Warning.Length == 0)
                    batch.Warning = "该仓库未找到可用的网页版或安装包。";
                return batch;
            }
            finally { Interlocked.Exchange(ref busy, 0); }
        }
    }

    internal sealed class GameSearch
    {
        private readonly GameLibrary store;
        private readonly Recent<SearchBatch> searches = new Recent<SearchBatch>(30);
        private readonly Recent<Release> releases = new Recent<Release>(120);
        private readonly Recent<string> tags = new Recent<string>(120);

        internal GameSearch(GameLibrary store) { this.store = store; }

        internal SearchSession Start(string query, IEnumerable<Game> installed)
        {
            return new SearchSession(this, query, installed);
        }

        internal bool TryOffer(string repo, out Release offer) { return releases.TryGet(repo, out offer); }

        // Cache successes (including "no published build"), never transient failures.
        private sealed class Recent<T>
        {
            readonly Dictionary<string, Tuple<DateTime,T>> values =
                new Dictionary<string, Tuple<DateTime,T>>(StringComparer.OrdinalIgnoreCase);
            readonly int limit;
            public Recent(int limit) { this.limit = limit; }
            public bool TryGet(string key, out T result)
            {
                lock (values)
                {
                    Tuple<DateTime,T> entry;
                    if (values.TryGetValue(key, out entry) && entry.Item1 > DateTime.UtcNow)
                    {
                        result = entry.Item2;
                        return true;
                    }
                    result = default(T);
                    return false;
                }
            }
            public void Put(string key, T result)
            {
                lock (values)
                {
                    if (values.Count >= limit) values.Remove(values.OrderBy(x => x.Value.Item1).First().Key);
                    values[key] = Tuple.Create(DateTime.UtcNow.AddMinutes(5), result);
                }
            }
            public T[] Snapshot()
            {
                lock (values) return values.Values.Where(x => x.Item1 > DateTime.UtcNow)
                    .OrderByDescending(x => x.Item1).Select(x => x.Item2).ToArray();
            }
        }

        private const int PageSize = 100, LastPage = 1000 / PageSize;
        private sealed class Matches
        {
            public int total_count { get; set; }
            public List<Repository> items { get; set; }
        }
        private sealed class Repository
        {
            public string full_name { get; set; }
            public string description { get; set; }
            public string homepage { get; set; }
            public string language { get; set; }
            public string[] topics { get; set; }
            public bool archived { get; set; }
            public bool disabled { get; set; }
        }

        // Each group is also a set of input aliases. Include topic spellings (e.g.
        // "tower-defense") alongside Chinese names and English descriptions.
        private static readonly Dictionary<string,string> Aliases = BuildAliases();
        private static Dictionary<string,string> BuildAliases()
        {
            var aliases = new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase);
            foreach (var group in new[] {
                "塔防|tower defense|tower defence|tower-defense|towerdefense",
                "跑酷|endless runner|parkour game|endless-runner|酷跑",
                "贪吃蛇|貪吃蛇|snake game|snake-game|snakegame",
                "多人联机|多人对战|online multiplayer game|multiplayer browser game|multiplayer-game",
                "俄罗斯方块|tetris|tetris-game", "扫雷|minesweeper|mine-sweeper", "象棋|中国象棋|xiangqi|chinese chess",
                "五子棋|gomoku|five in a row", "我的世界|minecraft|minecraft clone", "国际象棋|chess game|chess-game",
                "数独|sudoku|sudoku-game", "消消乐|三消|match-3|match three", "推箱子|sokoban",
                "赛车|飙车|racing game|racing-game|car racing", "射击|射击游戏|shooter game|shooting-game",
                "平台跳跃|横版跳跃|platformer|platform-game", "地牢|地牢探险|dungeon crawler|dungeon-crawler",
                "肉鸽|肉鸽游戏|roguelike|roguelite", "策略|策略游戏|strategy game|strategy-game",
                "卡牌|卡牌游戏|card game|card-game", "解谜|益智|puzzle-game|puzzle game",
                "坦克大战|battle city|tank game", "弹幕游戏|弹幕射击|bullet hell|bullet-hell",
                "打砖块|breakout game|brick breaker|brick-breaker", "切水果|水果忍者|fruit ninja",
                "双人|双人游戏|双人对战|two player game|two-player-game", "2048|2048-game|game-2048",
                "生存游戏|生存|survival game|survival-game", "模拟经营|经营游戏|management game|tycoon game"
            })
            {
                string[] terms = group.Split('|');
                string query = String.Join(" OR ", terms.Select(t => t.IndexOfAny(new[] {' ', '-'}) >= 0 ? "\"" + t + "\"" : t));
                foreach (var term in terms) aliases[term] = query;
            }
            aliases["联机"] = aliases["多人游戏"] = aliases["多人联机"];
            aliases["塔防类"] = aliases["炮塔防御"] = aliases["塔防"];
            return aliases;
        }
        private static readonly Regex NotGame = new Regex(
            @"教程|脚手架|游戏引擎|开发框架|游戏辅助|外挂|机器人|游戏合集|资料汇总|学习笔记|源码合集|攻略|求解器|工具箱|" +
            @"\b(awesome|tutorials?|templates?|cheats?|plugins?|boilerplate|walkthrough|resources|sdk|wiki|modpack|launcher|how[- ]to[- ](make|build)|solvers?|cheat[- ]?sheet|game[- ]?assets?|training[- ]agent|reinforcement[- ]learning)\b|" +
            @"\b(game|gaming)[- ]?(engine|framework|server|library|tools?)\b|\b(collection of|list of|curated) (tools|games)\b|[-_]tools?\b|" +
            @"contributions?[- ](graph|calendar)|\b(game[- ]development[- ]toolkit|crypto|web3|nft|agent[- ]training)\b");
        private static readonly Regex GameHint = new Regex(
            @"游戏|联机|乱斗|跑酷|贪吃蛇|方块|塔防|消消乐|扫雷|棋|射击|益智|双人|地牢|像素|解谜|game|rogueli[kt]e|puzzle|tetris|platformer|racing|rpg|arcade|tower[- ]?defen[cs]e|endless[- ]runner|multiplayer|shooter|simulator|2048|sokoban|dungeon|minesweeper");

        private static readonly Regex BrowserGame = new Regex(
            @"浏览器|网页版|网页游戏|在线玩|在线试玩|html5|webgl|web[- ]game|play[- ]online|browser[- ]game|web[- ]based|canvas|phaser|three\.?js");
        private static readonly Regex DownloadHint = new Regex(
            @"windows|win64|desktop|portable|可执行|电脑版|桌面版|/releases|standalone|download|免安装");
        private static readonly Regex DesktopLanguage = new Regex(@"^(C#|C\+\+|C|GDScript|Rust|Pascal|Zig|Lua|Java|Go)$");
        private static readonly Regex WebLanguage = new Regex(@"^(JavaScript|HTML|TypeScript|Vue|Svelte|CSS|Dart|Elm)$");
        private static readonly Regex DescriptionUrl = new Regex(@"https?://[a-zA-Z0-9.-]+(?:/[a-zA-Z0-9._~/-]*)?(?=$|[\s),，。!！])");
        private static readonly Regex PlayPath = new Regex(
            @"^(/(app|bin-release|build|dist|web|webgl|game|play|demo|public|html5|export|release)){0,5}(/(?!(readme|about|docs?|manual|changelog)\.)[a-z0-9_-]+\.html?)?$");
        private static readonly Regex HostedApp = new Regex(
            @"^([a-z0-9][a-z0-9-]*)\.(vercel\.app|netlify\.app|pages\.dev|web\.app|firebaseapp\.com|onrender\.com)$");
        private static readonly Regex GameDomain = new Regex(@"^(?:www\.)?([a-z][a-z0-9-]{3,})\.(io|online|game|games|fun|app)$");

        // Keep links from author metadata only. A "has_pages" bit alone may mean
        // documentation. Don't fetch third-party pages or infer a missing URL.
        private static string WebEntry(string repo, string homepage, bool browser)
        {
            if (String.IsNullOrWhiteSpace(homepage)) return "";
            homepage = homepage.Trim();
            if (HostedApp.IsMatch(homepage)) homepage = "https://" + homepage;
            Uri uri;
            if (!Uri.TryCreate(homepage, UriKind.Absolute, out uri)
                || !uri.IsWellFormedOriginalString() || !uri.IsDefaultPort || uri.UserInfo.Length > 0
                || uri.Query.Length != 0 || uri.Fragment.Length != 0 || uri.HostNameType != UriHostNameType.Dns
                || (uri.Scheme != "http" && uri.Scheme != "https")) return "";
            string[] id = repo.ToLowerInvariant().Split('/');
            string path = uri.AbsolutePath.TrimEnd('/').ToLowerInvariant();
            if (uri.Host == id[0] + ".github.io")
            {
                string prefix = id[1] == uri.Host ? "" : "/" + id[1];
                if (path.StartsWith(prefix, StringComparison.Ordinal) && PlayPath.IsMatch(path.Substring(prefix.Length)))
                    return "https://" + uri.Host + uri.AbsolutePath;
            }
            if (uri.Host == "js13kgames.com" && Regex.IsMatch(path, @"^/(entries|games)/[a-z0-9-]+$"))
                return "https://" + uri.Host + uri.AbsolutePath;
            if (uri.Scheme != "https") return "";
            // Standalone HTTPS browser games sometimes publish at their exact
            // title (e.g. RepoName.io), without a hosting-provider suffix.
            var custom = GameDomain.Match(uri.Host);
            if (browser && custom.Success && path.Length == 0 && !uri.Host.Contains("xn--")
                && (id[1] == custom.Groups[1].Value || id[1] == uri.Host)) return uri.AbsoluteUri;
            var hosted = HostedApp.Match(uri.Host);
            if (hosted.Success && PlayPath.IsMatch(path))
            {
                // Common deployments add a suffix to the project name.
                var slug = hosted.Groups[1].Value.Replace("-", "");
                var name = Regex.Replace(id[1], "[^a-z0-9]", "");
                if (slug == name || (browser && name.Length >= 4 && slug.StartsWith(name, StringComparison.Ordinal)))
                    return uri.AbsoluteUri;
            }
            return "";
        }

        private static SearchHit ConvertHit(Repository r, bool direct, string term, out int score)
        {
            score = 0;
            if (r == null || r.disabled || (!direct && r.archived)) return null;
            string repo;
            try { repo = Library.ParseRepo(r.full_name); }
            catch (ArgumentException) { return null; }
            if (repo != r.full_name) return null;
            var description = Regex.Replace(r.description ?? "", @"[\s\u202a-\u202e\u2066-\u2069]+", " ").Trim();
            var name = repo.Split('/')[1];
            var content = (name + " " + description + " " + String.Join(" ", r.topics ?? new string[0])).ToLowerInvariant();
            bool exact = String.Equals(name, term, StringComparison.OrdinalIgnoreCase);
            bool genre = Aliases.ContainsKey(term);
            if (!direct && (NotGame.IsMatch(content) || (!genre && !exact && !GameHint.IsMatch(content)))) return null;
            bool browser = WebLanguage.IsMatch(r.language ?? "") || BrowserGame.IsMatch(content);
            var site = WebEntry(repo, r.homepage, browser);
            if (browser && site.Length == 0)
                foreach (Match link in DescriptionUrl.Matches(description))
                {
                    site = WebEntry(repo, link.Value, browser);
                    if (site.Length > 0) break;
                }
            // A Windows hint or desktop language makes a release check more useful.
            // Keep browser-native projects with a known link in a separate group.
            score = (exact && !genre ? 20 : 0) + (content.Contains("游戏") ? 1 : 0)
                + (GameHint.IsMatch(content) ? 2 : 0);
            if (site.Length > 0) score += browser ? 4 : 0;
            else score += (DownloadHint.IsMatch(content) ? 8 : 0)
                + (DesktopLanguage.IsMatch(r.language ?? "") ? 3 : 0)
                - (browser ? 2 : 0)
                - (Regex.IsMatch(content, @"android|ios game|demo|sample|example|prototype|练习|学习|作业|实验|教程") ? 5 : 0);
            return new SearchHit { Repo = repo, Description = description, WebUrl = site,
                WebProject = WebLanguage.IsMatch(r.language ?? "") && !DownloadHint.IsMatch(content) };
        }

        private async Task<Repository> GetRepository(string repo, CancellationToken ct)
        {
            try { return await store.RepositoryMetadata<Repository>("repos/" + repo, false, ct).ConfigureAwait(false); }
            catch (GameLibrary.ApiQuotaException) { }
            // An independent search quota can still resolve a Pages-only game.
            var path = "search/repositories?per_page=1&q=" + Uri.EscapeDataString("repo:" + repo);
            var results = await store.RepositoryMetadata<Matches>(path, true, ct).ConfigureAwait(false);
            return results == null || results.items == null ? null : results.items.FirstOrDefault();
        }

        internal async Task<List<SearchHit>> Search(string query, CancellationToken ct)
        {
            var result = await SearchPage(query, 1, ct).ConfigureAwait(false);
            return result.Hits;
        }

        private IEnumerable<SearchHit> CachedHits(string repo)
        {
            return searches.Snapshot().SelectMany(batch => batch.Hits)
                .Where(h => String.Equals(repo, h.Repo, StringComparison.OrdinalIgnoreCase));
        }

        internal async Task<string> WebUrl(string repo, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            repo = Library.ParseRepo(repo);
            var hit = CachedHits(repo).FirstOrDefault();
            if (hit == null) hit = (await Search(repo, ct).ConfigureAwait(false)).FirstOrDefault();
            return hit == null ? "" : hit.WebUrl ?? "";
        }

        private async Task<Matches> Lookup(string keywords, int page, bool browser, bool discovery, CancellationToken ct)
        {
            var q = keywords + (discovery ? " template:false" : " in:name,description,topics") + " archived:false";
            if (browser) q += " language:JavaScript language:TypeScript language:HTML";
            string path = "search/repositories?per_page=" + PageSize + "&page=" + page + "&q=" + Uri.EscapeDataString(q);
            var matches = await store.RepositoryMetadata<Matches>(path, true, ct).ConfigureAwait(false);
            if (matches == null || matches.items == null) throw new InvalidDataException("无法读取 GitHub 搜索结果。");
            return matches;
        }

        internal static string NormalizeTerm(string query)
        {
            string term = Regex.Replace(query ?? "", @"\s+", " ").Trim();
            if (term.Length == 0) throw new ArgumentException("请输入游戏、玩法或仓库地址。");
            if (term.Contains("/") || term.Contains("\\")) return Library.ParseRepo(term);
            if (term.Length > 220) throw new ArgumentException("关键词太长，请缩短后重试。");
            string stripped = Regex.Replace(term, @"\s*(类游戏|小游戏|游戏|类| games?)$", "", RegexOptions.IgnoreCase);
            return Aliases.ContainsKey(stripped) ? stripped : term;
        }

        internal static bool IsGenre(string term) { return Aliases.ContainsKey(term); }

        // One GitHub metadata request. A session consumes this pool lazily and
        // never presents unverified candidates as playable results.
        internal async Task<SearchBatch> SearchPage(string query, int page, CancellationToken ct, bool browser = false, bool discovery = false)
        {
            ct.ThrowIfCancellationRequested();
            if (page < 1 || page > LastPage) throw new ArgumentOutOfRangeException("page");
            string term = NormalizeTerm(query);
            bool direct = term.Contains("/");
            string keywords;
            if (!Aliases.TryGetValue(term, out keywords)) keywords = term;
            string key = keywords + (discovery ? "\ndiscover:" : browser ? "\nweb:" : "\nall:");
            SearchBatch cached;
            if (!discovery && searches.TryGet(key + page, out cached))
                return new SearchBatch { Hits = new List<SearchHit>(cached.Hits), HasMore = cached.HasMore };
            var batch = new SearchBatch();
            if (direct)
            {
                if (page > 1) return batch;
                try
                {
                    var repo = await GetRepository(term, ct).ConfigureAwait(false);
                    int score;
                    var match = ConvertHit(repo, true, term, out score);
                    if (match == null || !String.Equals(match.Repo, term, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException("仓库信息不匹配，请核对作者和仓库名。");
                    batch.Hits.Add(match);
                }
                catch (GameLibrary.ApiQuotaException)
                {
                    // Probe can still use the public GitHub releases page.
                    batch.Hits.Add(new SearchHit { Repo = term, Description = "", WebUrl = "" });
                    return batch;
                }
            }
            else
            {
                var results = await Lookup(keywords, page, browser, discovery, ct).ConfigureAwait(false);
                batch.HasMore = page < LastPage && results.total_count > PageSize * page;
                var ranked = new List<KeyValuePair<int,SearchHit>>();
                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var repo in results.items)
                {
                    ct.ThrowIfCancellationRequested();
                    int score;
                    var match = ConvertHit(repo, false, term, out score);
                    if (match != null && seen.Add(match.Repo)) ranked.Add(new KeyValuePair<int,SearchHit>(score, match));
                }
                batch.Hits = ranked.OrderByDescending(x => x.Value.WebUrl.Length > 0)
                    .ThenByDescending(x => x.Key).Select(x => x.Value).ToList();
            }
            ct.ThrowIfCancellationRequested();
            foreach (var hit in batch.Hits)
            {
                string tag;
                if (tags.TryGet(hit.Repo, out tag)) hit.Tag = tag;
            }
            searches.Put(key + page, batch);
            return new SearchBatch { Hits = new List<SearchHit>(batch.Hits), HasMore = batch.HasMore };
        }

        private static readonly Regex OtherPlatform = new Regex(
            @"(^|[ ._-])(linux(32|64)?|ubuntu|debian|mac(os|osx)?|osx|darwin|android|ios|arm(64)?|aarch64|source(code)?|src|symbols|debug|server|sdk|docs?|manual|changelog|readme|instructions?|guides?|assets?|licenses?|credits?|checksums?|screenshots?|soundtrack)([ ._-]|$)|角色数据|使用说明|游戏说明|更新日志|操作指南|玩法介绍|用户手册|许可证|角色图鉴",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        internal static bool Compatible(Asset asset)
        {
            return asset != null && !String.IsNullOrWhiteSpace(asset.Name)
                && Regex.IsMatch(asset.Name, @"\.(exe|zip|html?)\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)
                && !OtherPlatform.IsMatch(asset.Name)
                && asset.Size <= (1L << 30) && (asset.Size > 0 || (asset.EstimatedSize && asset.Size == 0));
        }

        internal static void FilterAssets(Release release)
        {
            release.Assets.RemoveAll(a => !Compatible(a));
        }

        internal async Task<Release> Probe(string repo, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            repo = Library.ParseRepo(repo);
            Release release;
            if (releases.TryGet(repo, out release)) return release;
            using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                timeout.CancelAfter(TimeSpan.FromSeconds(15));
                try
                {
                    release = await store.Latest(repo, timeout.Token).ConfigureAwait(false);
                    timeout.Token.ThrowIfCancellationRequested();
                    tags.Put(repo, release.Tag);
                    foreach (var hit in CachedHits(repo)) hit.Tag = release.Tag;
                    FilterAssets(release);
                    if (release.Assets.Count == 0) release = null;
                }
                catch (GameLibrary.NoReleaseException) { release = null; }
                catch (OperationCanceledException)
                {
                    ct.ThrowIfCancellationRequested();
                    throw new TimeoutException("检查该游戏的发行版超时，请重试。");
                }
            }
            ct.ThrowIfCancellationRequested();
            releases.Put(repo, release);
            return release;
        }
    }
}
