// Compile together with Library.cs. No network, shell launch or installed games.
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

namespace PlayDock
{
    internal static class LibraryTests
    {
        private const string Repo = "Author/Game";
        private const string Download = "https://github.com/Author/Game/releases/download/v1/";
        private const string HashABC = "ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad";
        private static readonly byte[] Sample = Encoding.ASCII.GetBytes("abc");
        private static readonly CancellationToken None = CancellationToken.None;
        private static readonly Transport Mock = new Transport();
        private static GameLibrary library;
        private static int checks;

        private sealed class Transport : HttpMessageHandler
        {
            public readonly Queue<HttpResponseMessage> Responses = new Queue<HttpResponseMessage>();
            public readonly List<string> Requests = new List<string>();

            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            {
                ct.ThrowIfCancellationRequested();
                if (request.Method != HttpMethod.Get || request.Headers.UserAgent.Count == 0 || Responses.Count == 0)
                    throw new Exception("Unexpected HTTP request: " + request.RequestUri);
                Requests.Add(request.RequestUri.AbsoluteUri);
                return Task.FromResult(Responses.Dequeue());
            }

            public void Reply(byte[] bytes)
            {
                Responses.Enqueue(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) });
            }

            public void Redirect(string url)
            {
                var message = new HttpResponseMessage(HttpStatusCode.Redirect);
                message.Headers.Location = new Uri(url);
                Responses.Enqueue(message);
            }
        }

        private sealed class ProgressLog : IProgress<double>
        {
            public double Value;
            public CancellationTokenSource Cancel;
            public void Report(double progress)
            {
                Check(progress >= Value && progress <= 1, "progress stays monotone");
                Value = progress;
                if (Cancel != null && progress > 0) Cancel.Cancel();
            }
        }

        private static void Check(bool ok, string description)
        {
            if (!ok) throw new Exception("FAIL " + description);
            checks++;
        }

        private static void Reject(Action run, string description)
        {
            try { run(); }
            catch (Exception error)
            {
                if (error is InvalidDataException || error is ArgumentException || error is IOException
                    || error is OperationCanceledException || error is UriFormatException)
                {
                    checks++;
                    return;
                }
                throw;
            }
            throw new Exception("Accepted " + description);
        }

        private static string Digest(byte[] contents)
        {
            using (var sha = SHA256.Create())
                return "sha256:" + BitConverter.ToString(sha.ComputeHash(contents)).Replace("-", "").ToLowerInvariant();
        }

        private static Asset FileAsset(string name, byte[] contents)
        {
            return new Asset { Name = name, Size = contents.Length, Digest = Digest(contents), Url = Download + name };
        }

        private static byte[] Archive(int attributes, params string[] paths)
        {
            using (var data = new MemoryStream())
            {
                using (var zip = new ZipArchive(data, ZipArchiveMode.Create, true))
                {
                    foreach (string path in paths)
                    {
                        var entry = zip.CreateEntry(path);
                        entry.ExternalAttributes = attributes;
                        if (!path.EndsWith("/"))
                            using (var output = entry.Open()) output.Write(Sample, 0, Sample.Length);
                    }
                }
                return data.ToArray();
            }
        }

        private static Game Install(Release release, Asset asset, byte[] bytes)
        {
            Mock.Reply(bytes);
            var progress = new ProgressLog();
            var game = library.Install(release, asset, progress, None).GetAwaiter().GetResult();
            Check(progress.Value == 1, "installation complete");
            return game;
        }

        private static Release Metadata(byte[] zip)
        {
            foreach (string input in new[] { Repo, " " + Repo + ".git ", "github.com/Author/Game",
                "https://github.com/Author/Game.git/", "https://github.com/Author/Game/releases/tag/v1?test=1" })
                Check(Library.ParseRepo(input) == Repo, "parse " + input);
            foreach (string input in new[] { "", "owner", "a/..", "a/b/../c", "a/b\\c", "https://github.com.evil.org/a/b",
                "http://github.com/a/b", "https://evil@github.com/a/b", "a/%2f", "../bad" })
                Reject(() => Library.ParseRepo(input), input);
            Mock.Redirect("https://api.github.com.evil.org/metadata");
            Reject(() => library.Latest(Repo, None).GetAwaiter().GetResult(), "untrusted API redirect");
            var info = new {
                tag_name = "v1", html_url = "https://github.com/Author/Game/releases/tag/v1",
                assets = new object[] {
                    new { name="Game.zip", size=zip.Length, digest=Digest(zip), state="uploaded", browser_download_url=Download+"Game.zip" },
                    new { name="Game.EXE", size=3, state="uploaded", browser_download_url=Download+"Game.EXE" },
                    new { name="index.html", size=3, state="uploaded", browser_download_url=Download+"index.html" },
                    new { name="temp.exe", state="new" }, new { name="data.7z", state="uploaded" }
                }
            };
            Mock.Reply(Encoding.UTF8.GetBytes(new JavaScriptSerializer().Serialize(info)));
            var r = library.Latest(Repo, None).GetAwaiter().GetResult();
            Check(Mock.Requests[1] == "https://api.github.com/repos/Author/Game/releases/latest", "public release API");
            Check(r.Repo == Repo && r.Tag == "v1" && r.Page == info.html_url && r.Assets.Count == 3, "metadata");
            Check(r.Assets[1].Digest == "" && r.Assets[0].Digest == Digest(zip), "optional digest");
            return r;
        }

        private static void PublicPage()
        {
            var forbidden = new HttpResponseMessage(HttpStatusCode.Forbidden);
            forbidden.Headers.TryAddWithoutValidation("X-RateLimit-Remaining", "0");
            Mock.Responses.Enqueue(forbidden);
            string page = "https://github.com/Author/Game/releases/tag/v1";
            string list = "<li><a href=\"/Author/Game/releases/download/v1/Game.zip\">Download</a>"
                + "<span>sha256:" + HashABC + "</span><span>34.1 MB</span></li>"
                + "<li><a href=\"/Author/Game/releases/download/v1/Web.html\">Download</a><span>1 KiB</span></li>"
                + "<li><a href=\"/Author/Game/archive/refs/tags/v1.zip\">Source</a></li>";
            for (int i = 0; i < 2; i++)
            {
                int start = Mock.Requests.Count;
                Mock.Redirect(page);
                Mock.Reply(Encoding.UTF8.GetBytes(list));
                var r = library.Latest(Repo, None).GetAwaiter().GetResult();
                Check(Mock.Requests.Count == start + (i == 0 ? 3 : 2), "honor API cooldown");
                Check(r.Page == page && r.Tag == "v1" && r.Assets.Count == 2, "GitHub web attachments");
                Check(r.Assets[0].EstimatedSize && r.Assets[0].Digest == "sha256:" + HashABC
                    && r.Assets[0].Size == (long)(34.1 * 1048576), "web digest and rounded size");
                Check(r.Assets[1].EstimatedSize && r.Assets[1].Size == 1024 && r.Assets[1].Digest == "", "optional web digest");
                if (i == 0)
                    Check(Install(r, r.Assets[1], Sample).Hash == HashABC, "measure actual size during download");
            }
            Mock.Redirect("https://evil.org/Author/Game/releases/tag/v1");
            Reject(() => library.Latest(Repo, None).GetAwaiter().GetResult(), "cross-site release redirect");
        }

        private static void Tests(string testDir)
        {
            var zip = Archive(0, "中文/", "中文/game.exe", "中文/data.dat", "menu/index.html");
            var release = Metadata(zip);
            Mock.Redirect("https://release-assets.githubusercontent.com/path?sig=dummy");
            var game = Install(release, release.Assets[0], zip);
            Check(game.Hash == Digest(zip).Substring(7) && game.Entry == "", "archive hash and explicit entry selection");
            var entries = library.Entries(game);
            Check(entries.Length == 2 && Array.IndexOf(entries, @"中文\game.exe") >= 0, "nested entries");
            game.Entry = "中文/game.exe";
            Check(File.ReadAllText(library.LaunchPath(game)) == "abc", "resolve selected EXE");
            foreach (string name in new[] { "../test.exe", "C:/bad.exe", "中文/data.dat", "中文/game.exe:evil.exe",
                "menu/missing.html", "menu/../中文/game.exe", "", "中文/game.exe." })
            {
                game.Entry = name;
                Reject(() => library.LaunchPath(game), "forged entry " + name);
            }
            string original = game.Folder;
            game.Folder = testDir;
            Reject(() => library.Entries(game), "forged installation root");
            game.Folder = original;
            game.Repo = "Other/Game";
            Reject(() => library.Entries(game), "wrong author");
            game.Repo = Repo;
            var next = Install(release, release.Assets[1], Sample);
            Check(next.Hash == HashABC && next.Entry == "Game.EXE", "hash without digest");
            Check(next.Folder != original && library.Entries(game).Length == 2, "old build preserved");
            var web = Install(release, release.Assets[2], Sample);
            Check(web.Entry == "index.html" && library.LaunchPath(web) == Path.Combine(web.Folder, web.Entry), "HTML");
            foreach (string url in new[] { "http://github.com/bad", "https://evil.org/bad",
                "https://release-assets.githubusercontent.com.evil.org/a", "https://evil@github.com/test", "https://github.com:8443/test" })
            {
                Mock.Redirect(url);
                Reject(() => library.Install(release, release.Assets[1], null, None).GetAwaiter().GetResult(), url);
            }
            var bad = FileAsset("bad.exe", Sample);
            bad.Size = (1L << 30) + 1;
            Reject(() => library.Install(release, bad, null, None).GetAwaiter().GetResult(), "download size limit");
            bad.Size = 3;
            bad.Digest = "sha256:short";
            Reject(() => library.Install(release, bad, null, None).GetAwaiter().GetResult(), "invalid digest");
            bad.Digest = "sha256:" + new string('0', 64);
            Reject(() => Install(release, bad, Sample), "wrong digest");
            bad.Digest = "";
            Reject(() => Install(release, bad, new byte[2]), "truncated response");
            bad.Url = Download.Replace("/v1/", "/other/") + bad.Name;
            Reject(() => library.Install(release, bad, null, None).GetAwaiter().GetResult(), "wrong tag");
            bad.Url = "https://github.com/Other/Game/releases/download/v1/bad.exe";
            Reject(() => library.Install(release, bad, null, None).GetAwaiter().GetResult(), "cross-repository URL");
            foreach (string name in new[] { "../outside.exe", @"..\outside.exe", "a/../../outside.exe", "/evil.exe",
                "C:/evil.exe", @"\\server\share\evil.exe", "file:stream.exe", "NUL.exe", "a/COM1.txt",
                "trailing./file.exe", "a/.. /file.exe", "a//file.exe", "one.EXE", "a/\u202eexe.exe" })
            {
                var bytes = Archive(0, "one.exe", name);
                Reject(() => Install(release, FileAsset("bad.zip", bytes), bytes), "archive name " + name);
            }
            foreach (int attr in new[] { unchecked((int)0xa1ff0000), (int)FileAttributes.ReparsePoint })
            {
                var bytes = Archive(attr, "link.exe");
                Reject(() => Install(release, FileAsset("links.zip", bytes), bytes), "link");
            }
            var noGame = Archive(0, "readme.txt", "setup.bat");
            Reject(() => Install(release, FileAsset("data.zip", noGame), noGame), "no playable file");
            using (var cancel = new CancellationTokenSource())
            {
                Mock.Reply(zip);
                var sink = new ProgressLog { Cancel = cancel };
                Reject(() => library.Install(release, release.Assets[0], sink, cancel.Token).GetAwaiter().GetResult(), "cancel");
            }
            Check(Directory.GetDirectories(Path.GetDirectoryName(original)).Length == 3, "no extra or temporary builds");
            Check(Directory.GetFiles(testDir, "outside.exe", SearchOption.AllDirectories).Length == 0, "no escaped file");
            Check(File.ReadAllText(library.LaunchPath(next)) == "abc", "failed updates leave existing files intact");
            var other = new Release { Repo = "Other/Game", Tag = "v1" };
            var sameName = Install(other, bad, Sample);
            Check(Path.GetDirectoryName(sameName.Folder) != Path.GetDirectoryName(original), "same name, different authors");
            PublicPage();
            Check(Mock.Responses.Count == 0, "all simulated responses used");
        }

        public static int Main()
        {
            string work = Path.Combine(Path.GetTempPath(), "PlayDock-tests-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(work);
            try
            {
                using (var client = new HttpClient(Mock))
                {
                    library = new GameLibrary(work, client);
                    Tests(work);
                }
                Console.WriteLine("PlayDock library passed {0} checks.", checks);
                return 0;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine(ex);
                return 1;
            }
            finally { Directory.Delete(work, true); }
        }
    }
}
