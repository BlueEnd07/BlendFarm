using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace LogicReinc.BlendFarm.Server
{
    //Should clean this up.
    //Contains lots of test code
    public class Program
    {
        public const int VersionMajor = 1;
        public const int VersionMinor = 0;
        public const int VersionPatch = 5;

        public static RenderServer Server { get; private set; }

        public static event Action<string> OnConsoleOutput;

        private static ConsoleRedirector _redirector = null;

        public static void StartIntercepting()
        {
            if(_redirector == null)
            {
                _redirector = new ConsoleRedirector(Console.Out);
                _redirector.OnWrite += (output) => OnConsoleOutput?.Invoke(output);
                Console.SetOut(_redirector);
            }
        }

        static void Main(string[] args)
        {
            StartIntercepting();
            //Waits for the old process after a self-update and removes its leftover files
            bool updateRequested = args.Contains(AppUpdater.UpdateArg);
            //Not allowed through the firewall here, but another BlendFarm Server folder is: run from there instead
            if (!updateRequested && FirewallReuse.TryRelocate(args, Console.WriteLine))
                return;
            args = AppUpdater.HandleStartup(args);
            Console.WriteLine($"BlendFarm Server v{FormatVersion(AppUpdater.CurrentVersion(typeof(Program).Assembly))}");
            if (updateRequested)
            {
                RunUpdate(args);
                return;
            }
            //Portable: all data next to the exe (or in LocalAppData if that folder is read-only),
            //whatever folder or shortcut the server was started from
            PortableData.UseAsWorkingDirectory();
            Console.WriteLine($"Data folder: {PortableData.Root}");
            try
            {
                //List IP addreses of this machine
                string[] addresses = Dns.GetHostEntry(Dns.GetHostName()).AddressList
                    .Where(x => x.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork).Select(x => x?.ToString())
                    .ToArray();
                Console.WriteLine("IP Addresses of this Server:");
                for (int i = 0; i < addresses.Length; i++)
                {
                    string address = addresses[i];
                    Console.WriteLine($"Host Address #{(i + 1)}: {address}");
                }
            }
            catch(Exception ex)
            {
                Console.WriteLine($"Failed to obtain host address due to [{ex.GetType().Name}]: {ex.Message}");
            }
            //List host port
            Console.WriteLine($"Port: {ServerSettings.Instance.Port}");

            //Clears any sessions left after previous close
            Console.WriteLine("Cleaning up old sessions..");
            CleanupOldSessions();
            BlendCache.CleanupIncoming();

            //RenderNode Server
            Server = new RenderServer(ServerSettings.Instance.Port, ServerSettings.Instance.BroadcastPort, true);

            Server.Start();
            Console.WriteLine("Server Started");
            Console.WriteLine($"Other machines need to reach TCP {ServerSettings.Instance.Port} (and UDP {ServerSettings.Instance.BroadcastPort} for discovery).");
            if (OperatingSystem.IsWindows())
                Console.WriteLine("If nodes can't connect, have an admin double-click \"Allow BlendFarm through Firewall.bat\" in this folder once. Updates keep the permission.");


            CheckForUpdateInBackground();

            //ReadLines in main loop removed for deployment as this can freeze background threads under specific conditions
            while (true)
                Thread.Sleep(500);

            Server.Stop();
        }

        private static string FormatVersion(Version v) => $"{v.Major}.{v.Minor}.{Math.Max(0, v.Build)}";

        /// <summary>
        /// "--update": install the latest GitHub release over this folder and restart.
        /// The exe keeps its path, so Windows Firewall keeps allowing it.
        /// </summary>
        private static void RunUpdate(string[] args)
        {
            try
            {
                Console.WriteLine("Checking GitHub for a newer version...");
                AppUpdater.UpdateInfo info = AppUpdater.CheckAsync(AppUpdater.AssetPrefixServer, AppUpdater.CurrentVersion(typeof(Program).Assembly)).GetAwaiter().GetResult();
                if (!info.IsNewer)
                {
                    Console.WriteLine($"Already up to date (latest release is {info.TagName ?? "unknown"}). Starting normally.");
                    AppUpdater.Restart(args);
                    return;
                }
                if (!info.CanInstall)
                {
                    Console.WriteLine($"{info.TagName} has no download for {AppUpdater.CurrentRuntimeId()}. Get it from {info.ReleaseUrl}");
                    AppUpdater.Restart(args);
                    return;
                }
                AppUpdater.InstallAsync(info, log: Console.WriteLine).GetAwaiter().GetResult();
                Console.WriteLine("Restarting...");
                AppUpdater.Restart(args);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Update failed: {ex.Message}");
                Console.WriteLine("The current version is unchanged. Starting it again...");
                try { AppUpdater.Restart(args); } catch { }
            }
        }

        private static void CheckForUpdateInBackground()
        {
            Task.Run(async () =>
            {
                try
                {
                    AppUpdater.UpdateInfo info = await AppUpdater.CheckAsync(AppUpdater.AssetPrefixServer, AppUpdater.CurrentVersion(typeof(Program).Assembly));
                    if (info.CanInstall)
                    {
                        Console.WriteLine($"*** BlendFarm Server {info.TagName} is available. ***");
                        Console.WriteLine(OperatingSystem.IsWindows()
                            ? "    Close this window and double-click \"Update BlendFarm Server.bat\" to install it."
                            : $"    Stop the server and run it once with {AppUpdater.UpdateArg} to install it.");
                    }
                }
                catch { } //Offline: not worth a message
            });
        }

        /// <summary>
        /// Deletes the BlenderFiles directory, which is used for temporary file storage
        /// </summary>
        public static void CleanupOldSessions()
        {
            try
            {
                string path = SystemInfo.RelativeToApplicationDirectory(ServerSettings.Instance.BlenderFiles);
                if (Directory.Exists(path))
                    Directory.Delete(path, true);
            }
            catch { }
        }



        
        private class ConsoleRedirector : TextWriter
        {
            public override Encoding Encoding => Encoding.UTF8;

            private TextWriter _parent = null;

            public event Action<string> OnWrite;

            public ConsoleRedirector(TextWriter parent)
            {
                _parent = parent;
            }

            public override void Write(string value)
            {
                OnWrite?.Invoke(value);
                _parent?.Write(value);
            }
            public override void WriteLine(string value)
            {
                OnWrite?.Invoke(value);
                _parent?.WriteLine(value);
            }

            public override Task WriteAsync(string value)
            {
                OnWrite?.Invoke(value + "\n");
                return _parent?.WriteAsync(value);
            }
            public override Task WriteLineAsync(string value)
            {
                OnWrite?.Invoke(value + "\n");
                return _parent?.WriteLineAsync(value);
            }
        }

    }
}
