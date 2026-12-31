using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Linq;
using System.Text.RegularExpressions;

namespace PlayDock
{
    // Launch targets for the initial view while the first live search runs.
    // DownloadGame still resolves release versions and assets live.
    internal static class Featured
    {
        sealed class Entry
        {
            internal readonly string Repo, Name, Summary, WebUrl;
            internal readonly Regex Portable;

            internal Entry(string repo, string name, string summary, string pattern = null, string webUrl = "")
            {
                Repo = repo;
                Name = name;
                Summary = summary;
                WebUrl = webUrl;
                if (pattern != null)
                    Portable = new Regex(@"\A" + pattern + @"\.zip\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
            }
        }

        static readonly Entry[] Games = {
            new Entry("QiYe0426/EmojiRumble", "疯狂 emoji 乱斗", "变身表情包，在竞技场里和好友大乱斗。",
                "EmojiRumble-Windows"),
            new Entry("JGRennison/OpenTTD-patches", "OpenTTD JGR", "铺设铁路、连接城市，经营你的运输公司。",
                @"openttd-jgrpp-[0-9.]+-windows-win64"),
            new Entry("supertuxkart/stk-code", "SuperTuxKart", "驾驶卡丁车，靠漂移和道具冲过终点。",
                @"SuperTuxKart-[0-9.]+-win"),
            new Entry("flareteam/flare-game", "Flare", "探索废墟，击退怪物，收集装备。",
                @"flare-win-v[0-9.]+"),
            new Entry("endless-sky/endless-sky", "Endless Sky", "驾驶飞船穿梭星系，贸易、战斗并组建舰队。",
                @"EndlessSky-win64-v[0-9.]+"),
            new Entry("luanti-org/luanti", "Luanti", "选择沙盒世界，和朋友一起探索和建造。",
                @"luanti-[0-9.]+-win64"),
            new Entry("Warzone2100/warzone2100", "Warzone 2100", "在废土上建造基地，设计战车，指挥军团。",
                "warzone2100_win_x64_archive"),
            new Entry("yairm210/Unciv", "Unciv", "从一座城市开始，逐回合发展你的文明。",
                "Unciv-Windows64"),
            new Entry("redeclipse/base", "Red Eclipse", "蹬墙、跳跃，在科幻竞技场中高速交火。",
                @"redeclipse_[0-9.]+_win"),
            new Entry("crawl/crawl", "Dungeon Crawl", "深入随机地牢，寻找传说中的佐特宝珠。",
                @"dcss-[0-9.]+-win32-tiles"),
            new Entry("pshenok/server-survival", "Server Survival", "部署服务器，抵挡不断增长的访问流量。",
                webUrl: "https://pshenok.github.io/server-survival/"),
            new Entry("mateuszsokola/2048-in-react", "2048", "滑动方块，合并相同数字，挑战 2048。",
                webUrl: "https://mateuszsokola.github.io/2048-in-react/"),
            new Entry("StarKnightt/operation-ironhold", "Operation Ironhold", "穿过仓库区，在第一人称交火中突围。",
                webUrl: "https://starknightt.github.io/operation-ironhold/"),
            new Entry("seluce/Layer8Problem", "Layer8Problem", "独自负责整家公司的 IT 部门，应对突发故障。",
                webUrl: "https://seluce.github.io/Layer8Problem/"),
            new Entry("KrasimirKralev/harvest-hollow", "Harness Hollow", "邀请伙伴，一起打理立体农场。",
                webUrl: "https://krasimirkralev.github.io/harvest-hollow/"),
            new Entry("KlasterK/moonsbox", "Moonsbox", "在沙盘里混合不同材料，观察它们的反应。",
                webUrl: "https://klasterk.github.io/moonsbox/"),
            new Entry("vicimpa/kharos", "Kharos", "在随机地图上经营资源，调度军队作战。",
                webUrl: "https://vicimpa.github.io/kharos/"),
            new Entry("SamadiPour/snack-hole-game", "Snack Hole", "操控黑洞穿过城市，从路锥一路吞到高楼。",
                webUrl: "https://samadipour.github.io/snack-hole-game/"),
            new Entry("jakethakur/antorax", "Antorax", "在奇幻世界中探索、战斗，培养自己的角色。",
                webUrl: "https://jakethakur.github.io/antorax/"),
            new Entry("revfactory/tower-defense", "Crystal Guard", "沿路部署防御塔，守住水晶。",
                webUrl: "https://revfactory.github.io/tower-defense/"),
            new Entry("odin1024/jimao", "几猫", "在浏览器里体验第一人称射击。",
                webUrl: "https://odin1024.github.io/jimao/"),
            new Entry("Gentleman-Programming/mate-o-muerte", "Mate o Muerte", "在复古像素关卡里奔跑、跳跃、射击。",
                webUrl: "https://gentleman-programming.github.io/mate-o-muerte/")
        };

