using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace PlayDock
{
    internal sealed partial class GameLibrary
    {
        private const StringComparison Paths = StringComparison.OrdinalIgnoreCase;
        private static readonly string Bundle = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Games", "EmojiRumble");
        private const string RootSetting = "install-root.txt";
        internal string BuiltinRoot { get { return Path.Combine(data, "PlayDock", "Games"); } }

        // Empty Root is the legacy library format. Existing installs must not follow
        // changes to the default, even if the new drive is currently unavailable.
        internal string RootFor(Game game)
        {
            return String.IsNullOrEmpty(game.Root) ? BuiltinRoot : game.Root;
        }

        internal string DefaultRoot
        {
            get
            {
                try
                {
                    var path = Path.Combine(LocalDirectory(Path.Combine(data, "PlayDock"), false, false), RootSetting);
                    if (!File.Exists(path)) return BuiltinRoot;
                    CheckKind(path, false);
                    if (new FileInfo(path).Length <= 4096)
                        return NormalizeRoot(File.ReadAllText(path), true);
                }
                catch (IOException) { }
                catch (InvalidDataException) { }
                catch (UnauthorizedAccessException) { }
                catch (ArgumentException) { }
                return BuiltinRoot;
            }
        }

        internal void SetDefaultRoot(string root)
        {
            var parent = LocalDirectory(Path.Combine(data, "PlayDock"), true, false);
            var setting = Path.Combine(parent, RootSetting);
            if (File.Exists(setting)) CheckKind(setting, false);
            if (root == null)
            {
                File.Delete(setting);
                return;
            }
            var value = LocalDirectory(root, true, true);
            var tmp = Path.Combine(parent, Guid.NewGuid().ToString("N") + ".tmp");
            try
            {
                using (var file = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                using (var writer = new StreamWriter(file, new UTF8Encoding(false)))
                    writer.Write(value);
                if (File.Exists(setting)) File.Replace(tmp, setting, null);
                else File.Move(tmp, setting);
            }
            finally { if (File.Exists(tmp)) File.Delete(tmp); }
        }

        private static bool Inside(string path, string parent)
        {
            return String.Equals(path, parent, Paths) || path.StartsWith(parent.TrimEnd('\\') + "\\", Paths);
        }

        private static bool InsideManagedGame(string path)
        {
            return Regex.IsMatch(path, @"\\(?:[a-z0-9-]+_[a-z0-9._-]+|[a-z0-9._-]+-[a-f0-9]{16})\\(?:\.tmp-)?[a-f0-9]{32}(?:\\|$)",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        }

        private static string NormalizeRoot(string value, bool installation)
        {
            string name = (value ?? "").Replace('/', '\\');
            if (!Regex.IsMatch(name, @"\A[a-zA-Z]:\\"))
                throw new InvalidDataException("请选择本机磁盘上的绝对路径。");
            if (name.Length > 3) name = name.TrimEnd('\\');
            if (name.Length < 3) throw new InvalidDataException("安装路径无效。");
            if (name.Length > 3)
                foreach (string component in name.Substring(3).Split('\\')) CheckName(component);
            string full = Path.GetFullPath(name);
            // Never let an installation become part of another game's movable tree.
            if (installation && (Inside(full, Bundle) || InsideManagedGame(full)))
                throw new InvalidDataException("安装位置不能在现有游戏目录内。请选择单独的上级目录。");
            return full;
        }

        private static string LocalDirectory(string value, bool create, bool installation)
        {
            var full = NormalizeRoot(value, installation);
            var path = Path.GetPathRoot(full);
            var type = new DriveInfo(path).DriveType;
            if (type != DriveType.Fixed && type != DriveType.Removable && type != DriveType.Ram)
                throw new IOException("请选择可用的本机磁盘。");
            CheckKind(path, true);
            if (full.Length > path.Length)
                foreach (string component in full.Substring(path.Length).Split('\\')) path = Subdir(path, component, create);
            return path;
        }

        // Transient capability, never serialized in library.json. Only the object
        // returned by a completed copy can request cleanup, once, after the UI saves.
        internal sealed class MoveProof
        {
            internal string Source, Target;
            internal readonly Dictionary<string, string> Files = new Dictionary<string, string>(StringComparer.Ordinal);
        }

        private static string[] Tree(string root, CancellationToken token)
        {
            var all = new List<string>();
            var dirs = new Queue<string>();
            dirs.Enqueue(root);
            while (dirs.Count != 0)
            {
                string parent = dirs.Dequeue();
                CheckKind(parent, true);
                foreach (var path in Directory.EnumerateFileSystemEntries(parent))
                {
                    token.ThrowIfCancellationRequested();
                    if (all.Count >= MaxEntries * 2) throw new InvalidDataException("游戏目录包含太多文件。");
                    CheckName(Path.GetFileName(path));
                    var relative = path.Substring(root.Length + 1);
                    var flags = File.GetAttributes(path);
                    if ((flags & FileAttributes.ReparsePoint) != 0) throw new InvalidDataException("为保护存档，不能迁移或卸载含有链接的游戏。");
                    if ((flags & FileAttributes.Directory) != 0)
                    {
                        if (InsideManagedGame("\\" + relative))
                            throw new InvalidDataException("该游戏内含其他安装目录，请先将它们分开。");
                        dirs.Enqueue(path);
                        relative += "\\";
                    }
                    all.Add(relative);
                }
            }
            return all.ToArray();
        }

        internal UninstallPlan PrepareUninstall(Game game)
        {
            return UninstallPlan.Prepare(this, game);
        }

        // Save the library between Prepare and Commit. No files are removed until
        // Commit. If saving fails, disposing the plan restores the original name.
        internal sealed class UninstallPlan : IDisposable
        {
            readonly string source, staged;
            readonly string[] entries;
            readonly List<SafeFileHandle> handles = new List<SafeFileHandle>();
            bool finished;

            private UninstallPlan(string folder)
            {
                source = folder;
                staged = Path.Combine(Path.GetDirectoryName(source), ".tmp-" + Guid.NewGuid().ToString("N"));
                entries = Tree(source, CancellationToken.None);
            }

            // Keep handles open without delete sharing. A new file substituted
            // under a previously checked name must never become a deletion target.
            [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
            static extern SafeFileHandle CreateFile(string path, uint access, FileShare share,
                IntPtr security, uint creation, uint flags, IntPtr template);

            [DllImport("kernel32.dll", SetLastError = true)]
            static extern bool SetFileInformationByHandle(SafeFileHandle handle, int kind, ref byte data, uint size);

            void Pin(string path, bool directory)
            {
                const uint Delete = 0x10000, Write = 0x40000000, OpenExisting = 3;
                const uint OpenReparsePoint = 0x00200000, BackupSemantics = 0x02000000;
                CheckKind(path, directory);
                var handle = CreateFile(path, directory ? Delete : Delete | Write,
                    directory ? FileShare.ReadWrite : FileShare.None, IntPtr.Zero, OpenExisting,
                    OpenReparsePoint | (directory ? BackupSemantics : 0), IntPtr.Zero);
                if (handle.IsInvalid)
                {
                    var error = new Win32Exception(Marshal.GetLastWin32Error());
                    handle.Dispose();
                    throw new IOException("游戏文件正被占用或不可删除。请先退出游戏并检查权限。", error);
                }
                handles.Add(handle);
                CheckKind(path, directory);
            }

            internal static UninstallPlan Prepare(GameLibrary library, Game game)
            {
                if (game == null || String.Equals(game.Folder, Bundle, Paths))
                    throw new InvalidDataException("无法卸载内置游戏。");
                var folder = library.CheckedFolder(game);
                if (Inside(folder, Bundle) || Inside(Bundle, folder))
                    throw new InvalidDataException("不能卸载内置游戏目录。");
                var plan = new UninstallPlan(folder);
                Directory.Move(folder, plan.staged);
                try
                {
                    LocalDirectory(plan.staged, false, false);
                    plan.Pin(plan.staged, true);
                    // Tree lists each parent before its descendants.
                    foreach (var name in plan.entries)
                        plan.Pin(ChildFile(plan.staged, name.TrimEnd('\\'), false), name.EndsWith("\\"));
                    plan.Verify();
                    return plan;
                }
                catch
                {
                    plan.Dispose();
                    throw;
                }
            }

            void Verify()
            {
                LocalDirectory(staged, false, false);
                if (!new HashSet<string>(entries, StringComparer.Ordinal).SetEquals(Tree(staged, CancellationToken.None)))
                    throw new IOException("游戏文件已更改。");
            }

            internal void Commit()
            {
                if (finished) throw new InvalidOperationException("该卸载操作已结束。");
                finished = true;
                try
                {
                    Verify();
                    byte remove = 1;
                    const int FileDispositionInfo = 4;
                    for (int i = handles.Count - 1; i >= 0; --i)
                    {
                        if (!SetFileInformationByHandle(handles[i], FileDispositionInfo, ref remove, 1))
                            throw new Win32Exception(Marshal.GetLastWin32Error());
                        handles[i].Dispose();
                    }
                }
                catch (Exception error)
                {
                    throw new IOException("已移出游戏库，未能清理全部文件。请核对 " + staged, error);
                }
                finally { CloseHandles(); }
            }

            void CloseHandles()
            {
                foreach (var handle in handles) handle.Dispose();
                handles.Clear();
            }

            public void Dispose()
            {
                if (finished) return;
                finished = true;
                CloseHandles();
                try
                {
                    LocalDirectory(staged, false, false);
                    Directory.Move(staged, source);
                }
                catch (Exception error)
                {
                    throw new IOException("无法还原安装目录，游戏文件保留在 " + staged, error);
                }
            }
        }

        internal Task<Game> CopyToRoot(Game game, string root, IProgress<double> progress, CancellationToken ct)
        {
            return Task.Run(() => MoveCopy(game, root ?? DefaultRoot, progress, ct), ct);
        }

        private Game MoveCopy(Game game, string root, IProgress<double> progress, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            bool bundled = String.Equals(game.Folder, Bundle, Paths);
            string source = EntryFolder(game, bundled);
            CheckedEntry(game, source, game.Entry);
            string normalized = NormalizeRoot(root, true);
            if (Inside(normalized, source) || (!bundled && String.Equals(normalized, RootFor(game), Paths)))
                throw new InvalidDataException("请选择其他安装目录。");
            string parent = RepoFolder(Library.ParseRepo(game.Repo), true, normalized);
            string build = Guid.NewGuid().ToString("N"), destination = Path.Combine(parent, build);
            if (Inside(destination, source) || Inside(source, destination)) throw new InvalidDataException("不允许嵌套游戏目录。");
            string stage = Path.Combine(parent, ".tmp-" + build);
            if (Directory.Exists(stage) || Directory.Exists(destination)) throw new IOException("目标目录已存在。");
            var files = Tree(source, ct);
            var proof = new MoveProof { Source = source, Target = destination };
            var next = new Game { Repo = game.Repo, Tag = game.Tag, Hash = game.Hash, Title = game.Title,
                Entry = game.Entry, Root = normalized, Folder = destination, PendingMove = bundled ? null : proof };
            Directory.CreateDirectory(stage);
            try
            {
                CheckKind(stage, true);
                if (progress != null) progress.Report(0);
                for (int i = 0; i < files.Length; ++i)
                {
                    ct.ThrowIfCancellationRequested();
                    string relative = files[i];
                    bool directory = relative.EndsWith("\\");
                    string name = relative.TrimEnd('\\');
                    string from = ChildFile(source, name, false), to = ChildFile(stage, name, false);
                    CheckKind(from, directory);
                    if (directory)
                    {
                        Directory.CreateDirectory(to);
                        CheckKind(to, true);
                        proof.Files.Add(relative, null);
                    }
                    else
                    {
                        // Windows file copy preserves timestamps and alternate streams.
                        using (var original = File.Open(from, FileMode.Open, FileAccess.Read, FileShare.Read))
                        using (var sha = SHA256.Create())
                        {
                            File.Copy(from, to, false);
                            string fingerprint = Convert.ToBase64String(sha.ComputeHash(original));
                            using (var copy = File.OpenRead(to))
                                if (Convert.ToBase64String(sha.ComputeHash(copy)) != fingerprint)
                                    throw new IOException("复制后文件校验不一致，已保留原游戏。");
                            proof.Files.Add(relative, fingerprint);
                        }
                    }
                    if (progress != null && i % Math.Max(1, files.Length / 100) == 0)
                        progress.Report(.99 * (i + 1) / files.Length);
                }
                ct.ThrowIfCancellationRequested();
                Directory.Move(stage, destination);
                LaunchPath(next);
                if (progress != null) progress.Report(1);
                return next;
            }
            finally
            {
                try { if (Directory.Exists(stage)) Directory.Delete(stage, true); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }

        private static bool Unchanged(string folder, MoveProof proof, bool original, List<FileStream> locks)
        {
            var files = Tree(folder, CancellationToken.None);
            if (files.Length != proof.Files.Count) return false;
            foreach (var name in files)
            {
                string fingerprint;
                if (!proof.Files.TryGetValue(name, out fingerprint)) return false;
                if (fingerprint == null) continue;
                string path = ChildFile(folder, name, false);
                CheckKind(path, false);
                // Keep both copies locked against writes throughout cleanup. A
                // running executable or locked/read-only save aborts it up front.
                var file = new FileStream(path, FileMode.Open, original ? FileAccess.ReadWrite : FileAccess.Read,
                    original ? FileShare.Delete : FileShare.Read, 1);
                locks.Add(file);
                using (var sha = SHA256.Create())
                    if (Convert.ToBase64String(sha.ComputeHash(file)) != fingerprint) return false;
            }
            return true;
        }

        internal bool TryRemoveOriginal(Game original, Game copy)
        {
            var proof = Interlocked.Exchange(ref copy.PendingMove, null);
            if (proof == null) return false;
            var locks = new List<FileStream>();
            try
            {
                var source = CheckedFolder(original);
                var target = CheckedFolder(copy);
                if (source != proof.Source || target != proof.Target || Inside(source, target) || Inside(target, source)
                    || !String.Equals(original.Repo, copy.Repo, Paths) || original.Entry != copy.Entry
                    || !Unchanged(target, proof, false, locks) || !Unchanged(source, proof, true, locks)) return false;
                // Delete only the exact checked entries. Never recursively remove
                // a user-selected root, a newly created file or an unknown subtree.
                foreach (var entry in proof.Files)
                {
                    if (entry.Value == null) continue;
                    string path = ChildFile(source, entry.Key, false);
                    CheckKind(path, false);
                    File.Delete(path);
                }
                foreach (var file in locks) file.Dispose();
                locks.Clear();
                foreach (var name in proof.Files.Where(pair => pair.Value == null).Select(pair => pair.Key).OrderByDescending(k => k.Length))
                {
                    string path = ChildFile(source, name.TrimEnd('\\'), false);
                    CheckKind(path, true);
                    Directory.Delete(path);
                }
                Directory.Delete(source);
                return true;
            }
            catch (IOException) { return false; }
            catch (InvalidDataException) { return false; }
            catch (UnauthorizedAccessException) { return false; }
            catch (ArgumentException) { return false; }
            finally { foreach (var file in locks) file.Dispose(); }
        }
    }
}
