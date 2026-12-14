using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;

namespace LogicReinc.BlendFarm.Server
{
    /// <summary>
    /// Windows Firewall allows programs by exe path. A new BlendFarm unzipped into a new folder gets
    /// a new path and Windows asks for an admin password again, even though an older BlendFarm on this
    /// PC is already allowed.
    ///
    /// At startup this looks for a folder whose BlendFarm exe (same file name) is already allowed,
    /// copies this version into that folder and restarts from there. Reading the rules and writing into
    /// a user folder need no admin rights, and the existing rule keeps applying.
    /// </summary>
    public static class FirewallReuse
    {
        /// <summary>Skip the relocation for this run.</summary>
        public const string NoRelocateArg = "--no-relocate";

        private const int NET_FW_RULE_DIR_IN = 1;
        private const int NET_FW_ACTION_BLOCK = 0;
        private const int NET_FW_ACTION_ALLOW = 1;
        private const int NET_FW_IP_PROTOCOL_TCP = 6;
        private const int NET_FW_IP_PROTOCOL_ANY = 256;
        private const int NET_FW_PROFILE2_ALL = 0x7FFFFFFF;

        public class FirewallRule
        {
            public string Program { get; set; }
            public bool Allow { get; set; }
            public bool Enabled { get; set; }
            public bool Inbound { get; set; }
            public int Profiles { get; set; }
            public int Protocol { get; set; }
        }

        public class Candidate
        {
            public string ExePath { get; set; }
            /// <summary>Allowed on every active network type, not just some</summary>
            public bool CoversAllNetworks { get; set; }
        }

        /// <summary>
        /// Call early in Main, before anything listens on a port. Returns true when another copy was
        /// started and this process must exit.
        /// </summary>
        public static bool TryRelocate(string[] args, Action<string> log)
        {
            try
            {
                if (!OperatingSystem.IsWindows())
                    return false;
                //Restarted by an update or a relocation: never move twice
                if (args.Contains(NoRelocateArg) || args.Contains(AppUpdater.AfterUpdateArg))
                    return false;
                //Only the released single-file exe; a dev build in bin\Debug stays where it is
                if (!string.IsNullOrEmpty(typeof(FirewallReuse).Assembly.Location))
                    return false;

                string self = Environment.ProcessPath;
                if (string.IsNullOrEmpty(self))
                    return false;

                List<FirewallRule> rules = ReadRules();
                int active = ReadActiveProfiles();
                if (rules == null || active == 0)
                    return false;

                if (IsAllowed(self, rules, active, out _))
                    return false;

                Candidate target = FindCandidate(self, rules, active);
                if (target == null)
                {
                    log?.Invoke("Windows Firewall doesn't allow BlendFarm in this folder, and no other BlendFarm folder on this PC is allowed.");
                    log?.Invoke("Have an admin run \"Allow BlendFarm through Firewall.bat\" in this folder once; updates then keep the permission.");
                    return false;
                }

                string targetDir = Path.GetDirectoryName(target.ExePath);
                Version mine = FileVersionOf(self);
                Version theirs = File.Exists(target.ExePath) ? FileVersionOf(target.ExePath) : null;

                log?.Invoke($"This folder isn't allowed through Windows Firewall, but {targetDir} already is.");
                if (theirs != null && mine != null && theirs >= mine)
                    log?.Invoke($"It already has v{Short(theirs)}, starting that one (no admin password needed).");
                else
                {
                    log?.Invoke($"Installing v{Short(mine)} there{(theirs != null ? $" over v{Short(theirs)}" : "")}, so no admin password is needed...");
                    string sourceDir = AppContext.BaseDirectory;
                    AppUpdater.ApplyFiles(sourceDir, targetDir, ProgramFiles(sourceDir));
                }
                if (!target.CoversAllNetworks)
                    log?.Invoke("Note: that rule only covers some of your network types. If nodes can't connect, run \"Allow BlendFarm through Firewall.bat\" once.");

                ProcessStartInfo psi = new ProcessStartInfo(target.ExePath)
                {
                    UseShellExecute = false,
                    WorkingDirectory = targetDir
                };
                foreach (string arg in AppUpdater.StripUpdaterArgs(args))
                    psi.ArgumentList.Add(arg);
                psi.ArgumentList.Add(AppUpdater.AfterUpdateArg);
                psi.ArgumentList.Add(Environment.ProcessId.ToString());
                BackgroundMode.ApplyTo(psi);
                Process.Start(psi);
                return true;
            }
            catch (Exception ex)
            {
                log?.Invoke($"Couldn't reuse an existing firewall rule: {ex.Message}");
                return false;
            }
        }

        /// <summary>
        /// Allowed = an enabled inbound Allow rule for this exact path (TCP or any protocol) on an active
        /// network type, and no Block rule for the path on an active network type (Block always wins).
        /// </summary>
        public static bool IsAllowed(string exePath, IEnumerable<FirewallRule> rules, int activeProfiles, out bool coversAll)
        {
            coversAll = false;
            int allowed = 0;
            foreach (FirewallRule rule in rules)
            {
                if (!rule.Enabled || !rule.Inbound || !SamePath(rule.Program, exePath))
                    continue;
                int profiles = rule.Profiles == NET_FW_PROFILE2_ALL ? activeProfiles : rule.Profiles & activeProfiles;
                if (profiles == 0)
                    continue;
                if (!rule.Allow)
                    return false;
                if (rule.Protocol == NET_FW_IP_PROTOCOL_TCP || rule.Protocol == NET_FW_IP_PROTOCOL_ANY)
                    allowed |= profiles;
            }
            coversAll = allowed == activeProfiles;
            return allowed != 0;
        }