        static Entry Find(string repo)
        {
            return Games.FirstOrDefault(g => String.Equals(g.Repo, repo, StringComparison.OrdinalIgnoreCase));
        }

        internal static string Title(string repo)
        {
            var game = Find(repo);
            return game == null ? null : game.Name;
        }

        internal static int PreferredAsset(Release release)
        {
            var game = release == null ? null : Find(release.Repo);
            if (game == null || game.Portable == null) return -1;
            return release.Assets.FindIndex(asset => asset != null && game.Portable.IsMatch(asset.Name ?? ""));
        }

        internal static List<SearchHit> Seeds()
        {
            return Games.Select(g => new SearchHit { Repo = g.Repo, Description = g.Summary, WebUrl = g.WebUrl }).ToList();
        }

        // A shuffled set of GitHub topics, not a list of repositories. Larger
        // topics can use a deeper random page within GitHub's search window.
        internal sealed class Rotation
        {
            const int BatchSize = 10, HistorySize = 500, ReserveSize = 200;
            static readonly string[] Topics = {
                "game language:JavaScript", "game language:TypeScript", "game language:HTML",
                "browser-game", "html5-game", "javascript-game", "web-game", "arcade-game",
                "puzzle-game", "multiplayer-game", "platformer", "canvas-game", "js13k",
                "phaser topic:game", "threejs topic:game", "roguelike", "game-jam", "godot topic:game"
            };
            readonly Random random = new Random();
            readonly Queue<string> topics = new Queue<string>();
            readonly List<string> history = new List<string>();
            readonly List<SearchHit> reserve = new List<SearchHit>();
            readonly string file;

            internal Rotation(string data)
            {
                if (String.IsNullOrEmpty(data)) return;
                file = Path.Combine(data, "discovery-history.txt");
                try
                {
                    var info = new FileInfo(file);
                    if (info.Exists && info.Length <= 1024*1024 && (info.Attributes & FileAttributes.ReparsePoint) == 0)
                        history.AddRange(File.ReadLines(file).Take(HistorySize));
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }

            static string Link(SearchHit hit)
            {
                return (hit.WebUrl ?? "").TrimEnd('/');
            }

            // History contains identifiers only. Never read launch URLs, versions
            // or other executable metadata back from the history file.
            internal void Remember(IEnumerable<SearchHit> displayed)
            {
                history.InsertRange(0, displayed.Select(h => h.Repo + "\t" + Link(h)));
                if (history.Count > HistorySize) history.RemoveRange(HistorySize, history.Count - HistorySize);
                if (file == null) return;
                var temp = file + "." + Guid.NewGuid().ToString("N");
                try
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(file));
                    File.WriteAllLines(temp, history);
                    if (File.Exists(file)) File.Replace(temp, file, null);
                    else File.Move(temp, file);
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
                finally
                {
                    try { if (File.Exists(temp)) File.Delete(temp); }
                    catch (IOException) { }
                    catch (UnauthorizedAccessException) { }
                }
            }

            internal List<SearchHit> Initial()
            {
                var recent = new HashSet<string>(history.Take(10).Select(s => s.Split('\t')[0]), StringComparer.OrdinalIgnoreCase);
                return Seeds().OrderBy(h => recent.Contains(h.Repo)).ThenBy(h => random.Next()).Take(BatchSize).ToList();
            }

            static bool Add(SearchHit hit, HashSet<string> blocked, List<SearchHit> output)
            {
                var link = Link(hit);
                if (blocked.Contains(hit.Repo) || (link.Length > 0 && blocked.Contains(link))) return false;
                blocked.Add(hit.Repo);
                if (link.Length > 0) blocked.Add(link);
                output.Add(hit);
                return true;
            }

            static string TitleKey(string repo)
            {
                var name = repo.Substring(repo.IndexOf('/') + 1);
                return Regex.Replace(name, @"[-_.]+", "");
            }

