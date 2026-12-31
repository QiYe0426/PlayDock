using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

namespace PlayDock
{
    internal static class LocationTests
    {
        private sealed class Fixture : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                    { Content = new ByteArrayContent(Encoding.UTF8.GetBytes("abc")) });
            }
        }

        private sealed class Interrupt : IProgress<double>
        {
            public readonly CancellationTokenSource Cancellation = new CancellationTokenSource();
            public void Report(double value) { if (value > 0) Cancellation.Cancel(); }
        }

        private static int checks;
        private static readonly CancellationToken None = CancellationToken.None;
        private static readonly Release Sample = new Release { Repo = "A/Demo", Tag = "v1" };
        private static readonly Asset FileInfo = new Asset { Name = "Play.html", Size = 3,
            Url = "https://github.com/A/Demo/releases/download/v1/Play.html" };

        [System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
        [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.U1)]
        private static extern bool CreateSymbolicLink(string link, string target, int flags);

        private static void Check(bool ok, string description)
        {
            if (!ok) throw new Exception("FAIL " + description);
            ++checks;
        }

        private static void Reject(Action run, string description)
        {
            try { run(); }
            catch (InvalidDataException) { ++checks; return; }
            catch (IOException) { ++checks; return; }
            catch (OperationCanceledException) { ++checks; return; }
            throw new Exception("Accepted " + description);
        }

        private static void Test(string work, HttpClient client)
        {
            var store = new GameLibrary(work, client);
            var standard = Path.Combine(work, "PlayDock", "Games");
            var first = Path.Combine(work, "游戏 仓库");
            var second = Path.Combine(work, "另一目录");
            Check(store.BuiltinRoot == standard && store.DefaultRoot == standard, "default location");
            Game old = store.Install(Sample, FileInfo, null, None).GetAwaiter().GetResult();
            old.Root = null;
            store.SetDefaultRoot(first + "\\");
            store = new GameLibrary(work, client);
            Check(store.DefaultRoot == first && Directory.Exists(first), "persistent root");
            Check(store.RootFor(old) == standard && File.Exists(store.LaunchPath(old)), "legacy install");
            Game one = store.Install(Sample, FileInfo, null, None).GetAwaiter().GetResult();
            Game two = store.Install(Sample, FileInfo, null, None, second).GetAwaiter().GetResult();
            var prior = store.LaunchPath(one);
            File.Move(prior, Path.Combine(one.Folder, "missing.dat"));
            Reject(() => store.LaunchPath(one), "missing old entry");
            var alternate = Path.Combine(Directory.CreateDirectory(Path.Combine(one.Folder, "bin")).FullName, "Play.exe");
            File.WriteAllText(alternate, "entry");
            Reject(() => store.RelativeEntry(one, store.LaunchPath(two)), "different installation");
            Reject(() => store.RelativeEntry(one, Path.Combine(one.Folder, "missing.dat")), "non-executable");
            Reject(() => store.RelativeEntry(one, prior), "missing new entry");
            Reject(() => store.RelativeEntry(one, Path.Combine(one.Folder, "bin", "..", "bin", "Play.exe")), "relative escape");
            Reject(() => store.RelativeEntry(one, "Play.exe"), "relative picker result");
            one.Entry = store.RelativeEntry(one, alternate);
            Check(one.Entry == @"bin\Play.exe" && store.LaunchPath(one) == alternate, "repair stale entry");
            var replacement = store.CopyToRoot(one, second, null, None).GetAwaiter().GetResult();
            Check(store.LaunchPath(replacement) == Path.Combine(replacement.Folder, "bin", "Play.exe"), "relative entry after move");
            using (var plan = store.PrepareUninstall(replacement)) plan.Commit();
            Check(store.RootFor(one) == first && store.RootFor(two) == second, "new and overridden installs");
            Check(store.DefaultRoot == first && File.Exists(store.LaunchPath(two)), "override independent");
            foreach (var path in new [] { "", "relative", @"C:relative", @"\\test\share", @"\\?\C:\test",
                @"\\.\C:\test", Path.Combine(work,"NUL"), Path.Combine(work,"path:stream"),
                Path.Combine(work, "..", "outside"), one.Folder, Path.Combine(one.Folder, "child") })
                Reject(() => store.SetDefaultRoot(path), path);
            Check(store.DefaultRoot == first, "invalid defaults unchanged");
            store.SetDefaultRoot(second);
            store.SetDefaultRoot(null);
            Check(store.DefaultRoot == standard && File.Exists(store.LaunchPath(one)), "restore default");
            var save = Directory.CreateDirectory(Path.Combine(old.Folder, "存档")).FullName;
            Directory.CreateDirectory(Path.Combine(save, "empty"));
            var slot = Path.Combine(save, "1.dat");
            File.WriteAllText(slot, "save");
            var move = new Func<Game, string, Game>((game, root) =>
                store.CopyToRoot(game, root, null, None).GetAwaiter().GetResult());
            Reject(() => move(old, standard), "no-op");
            Reject(() => move(old, save), "nested target");
            Reject(() => move(old, Path.Combine(old.Folder, "child")), "child target");
            var spoof = new Game { Repo = old.Repo, Entry = old.Entry, Folder = old.Folder, Root = first };
            Reject(() => move(spoof, second), "mismatched root");
            var nested = Directory.CreateDirectory(Path.Combine(save, "A_SecondGame", Guid.NewGuid().ToString("N")));
            Reject(() => move(old, first), "nested installation");
            nested.Delete();
            nested.Parent.Delete();
            var collision = Path.Combine(first, "conflict");
            File.WriteAllText(collision, "preserve");
            Reject(() => move(old, collision), "file as target directory");
            Check(File.ReadAllText(collision) == "preserve", "untouched target file");
            var cancel = new Interrupt();
            Reject(() => store.CopyToRoot(old, second, cancel, cancel.Cancellation.Token).GetAwaiter().GetResult(), "cancel");
            Check(Directory.GetDirectories(Path.GetDirectoryName(two.Folder)).Length == 1, "no temporary folders");
            var copy = move(old, second);
            Check(File.Exists(store.LaunchPath(old)) && File.Exists(store.LaunchPath(copy)), "copy before commit");
            Check(File.ReadAllText(Path.Combine(copy.Folder, "存档", "1.dat")) == "save" &&
                Directory.Exists(Path.Combine(copy.Folder, "存档", "empty")), "saves and empty folders");
            var json = new JavaScriptSerializer();
            var saved = json.Deserialize<Game>(json.Serialize(copy));
            Check(saved.Root == second && saved.PendingMove == null && File.Exists(store.LaunchPath(saved)), "persisted root only");
            Check(!store.TryRemoveOriginal(old, saved), "no cleanup from reconstructed game");
            File.WriteAllText(slot, "edit");
            Check(!store.TryRemoveOriginal(old, copy) && File.ReadAllText(slot) == "edit", "changed source save");
            copy = move(old, first);
            File.WriteAllText(Path.Combine(copy.Folder, copy.Entry), "def");
            Check(!store.TryRemoveOriginal(old, copy) && File.Exists(slot), "changed target");
            copy = move(old, second);
            using (File.Open(slot, FileMode.Open, FileAccess.Read, FileShare.None))
                Check(!store.TryRemoveOriginal(old, copy) && File.Exists(slot), "locked source");
            Check(File.Exists(store.LaunchPath(old)), "cleanup must not begin if any file is locked");
            copy = move(old, second);
            File.WriteAllText(Path.Combine(save, "new.dat"), "new");
            Check(!store.TryRemoveOriginal(old, copy) && File.Exists(slot), "file added after copy");
            copy = move(old, second);
            Check(store.TryRemoveOriginal(old, copy) && !Directory.Exists(old.Folder) &&
                File.Exists(store.LaunchPath(copy)) && File.Exists(store.LaunchPath(two)), "managed removal only");
            Check(!store.TryRemoveOriginal(old, copy), "cleanup one-shot");
            UninstallTest(store, second);
            BundleTest(store, move, first);
        }

        private static void UninstallTest(GameLibrary store, string root)
        {
            var previous = store.Install(Sample, FileInfo, null, None, root).GetAwaiter().GetResult();
            var game = store.Install(Sample, FileInfo, null, None, root).GetAwaiter().GetResult();
            string parent = Path.GetDirectoryName(game.Folder), entry = store.LaunchPath(game);
            var saves = Directory.CreateDirectory(Path.Combine(game.Folder, "存档"));
            var save = Path.Combine(saves.FullName, "一.dat");
            Directory.CreateDirectory(Path.Combine(saves.FullName, "empty"));
            File.WriteAllText(save, "preserve");
            var fake = new Game { Repo = game.Repo, Root = root, Folder = parent, Entry = game.Entry };
            Reject(() => store.PrepareUninstall(fake), "repository root");
            fake.Folder = Path.Combine(parent, "..", "A_Demo", Path.GetFileName(game.Folder));
            Reject(() => store.PrepareUninstall(fake), "traversal");
            fake.Folder = game.Folder;
            fake.Root = store.BuiltinRoot;
            Reject(() => store.PrepareUninstall(fake), "mismatched root");
            // Creating links can require Developer Mode or a specific privilege.
            var link = Path.Combine(saves.FullName, "linked.html");
            if (CreateSymbolicLink(link, store.LaunchPath(previous), 2))
            {
                try
                {
                    Check((File.GetAttributes(link) & FileAttributes.ReparsePoint) != 0, "fixture is a symbolic link");
                    Reject(() => store.RelativeEntry(game, link), "picker link into another installation");
                    Reject(() => { using (store.PrepareUninstall(game)) { } }, "link into a different installation");
                }
                finally { File.Delete(link); }
            }
            var nested = Directory.CreateDirectory(Path.Combine(saves.FullName, "A_Other", Guid.NewGuid().ToString("N")));
            Reject(() => store.PrepareUninstall(game), "nested game");
            nested.Delete();
            nested.Parent.Delete();
            using (File.Open(save, FileMode.Open, FileAccess.Read, FileShare.None))
                Reject(() => store.PrepareUninstall(game), "in-use save");
            using (File.Open(entry, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete))
                Reject(() => store.PrepareUninstall(game), "entry still open with delete sharing");
            File.SetAttributes(save, FileAttributes.ReadOnly);
            try { Reject(() => store.PrepareUninstall(game), "read-only save"); }
            finally { File.SetAttributes(save, FileAttributes.Normal); }
            Check(File.Exists(entry) && File.ReadAllText(save) == "preserve", "preflight leaves every file intact");
            using (var rollback = store.PrepareUninstall(game))
                Check(!Directory.Exists(game.Folder) && File.Exists(store.LaunchPath(previous)), "isolate only selected folder");
            Check(File.Exists(entry) && File.ReadAllText(save) == "preserve", "failed manifest save restores tree");
            string replacement = Path.Combine(game.Folder, "new.dat");
            using (var removal = store.PrepareUninstall(game))
            {
                string stagedEntry = Path.Combine(Directory.GetDirectories(parent, ".tmp-*")[0], game.Entry);
                Reject(() => File.Move(stagedEntry, stagedEntry + ".old"), "file substitution while saving");
                Directory.CreateDirectory(game.Folder);
                File.WriteAllText(replacement, "untouched");
                removal.Commit();
            }
            Check(File.ReadAllText(replacement) == "untouched", "a new folder at the old name must never be removed");
            File.Delete(replacement);
            Directory.Delete(game.Folder);
            Check(!Directory.Exists(game.Folder) && File.Exists(store.LaunchPath(previous)) &&
                Directory.GetDirectories(parent, ".tmp-*").Length == 0, "commit preserves earlier versions");
            using (var removal = store.PrepareUninstall(previous))
            {
                var staged = Directory.GetDirectories(parent, ".tmp-*")[0];
                var newFile = Path.Combine(staged, "unexpected.dat");
                File.WriteAllText(newFile, "new");
                bool reported = false;
                try { removal.Commit(); }
                catch (IOException ex) { reported = ex.Message.Contains(staged); }
                Check(reported && File.ReadAllText(newFile) == "new" && File.Exists(Path.Combine(staged, previous.Entry)),
                    "changed quarantine is retained and reported");
            }
            Check(!Directory.Exists(previous.Folder), "commit failure does not undo a saved manifest");
        }

        private static void BundleTest(GameLibrary store, Func<Game,string,Game> move, string root)
        {
            var bundle = new Game { Repo = "QiYe0426/EmojiRumble", Entry = "疯狂 emoji 乱斗.exe",
                Folder = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Games", "EmojiRumble") };
            // This test executable runs inside a fresh isolated qa build directory.
            if (Directory.Exists(bundle.Folder)) throw new InvalidOperationException("Use an empty QA directory for LocationTests.");
            if (AppDomain.CurrentDomain.BaseDirectory.IndexOf(@"\qa\", StringComparison.OrdinalIgnoreCase) < 0)
                throw new InvalidOperationException("LocationTests must run under qa.");
            Directory.CreateDirectory(bundle.Folder);
            var entry = Path.Combine(bundle.Folder, bundle.Entry);
            var archive = Path.ChangeExtension(entry, ".pck");
            var guide = Path.Combine(bundle.Folder, "角色数据.html");
            var alternate = Path.Combine(bundle.Folder, "EmojiRumble.html");
            try
            {
                File.WriteAllText(entry, "exe");
                File.WriteAllText(archive, "pck");
                Reject(() => store.PrepareUninstall(bundle), "bundled game");
                var copy = move(bundle, root);
                Check(File.Exists(Path.ChangeExtension(store.LaunchPath(copy), ".pck")), "bundle assets");
                Check(!store.TryRemoveOriginal(bundle, copy) && File.Exists(entry), "never remove bundled files");
                File.WriteAllText(guide, "guide");
                File.WriteAllText(alternate, "game");
                Reject(() => store.RelativeEntry(bundle, guide, true), "bundle guide");
                Reject(() => store.RelativeEntry(bundle, store.LaunchPath(copy), true), "bundle outside game");
                bundle.Entry = store.RelativeEntry(bundle, alternate, true);
                Check(store.LaunchPath(bundle, true) == alternate, "bundle custom entry");
                copy = move(bundle, root);
                Check(Path.GetFileName(store.LaunchPath(copy)) == "EmojiRumble.html", "move custom bundle entry");
                bundle.Repo = "Fake/Repo";
                Reject(() => move(bundle, root), "forged bundle");
            }
            finally
            {
                File.Delete(entry);
                File.Delete(archive);
                File.Delete(guide);
                File.Delete(alternate);
                Directory.Delete(bundle.Folder);
            }
        }

        public static int Main()
        {
            if (AppDomain.CurrentDomain.BaseDirectory.IndexOf(@"\qa\", StringComparison.OrdinalIgnoreCase) < 0)
                throw new InvalidOperationException("LocationTests must run under qa.");
            string work = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "locations-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(work);
            try
            {
                using (var client = new HttpClient(new Fixture())) Test(work, client);
                Console.WriteLine("PlayDock locations passed {0} checks.", checks);
                return 0;
            }
            catch (Exception ex) { Console.Error.WriteLine(ex); return 1; }
            finally { Directory.Delete(work, true); }
        }
    }
}
