using LogicReinc.BlendFarm.Server;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;
using System.IO;

namespace LogicReinc.BlendFarm.Tests
{
    [TestClass]
    public class AppUpdaterTests
    {
        private string _root;

        [TestInitialize]
        public void Setup()
        {
            _root = Path.Combine(Path.GetTempPath(), "BlendFarmUpdaterTest-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_root);
        }

        [TestCleanup]
        public void Cleanup()
        {
            try { Directory.Delete(_root, true); } catch { }
        }

        [TestMethod]
        public void ParseTag_ReadsReleaseTags()
        {
            Assert.AreEqual(new Version(2, 1, 0), AppUpdater.ParseTag("v2.1.0"));
            Assert.AreEqual(new Version(2, 1, 0), AppUpdater.ParseTag("2.1.0"));
            Assert.AreEqual(new Version(1, 2, 0), AppUpdater.ParseTag("v1.2.0-beta.1"));
            Assert.IsNull(AppUpdater.ParseTag("latest"));
            Assert.IsNull(AppUpdater.ParseTag(null));
        }

        [TestMethod]
        public void IsNewer_IgnoresRevisionNumber()
        {
            Assert.IsFalse(new AppUpdater.UpdateInfo { Current = new Version(2, 1, 0, 0), Latest = new Version(2, 1, 0) }.IsNewer);
            Assert.IsTrue(new AppUpdater.UpdateInfo { Current = new Version(2, 1, 0, 0), Latest = new Version(2, 1, 1) }.IsNewer);
            Assert.IsFalse(new AppUpdater.UpdateInfo { Current = new Version(2, 2, 0, 0), Latest = new Version(2, 1, 9) }.IsNewer);
        }

        [TestMethod]
        public void AssetName_MatchesBuildReleaseScript()
        {
            Assert.AreEqual("BlendFarm-Server-v2.1.0-win-x64-portable.zip", AppUpdater.AssetNameFor(AppUpdater.AssetPrefixServer, "2.1.0", "win-x64"));
            Assert.AreEqual("BlendFarm-v2.1.0-linux-x64.zip", AppUpdater.AssetNameFor(AppUpdater.AssetPrefixApp, "2.1.0", "linux-x64"));
        }

        [TestMethod]
        public void StripUpdaterArgs_RemovesOnlyUpdaterFlags()
        {
            string[] result = AppUpdater.StripUpdaterArgs(new[] { "-x", AppUpdater.AfterUpdateArg, "1234", AppUpdater.UpdateArg, "file.blend" });
            CollectionAssert.AreEqual(new[] { "-x", "file.blend" }, result);
        }

        [TestMethod]
        public void UnwrapSingleFolder_HandlesLinuxAndWindowsLayouts()
        {
            string linux = Path.Combine(_root, "linux");
            Directory.CreateDirectory(Path.Combine(linux, "BlendFarm-v2.1.0-linux-x64"));
            Assert.AreEqual(Path.Combine(linux, "BlendFarm-v2.1.0-linux-x64"), AppUpdater.UnwrapSingleFolder(linux));

            string win = Path.Combine(_root, "win");
            Directory.CreateDirectory(Path.Combine(win, "Images"));
            File.WriteAllText(Path.Combine(win, "LogicReinc.BlendFarm.exe"), "x");
            Assert.AreEqual(win, AppUpdater.UnwrapSingleFolder(win));
        }

        [TestMethod]
        public void ApplyFiles_ReplacesInPlaceAndCleansUpBackups()
        {
            string src = Path.Combine(_root, "new");
            string dst = Path.Combine(_root, "install");
            Directory.CreateDirectory(Path.Combine(src, "Images"));
            Directory.CreateDirectory(dst);
            File.WriteAllText(Path.Combine(src, "app.exe"), "new exe");
            File.WriteAllText(Path.Combine(src, "same.txt"), "same");
            File.WriteAllText(Path.Combine(src, "Images", "icon.ico"), "icon");
            File.WriteAllText(Path.Combine(dst, "app.exe"), "old exe");
            File.WriteAllText(Path.Combine(dst, "same.txt"), "same");
            File.WriteAllText(Path.Combine(dst, "ServerSettings"), "user settings");

            AppUpdater.ApplyFiles(src, dst);

            Assert.AreEqual("new exe", File.ReadAllText(Path.Combine(dst, "app.exe")));
            Assert.AreEqual("icon", File.ReadAllText(Path.Combine(dst, "Images", "icon.ico")));
            Assert.AreEqual("user settings", File.ReadAllText(Path.Combine(dst, "ServerSettings")));
            Assert.IsTrue(File.Exists(Path.Combine(dst, "app.exe.old")));
            Assert.IsFalse(File.Exists(Path.Combine(dst, "same.txt.old")), "unchanged files are left alone");

            AppUpdater.CleanupOldFiles(dst);
            Assert.IsFalse(File.Exists(Path.Combine(dst, "app.exe.old")));
            Assert.IsTrue(File.Exists(Path.Combine(dst, "app.exe")));
        }

        [TestMethod]
        public void ApplyFiles_WorksOnAFileThatIsOpen()
        {
            //A running exe is open without FILE_SHARE_WRITE; renaming it must still work
            string src = Path.Combine(_root, "new");
            string dst = Path.Combine(_root, "install");
            Directory.CreateDirectory(src);
            Directory.CreateDirectory(dst);
            File.WriteAllText(Path.Combine(src, "app.exe"), "new");
            File.WriteAllText(Path.Combine(dst, "app.exe"), "old");

            using (new FileStream(Path.Combine(dst, "app.exe"), FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete))
                AppUpdater.ApplyFiles(src, dst);

            Assert.AreEqual("new", File.ReadAllText(Path.Combine(dst, "app.exe")));
        }

        [TestMethod]
        public void ApplyFiles_RollsBackWhenACopyFails()
        {
            string src = Path.Combine(_root, "new");
            string dst = Path.Combine(_root, "install");
            Directory.CreateDirectory(src);
            Directory.CreateDirectory(dst);
            File.WriteAllText(Path.Combine(src, "a.dll"), "new a");
            File.WriteAllText(Path.Combine(src, "b.dll"), "new b");
            File.WriteAllText(Path.Combine(dst, "a.dll"), "old a");
            //A folder where a file should go makes that copy fail
            Directory.CreateDirectory(Path.Combine(dst, "b.dll"));

            bool threw = false;
            try { AppUpdater.ApplyFiles(src, dst); }
            catch (Exception) { threw = true; }
            Assert.IsTrue(threw, "copying over a folder must fail");

            Assert.AreEqual("old a", File.ReadAllText(Path.Combine(dst, "a.dll")));
            Assert.IsFalse(File.Exists(Path.Combine(dst, "a.dll.old")));
        }
    }
}
