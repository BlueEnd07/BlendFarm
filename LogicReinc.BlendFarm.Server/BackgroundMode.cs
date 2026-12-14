using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;

namespace LogicReinc.BlendFarm.Server
{
    /// <summary>
    /// "--background": run without a console window. The process starts a copy of itself with no window
    /// and exits; the copy writes its output to <see cref="LogFileName"/> next to the exe instead.
    /// Also keeps a single server per folder, so a Startup shortcut and a manual start can't both run.
    /// </summary>
    public static class BackgroundMode
    {
        public const string Arg = "--background";
        private const string ChildArg = "--background-child";
        public const string LogFileName = "BlendFarmServer.log";
        private const long MaxLogBytes = 5 * 1024 * 1024;

        private static Mutex _instance;

        /// <summary>This process is the windowless copy</summary>
        public static bool IsBackground { get; private set; }

        public static bool IsChild(string[] args) => args.Contains(ChildArg);

        /// <summary>
        /// Starts the windowless copy when "--background" was given. Returns true when this process must exit.
        /// Not for "--update": the update runs in the visible window and restarts in the background afterwards.
        /// </summary>
        public static bool TryDetach(string[] args)
        {
            if (!args.Contains(Arg) || args.Contains(ChildArg) || args.Contains(AppUpdater.UpdateArg))
                return false;
            //Shell start with a hidden window: unlike a direct start, it hands over none of this process's
            //console/pipe handles, so the window or script that started us can close right away
            //(On Linux/macOS a shell start means "open with the default app", so start it directly there)
            bool windows = OperatingSystem.IsWindows();
            ProcessStartInfo psi = new ProcessStartInfo(Environment.ProcessPath)
            {
                UseShellExecute = windows,
                WindowStyle = ProcessWindowStyle.Hidden,
                CreateNoWindow = !windows,
                WorkingDirectory = AppContext.BaseDirectory
            };
            foreach (string arg in args)
                psi.ArgumentList.Add(arg);
            psi.ArgumentList.Add(ChildArg);
            Process.Start(psi);
            Console.WriteLine($"BlendFarm Server is now running in the background. Output goes to {LogFileName}.");
            return true;
        }

        /// <summary>
        /// For the windowless copy: send all console output to the log file (rotated at 5 MB). Call before anything is written.
        /// </summary>
        public static void StartLogging()
        {
            IsBackground = true;
            try
            {
                string path = Path.Combine(PortableData.Root, LogFileName);
                if (File.Exists(path) && new FileInfo(path).Length > MaxLogBytes)
                    File.Move(path, path + ".1", true);
                StreamWriter file = new StreamWriter(new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete))
                {
                    AutoFlush = true
                };
                TextWriter writer = TextWriter.Synchronized(new TimestampWriter(file));
                Console.SetOut(writer);
                Console.SetError(writer);
                Console.WriteLine($"===== Started in the background ({DateTime.Now:yyyy-MM-dd HH:mm:ss}) =====");
            }
            catch
            {
                //No log is better than not running
            }
        }

        /// <summary>
        /// Processes started by this one (restart after an update, relocation) stay windowless too
        /// </summary>
        public static void ApplyTo(ProcessStartInfo psi)
        {
            if (IsBackground)
                psi.CreateNoWindow = true;
        }

        /// <summary>
        /// Only one BlendFarm Server per folder. False when one is already running from this folder.
        /// </summary>
        public static bool TryClaimSingleInstance()
        {
            string dir = Path.GetFullPath(AppContext.BaseDirectory).TrimEnd('\\', '/').ToLowerInvariant();
            string hash;
            using (SHA256 sha = SHA256.Create())
                hash = Convert.ToHexString(sha.ComputeHash(Encoding.UTF8.GetBytes(dir))).Substring(0, 16);
            _instance = new Mutex(true, $"Local\\BlendFarmServer-{hash}", out bool created);
            if (!created)
            {
                try
                {
                    //The other one may have just been closed (or crashed) and the OS not released it yet
                    created = _instance.WaitOne(TimeSpan.FromSeconds(3));
                }
                catch (AbandonedMutexException)
                {
                    created = true;
                }
            }
            return created;
        }

        /// <summary>Puts the time in front of every line in the log</summary>
        private class TimestampWriter : TextWriter
        {
            private readonly TextWriter _inner;
            private bool _lineStart = true;
            public TimestampWriter(TextWriter inner) => _inner = inner;
            public override Encoding Encoding => _inner.Encoding;

            public override void Write(char value)
            {
                if (_lineStart && value != '\n' && value != '\r')
                {
                    _inner.Write(DateTime.Now.ToString("HH:mm:ss "));
                    _lineStart = false;
                }
                _inner.Write(value);
                if (value == '\n')
                    _lineStart = true;
            }
            public override void Write(string value)
            {
                if (value == null)
                    return;
                foreach (char c in value)
                    Write(c);
            }
            public override void WriteLine(string value)
            {
                Write(value);
                Write(Environment.NewLine);
            }
            public override void Flush() => _inner.Flush();
        }
    }
}
