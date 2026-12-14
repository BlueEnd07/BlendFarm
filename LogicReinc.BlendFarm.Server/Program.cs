using LogicReinc.BlendFarm.Shared.Communication;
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
            //"--background": start a windowless copy of this server and exit
            if (BackgroundMode.TryDetach(args))
                return;
            //The windowless copy writes to BlendFarmServer.log instead of a console
            if (BackgroundMode.IsChild(args))
                BackgroundMode.StartLogging();
            StartIntercepting();
            //Waits for the old process after a self-update and removes its leftover files
            bool updateRequested = args.Contains(AppUpdater.UpdateArg);
            //Saves/clears the main PC address first, so the checks below know the mode
            ApplyConnectToArgument(args);
            bool connectOut = !string.IsNullOrWhiteSpace(ServerSettings.Instance.ConnectTo);
            //Not allowed through the firewall here, but another BlendFarm Server folder is: run from there instead.
            //Connect-out mode opens no port, so the firewall doesn't matter for it.
            if (!updateRequested && !connectOut && FirewallReuse.TryRelocate(args, Console.WriteLine))
                return;
            args = AppUpdater.HandleStartup(args);
            Console.WriteLine($"BlendFarm Server v{FormatVersion(AppUpdater.CurrentVersion(typeof(Program).Assembly))}");
            //One server per folder: a Startup shortcut and a manual start must not both run
            if (!updateRequested && !BackgroundMode.TryClaimSingleInstance())
            {
                Console.WriteLine("BlendFarm Server is already running from this folder (maybe in the background).");
                Console.WriteLine("To stop the background one, double-click \"Run in background.bat\" and answer y.");
                if (!BackgroundMode.IsBackground)
                    Thread.Sleep(8000);
                return;
            }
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

            //"Connect out" mode: dial the main PC, open no port on this PC (no firewall rule, no admin)
            if (TryParseHostPort(ServerSettings.Instance.ConnectTo, IncomingNodeHandshake.DefaultPort, out string mainHost, out int mainPort))
            {
                string nodeName = string.IsNullOrWhiteSpace(ServerSettings.Instance.NodeName) ? Environment.MachineName : ServerSettings.Instance.NodeName;
                Server = new RenderServer(ServerSettings.Instance.Port, -1, true, IPAddress.Loopback);
                Server.StartOutgoing(mainHost, mainPort, nodeName);
                Console.WriteLine($"Connect-out mode: this node connects to the main PC at {mainHost}:{mainPort} as \"{IncomingNodeHandshake.Sanitize(nodeName)}\".");
                Console.WriteLine("No firewall rule or admin rights are needed on this PC. It appears in the main PC's node list by itself.");
                Console.WriteLine($"To go back to normal mode, run once with {ConnectToArg} off");
                CheckForUpdateInBackground();
                while (true)
                    Thread.Sleep(500);
            }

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

        public const string ConnectToArg = "--connect-to";

        /// <summary>
        /// "--connect-to 192.168.1.80" saves the main PC's address (so later starts need no argument),
        /// "--connect-to off" goes back to normal mode
        /// </summary>
        private static void ApplyConnectToArgument(string[] args)
        {
            int idx = Array.IndexOf(args, ConnectToArg);
            if (idx < 0)
                return;
            string value = idx + 1 < args.Length ? args[idx + 1].Trim() : "";
            bool off = value.Length == 0 || value.Equals("off", StringComparison.OrdinalIgnoreCase) || value.Equals("none", StringComparison.OrdinalIgnoreCase);
            if (!off && !TryParseHostPort(value, IncomingNodeHandshake.DefaultPort, out _, out _))
            {
                Console.WriteLine($"Ignoring {ConnectToArg} \"{value}\": expected an address like 192.168.1.80 or 192.168.1.80:15001");
                return;
            }
            ServerSettings.Instance.ConnectTo = off ? null : value;
            try
            {
                ServerSettings.Instance.Save();
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Couldn't save the main PC address: {ex.Message}");
            }
        }

        /// <summary>"host", "host:port" (IPv4 or name); false for empty or invalid</summary>
        public static bool TryParseHostPort(string value, int defaultPort, out string host, out int port)
        {
            host = null;
            port = defaultPort;
            if (string.IsNullOrWhiteSpace(value))
                return false;
            value = value.Trim();
            int colon = value.LastIndexOf(':');
            if (colon > 0 && value.IndexOf(':') == colon)
            {
                if (!int.TryParse(value.Substring(colon + 1), out port) || port <= 0 || port > 65535)
                    return false;
                value = value.Substring(0, colon);
            }
            if (value.Length == 0 || value.Any(c => char.IsWhiteSpace(c) || c == '/' || c == '\\'))
                return false;
            host = value;
            return true;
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
