using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

namespace PlayDock
{
    public class Game
    {
        public string Repo, Title, Tag, Folder, Entry, Hash, Root;
        internal GameLibrary.MoveProof PendingMove;
    }

    public class Asset
    {
        public string Name, Url, Digest;
        public long Size;
        public bool EstimatedSize;
    }

    public class Release
    {
        public string Repo, Tag, Page;
        public List<Asset> Assets = new List<Asset>();
    }

    public static class Library
    {
        internal static readonly GameLibrary Store = new GameLibrary(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            new HttpClient(new HttpClientHandler {
                AllowAutoRedirect = false, UseCookies = false, SslProtocols = SslProtocols.Tls12
            }));

        public static string ParseRepo(string raw)
        {
            string s = (raw ?? "").Trim();
            Match match = Regex.Match(s,
                @"\A(?:(?:https://)?(?:www\.)?github\.com/)?([A-Za-z0-9][A-Za-z0-9-]{0,38})/([A-Za-z0-9._-]{1,104})(?:/[^\\\s?#]*)?(?:[?#][^\s\\]*)?\z",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
            string name = match.Groups[2].Value;
            if (name.EndsWith(".git", StringComparison.OrdinalIgnoreCase))
                name = name.Substring(0, name.Length - 4);
            if (!match.Success || name.Length == 0 || name.Length > 100 || name == "." || name == ".."
                || match.Groups[1].Value.EndsWith("-") || s.Contains("/../") || s.Contains("/./")
                || s.EndsWith("/..") || s.EndsWith("/."))
                throw new ArgumentException("请输入 GitHub 仓库地址或 作者/仓库名。");
            return match.Groups[1].Value + "/" + name;
        }

        public static Task<Release> Latest(string repo, CancellationToken ct)
        {
            return Store.Latest(repo, ct);
        }

        public static Task<Game> Install(Release r, Asset asset, IProgress<double> progress, CancellationToken ct)
        {
            return Store.Install(r, asset, progress, ct);
        }

        public static string[] Entries(Game g) { return Store.Entries(g); }
        public static string LaunchPath(Game g) { return Store.LaunchPath(g); }
    }

    // Tests supply a private data directory and a simulated HTTP transport.
    internal sealed partial class GameLibrary
    {
        private const long MaxDownload = 1L << 30, MaxExpanded = 4L << 30;
        private const int MaxEntries = 20000, MaxJson = 2 << 20;
        private readonly string data;
        private readonly HttpClient http;
        private long apiPausedUntil, searchPausedUntil;
        private volatile Tuple<Func<string>, Action<string>> authorization;
        private readonly object quotaLock = new object();
        private int quotaEpoch;
        private enum Request { Api, Search, LatestPage, AssetList, Download }
        internal sealed class ApiQuotaException : IOException
        {
            public ApiQuotaException() : base("GitHub 请求次数已达上限，请稍后重试。") { }
        }
        internal sealed class NoReleaseException : IOException
        {
            public NoReleaseException() : base("找不到公开发行版。请核对仓库名，确认作者发布了正式版本。") { }
        }

        internal GameLibrary(string localData, HttpClient client)
        {
            if (String.IsNullOrEmpty(localData) || !Path.IsPathRooted(localData))
                throw new IOException("无法定位本地应用数据目录。");
            data = Path.GetFullPath(localData);
            http = client;
        }

        internal void SetAuthorization(Func<string> current, Action<string> invalidate)
        {
            // Keep only the providers. No cached credentials or default HTTP headers.
            authorization = current == null ? null : Tuple.Create(current, invalidate);
            ResetQuota();
        }

        internal void ResetQuota()
        {
            lock (quotaLock)
            {
                quotaEpoch++;
                Interlocked.Exchange(ref apiPausedUntil, 0);
                Interlocked.Exchange(ref searchPausedUntil, 0);
            }
        }

        private static bool PublicMetadata(Uri checkedUrl, Request kind)
        {
            if (kind == Request.Search) return checkedUrl.AbsolutePath == "/search/repositories";
            return kind == Request.Api && Regex.IsMatch(checkedUrl.AbsolutePath,
                @"\A/repos/[a-zA-Z0-9-]{1,39}/[a-zA-Z0-9_.-]{1,100}(/releases/latest)?\z");
        }

