using LogicReinc.BlendFarm.Server;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Rule = LogicReinc.BlendFarm.Server.FirewallReuse.FirewallRule;

namespace LogicReinc.BlendFarm.Tests
{
    [TestClass]
    public class FirewallReuseTests
    {
        private const int Private = 2, Public = 4, All = 0x7FFFFFFF;
        private const int Tcp = 6, Udp = 17, Any = 256;
        private string _root;

        [TestInitialize]
        public void Setup()
        {
            //Not under %TEMP%: temp folders are never picked
            _root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "BlendFarmFwTest-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_root);
        }

        [TestCleanup]
        public void Cleanup()
        {
            try { Directory.Delete(_root, true); } catch { }
        }

        private static Rule R(string path, bool allow, int profiles, int protocol = Tcp, bool enabled = true)
            => new Rule { Program = path, Allow = allow, Enabled = enabled, Inbound = true, Profiles = profiles, Protocol = protocol };

        private string Folder(string name)
        {
            string dir = Path.Combine(_root, name);
            Directory.CreateDirectory(dir);
            return Path.Combine(dir, "LogicReinc.BlendFarm.Server.exe");
        }

        [TestMethod]
        public void IsAllowed_BlockBeatsAllow()
        {
            string exe = Folder("a");
            var rules = new List<Rule> { R(exe, true, Public), R(exe, false, Public, Udp) };
            Assert.IsFalse(FirewallReuse.IsAllowed(exe, rules, Public, out _));
        }

        [TestMethod]
        public void IsAllowed_ChecksNetworkTypeAndProtocol()
        {
            string exe = Folder("a");
            Assert.IsFalse(FirewallReuse.IsAllowed(exe, new List<Rule> { R(exe, true, Public) }, Private, out _), "rule for another network type");
            Assert.IsFalse(FirewallReuse.IsAllowed(exe, new List<Rule> { R(exe, true, Public, Udp) }, Public, out _), "UDP only");
            Assert.IsFalse(FirewallReuse.IsAllowed(exe, new List<Rule> { R(exe, true, Public, enabled: false) }, Public, out _), "disabled");

            Assert.IsTrue(FirewallReuse.IsAllowed(exe, new List<Rule> { R(exe, true, All, Any) }, Private | Public, out bool all));
            Assert.IsTrue(all);
            Assert.IsTrue(FirewallReuse.IsAllowed(exe, new List<Rule> { R(exe.ToLowerInvariant(), true, Public) }, Private | Public, out all), "paths are case-insensitive");
            Assert.IsFalse(all, "covers only Public");
        }

        [TestMethod]
        public void FindCandidate_PrefersFullCoverageAndSkipsBlockedOrMissing()
        {
            string self = Folder("new");
            string partial = Folder("old-public-only");
            string full = Folder("old-all");
            string blocked = Folder("old-blocked");
            string missing = Path.Combine(_root, "deleted", "LogicReinc.BlendFarm.Server.exe");
            string otherExe = Path.Combine(Path.GetDirectoryName(Folder("client")), "LogicReinc.BlendFarm.exe");
            var rules = new List<Rule>
            {
                R(partial, true, Public),
                R(full, true, Private | Public),
                R(blocked, true, All), R(blocked, false, Public),
                R(missing, true, All),
                R(otherExe, true, All),
            };

            var c = FirewallReuse.FindCandidate(self, rules, Private | Public);
            Assert.IsNotNull(c);
            Assert.AreEqual(Path.GetFullPath(full), Path.GetFullPath(c.ExePath), true);
            Assert.IsTrue(c.CoversAllNetworks);

            rules.RemoveAll(r => r.Program == full);
            c = FirewallReuse.FindCandidate(self, rules, Private | Public);
            Assert.AreEqual(Path.GetFullPath(partial), Path.GetFullPath(c.ExePath), true);
            Assert.IsFalse(c.CoversAllNetworks);

            rules.RemoveAll(r => r.Program == partial);
            Assert.IsNull(FirewallReuse.FindCandidate(self, rules, Private | Public), "blocked, deleted and other-exe folders don't count");
        }

        [TestMethod]
        public void ProgramFiles_SkipsSettingsAndData()
        {
            string dir = Path.GetDirectoryName(Folder("app"));
            foreach (string f in new[] { "LogicReinc.BlendFarm.exe", "libSkiaSharp.dll", "peek.py", "Update BlendFarm Server.bat",
                                         "LogicReinc.BlendFarm.Server.runtimeconfig.json", "ServerSettings", "ClientSettings", "history.json" })
                File.WriteAllText(Path.Combine(dir, f), "x");
            Directory.CreateDirectory(Path.Combine(dir, "Images"));
            File.WriteAllText(Path.Combine(dir, "Images", "render.ico"), "x");
            Directory.CreateDirectory(Path.Combine(dir, "BlenderData", "blender-4.2"));
            File.WriteAllText(Path.Combine(dir, "BlenderData", "blender-4.2", "blender.exe"), "x");

            var files = FirewallReuse.ProgramFiles(dir).OrderBy(x => x).ToList();
            CollectionAssert.AreEquivalent(new[] { "LogicReinc.BlendFarm.exe", "libSkiaSharp.dll", "peek.py", "Update BlendFarm Server.bat",
                                                   "LogicReinc.BlendFarm.Server.runtimeconfig.json", Path.Combine("Images", "render.ico") }, files);
        }

        [TestMethod]
        public void Inspect_ReadsThisPcsRulesWithoutAdmin()
        {
            if (!OperatingSystem.IsWindows())
                return;
            var c = FirewallReuse.Inspect(Folder("brand-new-folder"), out bool allowed);
            Console.WriteLine($"active profiles={FirewallReuse.ReadActiveProfiles()} rules={FirewallReuse.ReadRules()?.Count} alreadyAllowed={allowed}");
            Console.WriteLine($"would move to: {c?.ExePath ?? "(none)"} coversAll={c?.CoversAllNetworks}");
            Assert.IsFalse(allowed);
        }
    }
}