            // Prefer different names and authors without dropping legitimate games
            // when a topic has few contributors.
            List<SearchHit> Mix(List<SearchHit> fresh, IEnumerable<SearchHit> current)
            {
                var names = new HashSet<string>(history.Select(line => TitleKey(line.Split('\t')[0])), StringComparer.OrdinalIgnoreCase);
                foreach (var hit in current) names.Add(TitleKey(hit.Repo));
                var authors = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var varied = new List<SearchHit>();
                var sameAuthor = new List<SearchHit>();
                var sameName = new List<SearchHit>();
                foreach (var hit in fresh.OrderBy(h => random.Next()))
                {
                    if (!names.Add(TitleKey(hit.Repo))) sameName.Add(hit);
                    else if (!authors.Add(hit.Repo.Split('/')[0])) sameAuthor.Add(hit);
                    else varied.Add(hit);
                }
                varied.AddRange(sameAuthor);
                varied.AddRange(sameName);
                return varied;
            }

            internal async Task<SearchBatch> Next(GameSearch catalog, IEnumerable<Game> installed,
                IEnumerable<SearchHit> current, CancellationToken ct)
            {
                var blocked = new HashSet<string>(history.SelectMany(line => line.Split('\t')), StringComparer.OrdinalIgnoreCase);
                foreach (var game in installed) blocked.Add(game.Repo);
                foreach (var hit in current) { blocked.Add(hit.Repo); blocked.Add(Link(hit)); }
                var fresh = new List<SearchHit>();
                var desktop = new List<SearchHit>();
                string warning = "";
                using (var budget = CancellationTokenSource.CreateLinkedTokenSource(ct))
                {
                    budget.CancelAfter(TimeSpan.FromSeconds(9));
                    try
                    {
                        for (int attempt = 0; attempt < 3 && fresh.Count < BatchSize; attempt++)
                        {
                            if (topics.Count == 0)
                                foreach (var topic in Topics.OrderBy(t => random.Next())) topics.Enqueue(topic);
                            var source = topics.Dequeue();
                            int page = random.Next(1, source.StartsWith("game language:") ? 11 : 4);
                            var results = await catalog.SearchPage("topic:" + source, page, budget.Token, discovery:true);
                            foreach (var hit in results.Hits)
                            {
                                if (blocked.Contains(hit.Repo)) continue;
                                Release offer;
                                bool known = catalog.TryOffer(hit.Repo, out offer);
                                if (!String.IsNullOrEmpty(hit.WebUrl) || offer != null)
                                {
                                    hit.Offer = offer;
                                    if (offer != null) hit.Tag = offer.Tag;
                                    Add(hit, blocked, fresh);
                                }
                                else if (!known && !hit.WebProject) desktop.Add(hit);
                            }
                        }
                        // Only probe a few desktop builds when web entries don't fill
                        // the page. An unverified repository never becomes a card.
                        if (fresh.Count < BatchSize && desktop.Count != 0)
                        {
                            using (var checks = CancellationTokenSource.CreateLinkedTokenSource(budget.Token))
                            {
                                checks.CancelAfter(2000);
                                foreach (var hit in desktop.Take(4))
                                {
                                    if (fresh.Count == BatchSize) break;
                                    if (blocked.Contains(hit.Repo)) continue;
                                    var offer = await catalog.Probe(hit.Repo, checks.Token);
                                    if (offer == null) continue;
                                    hit.Offer = offer;
                                    hit.Tag = offer.Tag;
                                    Add(hit, blocked, fresh);
                                }
                            }
                        }
                    }
                    catch (OperationCanceledException) { ct.ThrowIfCancellationRequested(); warning = "GitHub 查询超时"; }
                    catch (GameLibrary.ApiQuotaException) { warning = "GitHub 搜索次数已达上限"; }
                    catch (Exception e)
                    {
                        if (!(e is IOException || e is System.Net.Http.HttpRequestException ||
                            e is InvalidDataException || e is TimeoutException)) throw;
                        warning = "GitHub 暂时无法访问";
                    }
                }

                ct.ThrowIfCancellationRequested();
                var candidates = Mix(fresh, current);
                // Only unused GitHub hits may fill a sparse or rate-limited page.
                foreach (var hit in reserve) Add(hit, blocked, candidates);
                reserve.Clear();
                var result = new SearchBatch();
                if (candidates.Count >= BatchSize)
                {
                    result.Hits = candidates.Take(BatchSize).OrderBy(h => random.Next()).ToList();
                    if (fresh.Count < BatchSize)
                        result.Warning = (warning == "" ? "本次搜索结果不足" : warning) + "，已从之前搜索中补入未展示的游戏。";
                }
                else
                {
                    result.Warning = (warning == "" ? "还没找到十款新游戏" : warning) + "，已保留当前列表，请稍后重试。";
                }
                reserve.AddRange(candidates.Skip(result.Hits.Count).Take(ReserveSize));
                return result;
            }
        }
    }
}