        private static Uri CheckUrl(Uri uri, bool api)
        {
            if (uri != null && uri.IsAbsoluteUri && uri.Scheme == Uri.UriSchemeHttps && uri.IsDefaultPort
                && uri.UserInfo == "" && uri.Fragment == "" && !uri.OriginalString.Contains("\\"))
            {
                string host = uri.Host;
                if (api ? host == "api.github.com" : host == "github.com" ||
                    host == "release-assets.githubusercontent.com" ||
                    host == "objects.githubusercontent.com" ||
                    host == "github-releases.githubusercontent.com")
                    return uri;
            }
            throw new InvalidDataException("拒绝非 GitHub 的链接或不安全的重定向。");
        }

        private static Uri RepoUrl(string url, string repo, string prefix)
        {
            Uri uri = CheckUrl(new Uri(url, UriKind.Absolute), false);
            if (uri.Host != "github.com" || !uri.AbsolutePath.StartsWith(
                "/" + repo + "/releases/" + prefix, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("发布链接与仓库不匹配，请核对仓库地址。");
            return uri;
        }

        private async Task<HttpResponseMessage> Get(Uri url, Request kind, CancellationToken ct)
        {
            bool api = kind == Request.Api || kind == Request.Search;
            bool guestRetry = false;
            int redirects = 0;
            while (redirects <= 6)
            {
                ct.ThrowIfCancellationRequested();
                using (var request = new HttpRequestMessage(HttpMethod.Get, CheckUrl(url, api)))
                {
                    int epoch = Volatile.Read(ref quotaEpoch);
                    request.Headers.UserAgent.ParseAdd("PlayDock/1.0.16");
                    request.Headers.Accept.ParseAdd(api ? "application/vnd.github+json"
                        : kind == Request.Download ? "application/octet-stream" : "text/html");
                    if (kind != Request.Download) request.Headers.AcceptEncoding.ParseAdd("gzip");
                    // CheckUrl has verified HTTPS, origin and port on THIS hop. No
                    // credentials may flow to github.com HTML, assets or the CDN.
                    var auth = authorization;
                    string bearer = null;
                    if (api && !guestRetry && auth != null && PublicMetadata(request.RequestUri, kind))
                    {
                        var value = auth.Item1();
                        if (!String.IsNullOrEmpty(value) && Regex.IsMatch(value, @"\A[A-Za-z0-9._~+/-]+=*\z"))
                        {
                            bearer = value;
                            request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", bearer);
                        }
                    }
                    var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct)
                        .ConfigureAwait(false);
                    int status = (int)response.StatusCode;
                    if (status == 200) return response;
                    if (kind == Request.LatestPage && status >= 300 && status < 400 && response.Headers.Location != null)
                        return response;
                    using (response)
                    {
                        if (status == 401 && bearer != null)
                        {
                            guestRetry = true;
                            if (auth.Item2 != null) auth.Item2(bearer);
                            continue;
                        }
                        if ((status == 301 || status == 302 || status == 303 || status == 307 || status == 308)
                            && response.Headers.Location != null)
                        {
                            url = new Uri(url, response.Headers.Location);
                            redirects++;
                            continue;
                        }
                        if (status == 404)
                        {
                            if (kind == Request.Download) throw new IOException("该附件已被删除，请重新检查更新。");
                            if (kind == Request.Api && !url.AbsolutePath.EndsWith("/releases/latest"))
                                throw new IOException("找不到该公开仓库，请核对地址。");
                            throw new NoReleaseException();
                        }
                        if (api && (status == 403 || status == 429))
                        {
                            IEnumerable<string> values;
                            long seconds;
                            var until = DateTime.UtcNow.AddMinutes(1);
                            if (response.Headers.TryGetValues("X-RateLimit-Reset", out values)
                                && Int64.TryParse(String.Join("", values), out seconds) && seconds > 0 && seconds < 4102444800L)
                                until = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddSeconds(seconds + 1);
                            // A late response from a previous account must not
                            // restore its cooldown after the user signs in.
                            lock (quotaLock)
                            {
                                if (quotaEpoch == epoch)
                                {
                                    if (kind == Request.Search) Interlocked.Exchange(ref searchPausedUntil, until.Ticks);
                                    else Interlocked.Exchange(ref apiPausedUntil, until.Ticks);
                                }
                            }
                            throw new ApiQuotaException();
                        }
                        if (status == 403 || status == 429) throw new IOException("GitHub 暂时拒绝访问或请求过多，请稍后重试。");
                        throw new IOException("GitHub 请求失败，HTTP " + status + "。");
                    }
                }
            }
            throw new IOException("GitHub 重定向次数过多。");
        }

        // Read through a hard limit even on chunked responses. The digest is
        // calculated over the original asset bytes, before opening the archive.
        private async Task<string> Fetch(Uri uri, Request kind, Stream target, long expected, IProgress<double> progress, CancellationToken ct)
        {
            bool metadata = kind != Request.Download;
            long limit = metadata ? MaxJson : expected > 0 ? expected : MaxDownload;
            using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                timeout.CancelAfter(TimeSpan.FromSeconds(metadata ? 30 : 1800));
                var token = timeout.Token;
                try
                {
                    using (var response = await Get(uri, kind, token).ConfigureAwait(false))
                    using (token.Register(response.Dispose))
                    using (var hash = SHA256.Create())
                    {
                        long? length = response.Content.Headers.ContentLength;
                        if (length.HasValue && (length.Value > limit || (expected > 0 && length.Value != expected)))
                            throw new InvalidDataException("服务器返回的文件大小异常。");
                        bool gzip = metadata && response.Content.Headers.ContentEncoding.Contains("gzip");
                        long estimate = Math.Max(1, length ?? (expected < 0 ? -expected : limit));
                        using (var raw = await response.Content.ReadAsStreamAsync().ConfigureAwait(false))
                        using (var decoded = gzip ? new GZipStream(raw, CompressionMode.Decompress, true) : null)
                        {
                            // Cap decoded metadata as well as its wire length. Game downloads
                            // are always checked against their untouched original bytes.
                            Stream input = decoded ?? raw;
                            byte[] buffer = new byte[81920];
                            long total = 0;
                            double last = 0;
                            int n;
                            while ((n = await input.ReadAsync(buffer, 0, buffer.Length, token).ConfigureAwait(false)) > 0)
                            {
                                total += n;
                                if (total > limit) throw new InvalidDataException("下载内容超出大小限制。");
                                hash.TransformBlock(buffer, 0, n, null, 0);
                                await target.WriteAsync(buffer, 0, n, token).ConfigureAwait(false);
                                double fraction = Math.Min(.8, .8 * total / estimate);
                                if (progress != null && fraction - last >= .002) progress.Report(last = fraction);
                            }
                            token.ThrowIfCancellationRequested();
                            if (total == 0 || (expected > 0 && total != expected) || (!gzip && length.HasValue && total != length.Value))
                                throw new InvalidDataException("下载内容不完整。");
                            hash.TransformFinalBlock(buffer, 0, 0);
                            return BitConverter.ToString(hash.Hash).Replace("-", "").ToLowerInvariant();
                        }
                    }
                }
                catch
                {
                    ct.ThrowIfCancellationRequested();
                    if (timeout.IsCancellationRequested) throw new TimeoutException("连接 GitHub 超时，请重试。");
                    throw;
                }
            }
        }

