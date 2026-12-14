using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace LogicReinc.BlendFarm.Server
{
    /// <summary>
    /// Updates BlendFarm in place from the latest GitHub release.
    ///
    /// The new files are copied over the old ones in the same folder, so the exe keeps its path.
    /// Windows Firewall rules are tied to the exe path, so an in-place update keeps the existing
    /// "Allow" rule and never asks for admin rights again.
    ///
    /// A running exe or loaded dll can't be overwritten on Windows, but it can be renamed:
    /// each old file is renamed to *.old, the new one copied in, and the *.old files are removed
    /// the next time the program starts.
    /// </summary>
    public static class AppUpdater
    {
        public const string Repository = "BlueEnd07/BlendFarm";
        public const string AssetPrefixApp = "BlendFarm";
        public const string AssetPrefixServer = "BlendFarm-Server";

        /// <summary>Passed to the restarted process: the old process id to wait for.</summary>
        public const string AfterUpdateArg = "--after-update";
        /// <summary>Server: check for an update, install it and restart.</summary>
        public const string UpdateArg = "--update";

        private const string OldSuffix = ".old";
        //Lists the *.old files the last update left behind, so cleanup never has to scan BlenderData
        private const string OldListFile = ".update-old-files";

        private static readonly HttpClient _http = CreateClient();

        private static HttpClient CreateClient()
        {
            HttpClient client = new HttpClient() { Timeout = TimeSpan.FromMinutes(10) };
            //GitHub's API refuses requests without a User-Agent
            client.DefaultRequestHeaders.UserAgent.ParseAdd("BlendFarm-Updater");
            client.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
            return client;
        }

        public class UpdateInfo
        {
            public Version Current { get; set; }
            public Version Latest { get; set; }
            public string TagName { get; set; }
            public string ReleaseUrl { get; set; }
            public string AssetName { get; set; }
            public string AssetUrl { get; set; }
            public bool IsNewer => Latest != null && Normalize(Latest) > Normalize(Current);
            public bool CanInstall => IsNewer && !string.IsNullOrEmpty(AssetUrl);
        }

        /// <summary>Version of the running program (from AssemblyVersion).</summary>
        public static Version CurrentVersion(System.Reflection.Assembly assembly)
            => assembly.GetName().Version ?? new Version(0, 0, 0);

        /// <summary>Folder the running exe lives in (and the folder that gets updated).</summary>
        public static string InstallDirectory => AppContext.BaseDirectory;

        /// <summary>
        /// Runtime id used in the release file names: win-x64, linux-x64, linux-arm64, osx-x64, osx-arm64
        /// </summary>
        public static string CurrentRuntimeId()
        {
            string os = RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ? "win"
                : RuntimeInformation.IsOSPlatform(OSPlatform.OSX) ? "osx" : "linux";
            string arch = RuntimeInformation.OSArchitecture switch
            {
                Architecture.Arm64 => "arm64",
                Architecture.X86 => "x86",
                _ => "x64"
            };
            return $"{os}-{arch}";
        }

        /// <summary>
        /// Release file name, as build-release.ps1 names it
        /// </summary>
        public static string AssetNameFor(string prefix, string version, string runtimeId)
            => runtimeId.StartsWith("win-")
                ? $"{prefix}-v{version}-{runtimeId}-portable.zip"
                : $"{prefix}-v{version}-{runtimeId}.zip";

        /// <summary>Parses "v2.1.0" / "2.1.0" / "v2.1.0-beta.1" (pre-release part ignored).</summary>
        public static Version ParseTag(string tag)
        {
            if (string.IsNullOrWhiteSpace(tag))
                return null;
            string s = tag.Trim().TrimStart('v', 'V');
            int dash = s.IndexOfAny(new[] { '-', '+' });
            if (dash >= 0)
                s = s.Substring(0, dash);
            return Version.TryParse(s, out Version v) ? Normalize(v) : null;
        }

        //2.1 / 2.1.0 / 2.1.0.0 all compare equal
        private static Version Normalize(Version v)
            => new Version(Math.Max(0, v.Major), Math.Max(0, v.Minor), Math.Max(0, v.Build));

        /// <summary>
        /// Asks GitHub for the latest (non pre-release) release and finds the zip for this platform.
        /// </summary>
        public static async Task<UpdateInfo> CheckAsync(string assetPrefix, Version current, CancellationToken token = default)
        {
            string url = $"https://api.github.com/repos/{Repository}/releases/latest";
            using HttpResponseMessage resp = await _http.GetAsync(url, token);
            if (!resp.IsSuccessStatusCode)
                throw new InvalidOperationException($"GitHub answered {(int)resp.StatusCode} {resp.ReasonPhrase} while checking for updates.");

            using JsonDocument doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
            JsonElement root = doc.RootElement;
            string tag = root.TryGetProperty("tag_name", out JsonElement t) ? t.GetString() : null;
            Version latest = ParseTag(tag);

            UpdateInfo info = new UpdateInfo()
            {
                Current = current,
                Latest = latest,
                TagName = tag,
                ReleaseUrl = root.TryGetProperty("html_url", out JsonElement h) ? h.GetString() : $"https://github.com/{Repository}/releases/latest"
            };
            if (latest == null)
                return info;

            string wanted = AssetNameFor(assetPrefix, $"{latest.Major}.{latest.Minor}.{latest.Build}", CurrentRuntimeId());
            if (root.TryGetProperty("assets", out JsonElement assets) && assets.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement asset in assets.EnumerateArray())
                {
                    string name = asset.TryGetProperty("name", out JsonElement n) ? n.GetString() : null;
                    if (string.Equals(name, wanted, StringComparison.OrdinalIgnoreCase))
                    {
                        info.AssetName = name;
                        info.AssetUrl = asset.GetProperty("browser_download_url").GetString();
                        break;
                    }
                }
            }
            return info;
        }

        /// <summary>
        /// Downloads the release zip and copies its files over the install folder.
        /// Rolls back to the old files if anything fails half way.
        /// </summary>
        public static async Task InstallAsync(UpdateInfo info, string installDir = null, Action<string> log = null, CancellationToken token = default)
        {
            if (info == null || !info.CanInstall)
                throw new InvalidOperationException("No installable update.");
            installDir ??= InstallDirectory;
            log ??= _ => { };

            if (!IsWritable(installDir))
                throw new UnauthorizedAccessException(
                    $"Can't write to {installDir}. Move BlendFarm to a folder you can write to (for example C:\\BlendFarm), or update it by hand.");

            string work = Path.Combine(Path.GetTempPath(), $"BlendFarmUpdate-{Guid.NewGuid():N}");
            Directory.CreateDirectory(work);
            try
            {
                string zip = Path.Combine(work, info.AssetName);
                log($"Downloading {info.AssetName}...");
                using (HttpResponseMessage resp = await _http.GetAsync(info.AssetUrl, HttpCompletionOption.ResponseHeadersRead, token))
                {
                    resp.EnsureSuccessStatusCode();
                    using Stream src = await resp.Content.ReadAsStreamAsync();
                    using FileStream dst = File.Create(zip);
                    await src.CopyToAsync(dst, 81920, token);
                }

                log("Unpacking...");
                string extracted = Path.Combine(work, "files");
                ZipFile.ExtractToDirectory(zip, extracted);
                string source = UnwrapSingleFolder(extracted);

                log($"Installing into {installDir}...");
                ApplyFiles(source, installDir);
                log($"Updated to v{info.Latest.Major}.{info.Latest.Minor}.{info.Latest.Build}.");
            }
            finally
            {
                try { Directory.Delete(work, true); } catch { }
            }
        }

        /// <summary>
        /// Linux zips wrap everything in one folder; Windows zips have the files at the top.
        /// </summary>
        public static string UnwrapSingleFolder(string dir)
        {
            string[] files = Directory.GetFiles(dir);
            string[] dirs = Directory.GetDirectories(dir);
            if (files.Length == 0 && dirs.Length == 1)
                return dirs[0];
            return dir;
        }

        /// <summary>
        /// Copies every file in <paramref name="sourceDir"/> over <paramref name="targetDir"/>.
        /// Existing files are renamed to *.old first (works for the running exe too) and restored if a later copy fails.
        /// </summary>
        public static void ApplyFiles(string sourceDir, string targetDir, IEnumerable<string> relativeFiles = null)
        {
            List<(string target, string backup)> replaced = new List<(string, string)>();
            List<string> added = new List<string>();
            try
            {
                IEnumerable<string> files = relativeFiles?.Select(f => Path.Combine(sourceDir, f))
                                            ?? Directory.GetFiles(sourceDir, "*", SearchOption.AllDirectories);
                foreach (string src in files)
                {
                    string rel = Path.GetRelativePath(sourceDir, src);
                    string dest = Path.Combine(targetDir, rel);
                    Directory.CreateDirectory(Path.GetDirectoryName(dest));

                    //Unchanged files stay untouched (also keeps a running "Update BlendFarm Server.bat" intact)
                    if (File.Exists(dest) && SameContent(src, dest))
                        continue;

                    if (File.Exists(dest))
                    {
                        string backup = dest + OldSuffix;
                        if (File.Exists(backup))
                            File.Delete(backup);
                        File.Move(dest, backup);
                        replaced.Add((dest, backup));
                    }
                    else
                        added.Add(dest);

                    File.Copy(src, dest, false);
                    CopyUnixMode(src, dest);
                }
                try
                {
                    File.AppendAllLines(Path.Combine(targetDir, OldListFile), replaced.Select(x => x.backup));
                }
                catch { }
            }
            catch
            {
                //Put the old version back so the program still starts
                foreach (string file in added)
                    try { File.Delete(file); } catch { }
                foreach ((string target, string backup) in replaced)
                {
                    try
                    {
                        if (File.Exists(target))
                            File.Delete(target);
                        File.Move(backup, target);
                    }
                    catch { }
                }
                throw;
            }
        }

        private static bool SameContent(string a, string b)
        {
            try
            {
                FileInfo fa = new FileInfo(a), fb = new FileInfo(b);
                if (fa.Length != fb.Length)
                    return false;
                using FileStream sa = fa.OpenRead();
                using FileStream sb = new FileStream(b, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                byte[] ba = new byte[81920], bb = new byte[81920];
                int read;
                while ((read = sa.Read(ba, 0, ba.Length)) > 0)
                {
                    int got = 0;
                    while (got < read)
                    {
                        int n = sb.Read(bb, got, read - got);
                        if (n <= 0) return false;
                        got += n;
                    }
                    if (!ba.AsSpan(0, read).SequenceEqual(bb.AsSpan(0, read)))
                        return false;
                }
                return true;
            }
            catch
            {
                return false;
            }
        }

        private static void CopyUnixMode(string src, string dest)
        {
            if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
                return;
            try
            {
                UnixFileMode mode = File.GetUnixFileMode(src);
                //Zips made on Windows carry no permissions; the program files must stay executable
                if (string.IsNullOrEmpty(Path.GetExtension(dest)) || dest.EndsWith(".so"))
                    mode |= UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
                            UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute;
                File.SetUnixFileMode(dest, mode);
            }
            catch { }
        }

        /// <summary>
        /// Starts the freshly installed exe (same path, same arguments) and tells it to wait for this process to exit.
        /// The caller must exit right after.
        /// </summary>
        public static void Restart(IEnumerable<string> args)
        {
            string exe = Environment.ProcessPath;
            ProcessStartInfo psi = new ProcessStartInfo(exe)
            {
                UseShellExecute = false,
                WorkingDirectory = InstallDirectory
            };
            foreach (string arg in StripUpdaterArgs(args?.ToArray() ?? new string[0]))
                psi.ArgumentList.Add(arg);
            BackgroundMode.ApplyTo(psi);
            psi.ArgumentList.Add(AfterUpdateArg);
            psi.ArgumentList.Add(Environment.ProcessId.ToString());
            Process.Start(psi);
        }

        /// <summary>
        /// Call first thing in Main. Waits for the previous process to exit when started by <see cref="Restart"/>
        /// (so ports are free), removes *.old files left by an update, and returns the arguments without updater flags.
        /// </summary>
        public static string[] HandleStartup(string[] args)
        {
            args ??= new string[0];
            int idx = Array.IndexOf(args, AfterUpdateArg);
            if (idx >= 0 && idx + 1 < args.Length && int.TryParse(args[idx + 1], out int pid))
            {
                try
                {
                    using Process old = Process.GetProcessById(pid);
                    old.WaitForExit(60000);
                }
                catch { } //Already gone
            }
            CleanupOldFiles(InstallDirectory);
            return StripUpdaterArgs(args);
        }

        public static string[] StripUpdaterArgs(string[] args)
        {
            List<string> result = new List<string>();
            for (int i = 0; i < args.Length; i++)
            {
                if (args[i] == AfterUpdateArg) { i++; continue; }
                if (args[i] == UpdateArg || args[i] == FirewallReuse.NoRelocateArg) continue;
                result.Add(args[i]);
            }
            return result.ToArray();
        }

        public static void CleanupOldFiles(string dir)
        {
            string list = Path.Combine(dir, OldListFile);
            if (!File.Exists(list))
                return;
            try
            {
                List<string> remaining = new List<string>();
                foreach (string file in File.ReadAllLines(list).Where(x => !string.IsNullOrWhiteSpace(x)).Distinct())
                {
                    //Only ever delete our own backups inside the install folder
                    if (!file.EndsWith(OldSuffix) || !Path.GetFullPath(file).StartsWith(Path.GetFullPath(dir), StringComparison.OrdinalIgnoreCase))
                        continue;
                    try { if (File.Exists(file)) File.Delete(file); }
                    catch { remaining.Add(file); } //Still locked: next start
                }
                if (remaining.Count == 0)
                    File.Delete(list);
                else
                    File.WriteAllLines(list, remaining);
            }
            catch { }
        }

        private static bool IsWritable(string dir)
        {
            try
            {
                string probe = Path.Combine(dir, $".update-test-{Guid.NewGuid():N}");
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