        /// <summary>
        /// Best allowed folder for an exe with the same file name: covering every active network first,
        /// then folders that still exist and can be written to, newest first.
        /// </summary>
        public static Candidate FindCandidate(string self, List<FirewallRule> rules, int activeProfiles)
        {
            string name = Path.GetFileName(self);
            string temp = Path.GetFullPath(Path.GetTempPath());
            List<(Candidate c, DateTime time)> found = new List<(Candidate, DateTime)>();

            foreach (string path in rules.Where(r => r.Program != null)
                                         .Select(r => Expand(r.Program))
                                         .Where(p => string.Equals(Path.GetFileName(p), name, StringComparison.OrdinalIgnoreCase))
                                         .Distinct(StringComparer.OrdinalIgnoreCase))
            {
                if (SamePath(path, self))
                    continue;
                string dir = Path.GetDirectoryName(path);
                //Temp folders (a zip opened without extracting) get cleaned up
                if (string.IsNullOrEmpty(dir) || Path.GetFullPath(dir).StartsWith(temp, StringComparison.OrdinalIgnoreCase))
                    continue;
                if (!Directory.Exists(dir) || !IsWritable(dir))
                    continue;
                if (!IsAllowed(path, rules, activeProfiles, out bool all))
                    continue;
                DateTime time = File.Exists(path) ? File.GetLastWriteTimeUtc(path) : DateTime.MinValue;
                found.Add((new Candidate { ExePath = GetActualCasing(path), CoversAllNetworks = all }, time));
            }
            return found.OrderByDescending(x => x.c.CoversAllNetworks)
                        .ThenByDescending(x => x.time)
                        .Select(x => x.c)
                        .FirstOrDefault();
        }

        /// <summary>
        /// The program's own files (what the release zip contains), never settings or data folders.
        /// </summary>
        public static List<string> ProgramFiles(string dir)
        {
            List<string> files = new List<string>();
            foreach (string file in Directory.GetFiles(dir))
            {
                string fileName = Path.GetFileName(file);
                string ext = Path.GetExtension(file).ToLowerInvariant();
                if (ext == ".exe" || ext == ".dll" || ext == ".bat" || ext == ".py" || fileName.EndsWith(".runtimeconfig.json", StringComparison.OrdinalIgnoreCase))
                    files.Add(fileName);
            }
            string images = Path.Combine(dir, "Images");
            if (Directory.Exists(images))
                files.AddRange(Directory.GetFiles(images, "*", SearchOption.AllDirectories).Select(f => Path.GetRelativePath(dir, f)));
            return files;
        }

        /// <summary>
        /// Read-only: the folder <see cref="TryRelocate"/> would move an exe at <paramref name="exePath"/> to (null if allowed already or none).
        /// </summary>
        public static Candidate Inspect(string exePath, out bool alreadyAllowed)
        {
            alreadyAllowed = false;
            List<FirewallRule> rules = ReadRules();
            int active = ReadActiveProfiles();
            if (rules == null || active == 0)
                return null;
            if (IsAllowed(exePath, rules, active, out _))
            {
                alreadyAllowed = true;
                return null;
            }
            return FindCandidate(exePath, rules, active);
        }

        public static List<FirewallRule> ReadRules()
        {
            Type type = Type.GetTypeFromProgID("HNetCfg.FwPolicy2");
            if (type == null)
                return null;
            dynamic policy = Activator.CreateInstance(type);
            List<FirewallRule> result = new List<FirewallRule>();
            foreach (dynamic rule in policy.Rules)
            {
                string app = rule.ApplicationName;
                if (string.IsNullOrEmpty(app) || app.IndexOf("blendfarm", StringComparison.OrdinalIgnoreCase) < 0)
                    continue;
                result.Add(new FirewallRule
                {
                    Program = Expand(app),
                    Allow = (int)rule.Action == NET_FW_ACTION_ALLOW,
                    Enabled = (bool)rule.Enabled,
                    Inbound = (int)rule.Direction == NET_FW_RULE_DIR_IN,
                    Profiles = (int)rule.Profiles,
                    Protocol = (int)rule.Protocol
                });
            }
            return result;
        }

        public static int ReadActiveProfiles()
        {
            Type type = Type.GetTypeFromProgID("HNetCfg.FwPolicy2");
            if (type == null)
                return 0;
            dynamic policy = Activator.CreateInstance(type);
            return (int)policy.CurrentProfileTypes;
        }

        private static string Expand(string path) => Environment.ExpandEnvironmentVariables(path ?? "");

        private static bool SamePath(string a, string b)
        {
            try
            {
                return string.Equals(Path.GetFullPath(Expand(a)), Path.GetFullPath(b), StringComparison.OrdinalIgnoreCase);
            }
            catch
            {
                return false;
            }
        }

        //Firewall rules store paths lower-cased; show and start the real one
        private static string GetActualCasing(string path)
        {
            try
            {
                string dir = Path.GetDirectoryName(path);
                string match = Directory.GetFiles(dir, Path.GetFileName(path)).FirstOrDefault();
                return match ?? path;
            }
            catch
            {
                return path;
            }
        }

        private static Version FileVersionOf(string exe)
        {
            try
            {
                FileVersionInfo info = FileVersionInfo.GetVersionInfo(exe);
                return new Version(info.FileMajorPart, info.FileMinorPart, info.FileBuildPart);
            }
            catch
            {
                return null;
            }
        }

        private static string Short(Version v) => v == null ? "?" : $"{v.Major}.{v.Minor}.{v.Build}";

        private static bool IsWritable(string dir)
        {
            try
            {
                string probe = Path.Combine(dir, $".write-test-{Guid.NewGuid():N}");
                File.WriteAllText(probe, "");
                File.Delete(probe);
                return true;
            }
            catch
            {
                return false;
            }
        }
    }
}