        internal async Task<T> RepositoryMetadata<T>(string path, bool search, CancellationToken ct)
        {
            if ((search ? Interlocked.Read(ref searchPausedUntil) : Interlocked.Read(ref apiPausedUntil)) > DateTime.UtcNow.Ticks)
                throw new ApiQuotaException();
            using (var output = new MemoryStream())
            {
                await Fetch(new Uri("https://api.github.com/" + path), search ? Request.Search : Request.Api,
                    output, 0, null, ct).ConfigureAwait(false);
                var json = new JavaScriptSerializer { MaxJsonLength = MaxJson, RecursionLimit = 32 };
                return json.Deserialize<T>(Encoding.UTF8.GetString(output.ToArray()));
            }
        }

        private sealed class ReleaseInfo
        {
            public string tag_name { get; set; }
            public string html_url { get; set; }
            public List<AssetInfo> assets { get; set; }
        }

        private sealed class AssetInfo
        {
            public string name { get; set; }
            public string state { get; set; }
            public string browser_download_url { get; set; }
            public string digest { get; set; }
            public long size { get; set; }
        }

        internal async Task<Release> Latest(string repo, CancellationToken ct)
        {
            repo = Library.ParseRepo(repo);
            if (Interlocked.Read(ref apiPausedUntil) < DateTime.UtcNow.Ticks)
            {
                try { return await LatestApi(repo, ct).ConfigureAwait(false); }
                catch (ApiQuotaException) { }
            }
            return await LatestPage(repo, ct).ConfigureAwait(false);
        }

        private async Task<Release> LatestApi(string repo, CancellationToken ct)
        {
            var info = await RepositoryMetadata<ReleaseInfo>("repos/" + repo + "/releases/latest", false, ct).ConfigureAwait(false);
            if (info == null || String.IsNullOrWhiteSpace(info.tag_name) || info.assets == null)
                throw new InvalidDataException("无法识别 GitHub 发布信息。");
            var release = new Release { Repo = repo, Tag = info.tag_name,
                Page = RepoUrl(info.html_url, repo, "tag/").AbsoluteUri };
            foreach (var file in info.assets)
            {
                if (file == null || file.state != "uploaded" || String.IsNullOrEmpty(file.name)) continue;
                if (!Playable(file.name) && !IsZip(file.name)) continue;
                CheckName(file.name);
                RepoUrl(file.browser_download_url, repo, "download/");
                release.Assets.Add(new Asset { Name = file.name, Url = file.browser_download_url,
                    Digest = file.digest ?? "", Size = file.size });
            }
            return release;
        }

        // On a shared public IP, the anonymous API quota can be exhausted.
        // Read the same public attachment list that GitHub shows in a browser.
        private async Task<Release> LatestPage(string repo, CancellationToken ct)
        {
            string prefix = "https://github.com/" + repo + "/releases/";
            Uri latest = new Uri(prefix + "latest");
            Uri page;
            using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                timeout.CancelAfter(TimeSpan.FromSeconds(30));
                using (var response = await Get(latest, Request.LatestPage, timeout.Token).ConfigureAwait(false))
                {
                    if (response.Headers.Location == null) throw new IOException("未能读取 GitHub 最新发布页。");
                    var next = new Uri(latest, response.Headers.Location);
                    if (String.Equals(next.AbsoluteUri.TrimEnd('/'), prefix.TrimEnd('/'), StringComparison.OrdinalIgnoreCase))
                        throw new NoReleaseException();
                    page = RepoUrl(next.AbsoluteUri, repo, "tag/");
                }
            }
            string escapedTag = page.AbsolutePath.Substring(("/" + repo + "/releases/tag/").Length);
            if (escapedTag == "") throw new InvalidDataException("无法识别版本号。");
            var release = new Release { Repo = repo, Tag = Uri.UnescapeDataString(escapedTag), Page = page.AbsoluteUri };
            using (var output = new MemoryStream())
            {
                await Fetch(new Uri(prefix + "expanded_assets/" + escapedTag), Request.AssetList, output, 0, null, ct)
                    .ConfigureAwait(false);
                string html = Encoding.UTF8.GetString(output.ToArray());
                foreach (var row in html.Split(new[] { "</li>" }, StringSplitOptions.RemoveEmptyEntries))
                {
                    var link = Regex.Match(row, @"href=""(/[^""\s]+/releases/download/[^""\s]+)""");
                    if (!link.Success) continue;
                    var url = RepoUrl("https://github.com" + WebUtility.HtmlDecode(link.Groups[1].Value), repo, "download/");
                    string file = Uri.UnescapeDataString(url.Segments[url.Segments.Length - 1]);
                    if (!Playable(file) && !IsZip(file)) continue;
                    CheckName(file);
                    var digest = Regex.Match(row, @">(sha256:[a-fA-F0-9]{64})<");
                    if (!digest.Success && row.Contains("sha256:")) throw new InvalidDataException("GitHub 网页校验值无效。");
                    var size = Regex.Match(row, @">([\d.]+)\s*([KMG]i?B|Bytes|B)<");
                    double value;
                    long bytes = 0;
                    if (size.Success && Double.TryParse(size.Groups[1].Value, NumberStyles.AllowDecimalPoint,
                        CultureInfo.InvariantCulture, out value))
                    {
                        char unit = size.Groups[2].Value[0];
                        bytes = (long)(value * (unit == 'G' ? 1L << 30 : unit == 'M' ? 1L << 20 : unit == 'K' ? 1024 : 1));
                    }
                    release.Assets.Add(new Asset { Name = file, Url = url.AbsoluteUri, Digest = digest.Groups[1].Value,
                        EstimatedSize = true, Size = bytes });
                }
            }
            return release;
        }

        private static bool IsZip(string name) { return name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase); }

        private static bool Playable(string path)
        {
            string ext = Path.GetExtension(path).ToLowerInvariant();
            return ext == ".exe" || ext == ".html" || ext == ".htm";
        }

        private static void CheckName(string name)
        {
            if (String.IsNullOrEmpty(name) || name.Length > 255 || name.EndsWith(".") || name.EndsWith(" ")
                || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0
                || Regex.IsMatch(name, @"\A(?:CON|PRN|AUX|NUL|CONIN\$|CONOUT\$|CLOCK\$|(?:COM|LPT)[0-9¹²³]) *(?:\.|\z)|[\u202a-\u202e\u2066-\u2069]",
                    RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
                throw new InvalidDataException("附件包含不安全的 Windows 文件名。");
        }

        // Check each existing component before using it as a parent. Never
        // follow a junction or symlink, including in a previously saved game.
        private static void CheckKind(string path, bool directory)
        {
            var attrs = File.GetAttributes(path);
            if ((attrs & FileAttributes.ReparsePoint) != 0 || ((attrs & FileAttributes.Directory) != 0) != directory)
                throw new InvalidDataException("检测到链接或路径类型不匹配，请检查安装目录。");
        }

        private static string Subdir(string parent, string part, bool create)
        {
            CheckName(part);
            string path = Path.Combine(parent, part);
            if (create && !Directory.Exists(path)) Directory.CreateDirectory(path);
            CheckKind(path, true);
            return path;
        }

        private string RepoFolder(string repo, bool create, string installRoot)
        {
            var games = LocalDirectory(installRoot, create, true);
            string key = repo.Replace('/', '_');
            if (key.Length > 50 || key.EndsWith("."))
            {
                using (var sha = SHA256.Create())
                {
                    var hash = sha.ComputeHash(Encoding.UTF8.GetBytes(repo.ToLowerInvariant()));
                    key = key.Substring(0, Math.Min(key.Length, 32)) + "-" + BitConverter.ToString(hash, 0, 8).Replace("-", "");
                }
            }
            return Subdir(games, key, create);
        }

        private static string ChildFile(string root, string relative, bool createDirs)
        {
            if (String.IsNullOrEmpty(relative) || Path.IsPathRooted(relative))
                throw new InvalidDataException("文件必须位于安装目录内。");
            string[] parts = relative.Split('/', '\\');
            if (parts.Length > 32) throw new InvalidDataException("文件目录层级过深。");
            string parent = root;
            for (int i = 0; i < parts.Length - 1; i++)
                parent = Subdir(parent, parts[i], createDirs);
            CheckName(parts[parts.Length - 1]);
            var path = Path.GetFullPath(Path.Combine(parent, parts[parts.Length - 1]));
            if (!path.StartsWith(root + "\\", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("文件路径超出安装目录。");
            return path;
        }

        private static void Extract(string archive, string folder, IProgress<double> progress, CancellationToken ct)
        {
            using (var input = File.OpenRead(archive))
            using (var zip = new ZipArchive(input, ZipArchiveMode.Read))
            {
                if (zip.Entries.Count > MaxEntries) throw new InvalidDataException("压缩包超过 2 万个条目。");
                byte[] buffer = new byte[81920];
                long remaining = MaxExpanded;
                var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                int index = 0;
                foreach (var entry in zip.Entries)
                {
                    ct.ThrowIfCancellationRequested();
                    int type = (entry.ExternalAttributes >> 16) & 0xf000;
                    if ((type != 0 && type != 0x4000 && type != 0x8000)
                        || (entry.ExternalAttributes & (int)FileAttributes.ReparsePoint) != 0)
                        throw new InvalidDataException("压缩包包含链接或特殊文件。");
                    string name = entry.FullName.Replace('/', '\\');
                    bool dir = name.EndsWith("\\");
                    if (dir) name = name.Substring(0, name.Length - 1);
                    if (!names.Add(name)) throw new InvalidDataException("压缩包包含重复路径。");
                    var target = ChildFile(folder, name, true);
                    if (entry.Length < 0 || entry.Length > remaining || (dir && entry.Length != 0))
                        throw new InvalidDataException("压缩包内容异常或解压后超过 4 GiB。");
                    remaining -= entry.Length;
                    if (dir)
                    {
                        Directory.CreateDirectory(target);
                        CheckKind(target, true);
                    }
                    else
                    {
                        using (var source = entry.Open())
                        using (var dest = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                        {
                            long left = entry.Length;
                            int n;
                            while ((n = source.Read(buffer, 0, buffer.Length)) > 0)
                            {
                                ct.ThrowIfCancellationRequested();
                                if (n > left) throw new InvalidDataException("解压数据超出声明的大小。");
                                dest.Write(buffer, 0, n);
                                left -= n;
                            }
                            if (left != 0) throw new InvalidDataException("压缩包中的文件不完整。");
                        }
                    }
                    index++;
                    if (progress != null && index % Math.Max(1, zip.Entries.Count / 100) == 0)
                        progress.Report(.8 + .19 * index / zip.Entries.Count);
                }
            }
        }

        internal Task<Game> Install(Release release, Asset asset, IProgress<double> progress, CancellationToken ct)
        {
            return Install(release, asset, progress, ct, DefaultRoot);
        }

        internal async Task<Game> Install(Release release, Asset asset, IProgress<double> progress, CancellationToken ct, string installRoot)
        {
            ct.ThrowIfCancellationRequested();
            string repo = Library.ParseRepo(release.Repo);
            string tag = release.Tag, name = asset.Name, digest = asset.Digest ?? "";
            long size = asset.Size;
            CheckName(name);
            if (!Playable(name) && !IsZip(name)) throw new InvalidDataException("仅支持 ZIP、EXE 和 HTML 附件。");
            if (size < 0 || (size == 0 && !asset.EstimatedSize) || size > MaxDownload)
                throw new InvalidDataException("附件为空或超过 1 GiB。");
            if (asset.EstimatedSize) size = -Math.Max(1, size);
            if (digest.Length != 0 && !Regex.IsMatch(digest, @"\Asha256:[0-9a-f]{64}\z", RegexOptions.IgnoreCase))
                throw new InvalidDataException("无法识别 GitHub 提供的校验值。");
            Uri url = RepoUrl(asset.Url, repo, "download/");
            string suffix = url.AbsolutePath.Substring(("/" + repo + "/releases/download/").Length);
            if (String.IsNullOrEmpty(tag) || Uri.UnescapeDataString(suffix) != tag + "/" + name)
                throw new InvalidDataException("版本或附件名称与下载链接不符。");
            string root = RepoFolder(repo, true, installRoot ?? DefaultRoot);
            string build = Guid.NewGuid().ToString("N");
            string destination = Path.Combine(root, build);
            string stage = Path.Combine(root, ".tmp-" + build);
            if (Directory.Exists(stage) || Directory.Exists(destination))
                throw new IOException("安装目录已存在，请重新尝试。");
            Directory.CreateDirectory(stage);
            CheckKind(stage, true);
            try
            {
                string archive = Path.Combine(stage, "download");
                string hash;
                if (progress != null) progress.Report(0);
                using (var output = new FileStream(archive, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, true))
                    hash = await Fetch(url, Request.Download, output, size, progress, ct).ConfigureAwait(false);
                if (digest.Length != 0 && !String.Equals(digest, "sha256:" + hash, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("SHA-256 校验失败，已丢弃本次下载。");
                ct.ThrowIfCancellationRequested();
                string folder = Subdir(stage, "game", true);
                if (IsZip(name))
                    Extract(archive, folder, progress, ct);
                else
                    File.Move(archive, Path.Combine(folder, name));
                string[] entries = ListEntries(folder, ct);
                if (entries.Length == 0) throw new InvalidDataException("附件中没有可启动的 EXE 或 HTML 文件。");
                ct.ThrowIfCancellationRequested();
                // Publish in one same-volume move. No writes touch an older build.
                Directory.Move(folder, destination);
                if (progress != null) progress.Report(1);
                return new Game { Repo = repo, Title = repo.Split('/')[1], Tag = tag, Hash = hash,
                    Root = Path.GetDirectoryName(root), Folder = destination, Entry = entries.Length == 1 ? entries[0] : "" };
            }
            finally
            {
                try { Directory.Delete(stage, true); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }

        internal string CheckedFolder(Game g)
        {
            string root = RepoFolder(Library.ParseRepo(g.Repo), false, RootFor(g));
            string build = Path.GetFileName(g.Folder);
            if (String.IsNullOrEmpty(build) || !Regex.IsMatch(build, @"\A[0-9a-f]{32}\z")
                || !String.Equals(g.Folder, Path.Combine(root, build), StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("安装目录不属于此仓库。");
            return Subdir(root, build, false);
        }

        private static string[] ListEntries(string root, CancellationToken ct)
        {
            var pending = new Stack<string>();
            var files = new List<string>();
            pending.Push(root);
            int count = 0;
            while (pending.Count > 0)
            {
                ct.ThrowIfCancellationRequested();
                var folder = pending.Pop();
                CheckKind(folder, true);
                foreach (var file in Directory.EnumerateFileSystemEntries(folder))
                {
                    if (++count > MaxEntries * 2) throw new InvalidDataException("安装目录包含太多文件。");
                    var attrs = File.GetAttributes(file);
                    if ((attrs & FileAttributes.ReparsePoint) != 0)
                        throw new InvalidDataException("安装目录中包含链接。");
                    if ((attrs & FileAttributes.Directory) != 0)
                        pending.Push(file);
                    else if (Playable(file))
                        files.Add(file.Substring(root.Length + 1));
                }
            }
            files.Sort(StringComparer.OrdinalIgnoreCase);
            return files.ToArray();
        }

        internal string EntryFolder(Game game, bool bundled)
        {
            if (!bundled) return CheckedFolder(game);
            if (!String.Equals(game.Folder, Bundle, Paths) || !String.Equals(game.Repo, "QiYe0426/EmojiRumble", Paths))
                throw new InvalidDataException("内置游戏目录不正确，请重新解压完整的 PlayDock。");
            return LocalDirectory(Bundle, false, false);
        }

        internal string[] Entries(Game game, bool bundled = false)
        {
            return ListEntries(EntryFolder(game, bundled), CancellationToken.None);
        }

        private static string CheckedEntry(Game game, string folder, string entry)
        {
            string path = ChildFile(folder, entry, false);
            if (!Playable(path)) throw new InvalidDataException("请选择游戏的 EXE 或 HTML 文件。");
            if (String.Equals(game.Repo, "QiYe0426/EmojiRumble", Paths) && String.Equals(Path.GetFileName(path), "角色数据.html", Paths))
                throw new InvalidDataException("角色数据是说明文档，请选择游戏主程序或 EmojiRumble.html。");
            CheckKind(path, false);
            return path;
        }

        // A picker may navigate outside the game. Persist only a validated path
        // relative to this installation so the entry follows subsequent moves.
        internal string RelativeEntry(Game game, string file, bool bundled = false)
        {
            var root = EntryFolder(game, bundled);
            if (String.IsNullOrEmpty(file) || !file.StartsWith(root + "\\", Paths))
                throw new InvalidDataException("请选择当前游戏安装目录内的启动文件。");
            string relative = file.Substring(root.Length + 1);
            CheckedEntry(game, root, relative);
            return relative;
        }

        internal string LaunchPath(Game game, bool bundled = false)
        {
            return CheckedEntry(game, EntryFolder(game, bundled), game.Entry);
        }
    }
}
