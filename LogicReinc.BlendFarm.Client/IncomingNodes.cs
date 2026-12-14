using LogicReinc.BlendFarm.Shared.Communication;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

namespace LogicReinc.BlendFarm.Client
{
    /// <summary>
    /// Receives render nodes running in "connect out" mode (see <see cref="IncomingNodeHandshake"/>).
    ///
    /// Such a node dials this PC, so it needs no firewall rule or admin rights itself. Each arriving
    /// connection is parked under the node's name until <see cref="RenderClient"/> takes it, which is what
    /// a normal node's Connect() does with a connection it opened itself. From there on everything
    /// (handshake, auth, sync, render, reconnect) works exactly the same.
    /// </summary>
    public static class IncomingNodes
    {
        /// <summary>Address given to nodes that connect in, e.g. "incoming:RENDER-PC2"</summary>
        public const string AddressPrefix = "incoming:";

        private static readonly object _lock = new object();
        private static readonly Dictionary<string, TcpClient> _parked = new Dictionary<string, TcpClient>(StringComparer.OrdinalIgnoreCase);
        private static readonly Dictionary<string, TaskCompletionSource<TcpClient>> _waiting = new Dictionary<string, TaskCompletionSource<TcpClient>>(StringComparer.OrdinalIgnoreCase);
        private static TcpListener _listener;

        /// <summary>
        /// A node connected in: (node name, its IP address, picked up) where picked up means a pending Connect()
        /// already took the connection; otherwise it's parked until the next Connect()
        /// </summary>
        public static event Action<string, string, bool> OnNodeArrived;

        public static bool Listening => _listener != null;
        public static int Port { get; private set; }

        public static bool IsIncoming(string address)
            => address != null && address.StartsWith(AddressPrefix, StringComparison.OrdinalIgnoreCase);

        public static string NameOf(string address)
            => IsIncoming(address) ? address.Substring(AddressPrefix.Length) : null;

        public static string AddressFor(string nodeName) => AddressPrefix + IncomingNodeHandshake.Sanitize(nodeName);

        /// <summary>
        /// Starts listening for nodes on all network interfaces. Throws if the port is taken.
        /// </summary>
        public static void Start(int port, IPAddress bindAddress = null)
        {
            lock (_lock)
            {
                if (_listener != null)
                    return;
                TcpListener listener = new TcpListener(bindAddress ?? IPAddress.Any, port);
                listener.Start();
                _listener = listener;
                Port = port;
                Thread thread = new Thread(() => AcceptLoop(listener)) { IsBackground = true, Name = "IncomingNodes" };
                thread.Start();
            }
        }

        public static void Stop()
        {
            lock (_lock)
            {
                try { _listener?.Stop(); } catch { }
                _listener = null;
                foreach (TcpClient parked in _parked.Values)
                    try { parked.Close(); } catch { }
                _parked.Clear();
            }
        }

        private static void AcceptLoop(TcpListener listener)
        {
            while (true)
            {
                TcpClient socket;
                try
                {
                    socket = listener.AcceptTcpClient();
                }
                catch (Exception)
                {
                    //Stopped (or the listener broke): nothing more to accept
                    lock (_lock)
                        if (_listener == listener)
                            _listener = null;
                    return;
                }
                _ = Task.Run(() => HandleArrival(socket));
            }
        }

        private static async Task HandleArrival(TcpClient socket)
        {
            string name;
            string ip = (socket.Client.RemoteEndPoint as IPEndPoint)?.Address.ToString() ?? "?";
            try
            {
                //Anything that doesn't send the handshake within 10s isn't a BlendFarm node
                Task<string> read = IncomingNodeHandshake.ReadLineAsync(socket.GetStream(), CancellationToken.None);
                if (await Task.WhenAny(read, Task.Delay(10000)) != read)
                    throw new TimeoutException("no handshake");
                if (!IncomingNodeHandshake.TryParse(await read, out name))
                    throw new InvalidOperationException("not a BlendFarm node");
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Rejected incoming connection from {ip}: {ex.Message}");
                try { socket.Close(); } catch { }
                return;
            }

            Console.WriteLine($"Render node {name} connected in from {ip}");
            bool pickedUp = Deliver(name, socket);
            try { OnNodeArrived?.Invoke(name, ip, pickedUp); }
            catch (Exception ex) { Console.WriteLine($"Incoming node handler failed: {ex.Message}"); }
        }

        /// <summary>Hands the connection to whoever waits for this node, or parks it until someone asks</summary>
        internal static bool Deliver(string name, TcpClient socket)
        {
            TcpClient replaced = null;
            lock (_lock)
            {
                if (_waiting.TryGetValue(name, out var waiter))
                {
                    _waiting.Remove(name);
                    if (waiter.TrySetResult(socket))
                        return true;
                }
                //The node only redials after losing its previous connection, so an older parked one is dead
                if (_parked.TryGetValue(name, out replaced))
                    _parked.Remove(name);
                _parked[name] = socket;
            }
            try { replaced?.Close(); } catch { }
            return false;
        }

        /// <summary>
        /// The connection from node <paramref name="name"/>: the parked one, or the next one to arrive within the timeout.
        /// </summary>
        public static async Task<TcpClient> TakeAsync(string name, TimeSpan timeout)
        {
            TaskCompletionSource<TcpClient> waiter;
            lock (_lock)
            {
                if (_parked.TryGetValue(name, out TcpClient parked))
                {
                    _parked.Remove(name);
                    return parked;
                }
                if (_listener == null)
                    throw new InvalidOperationException("This PC isn't accepting nodes that connect in (turned off in settings, or the port is in use)");
                //Only one waiter per node; a newer Connect() replaces an older one
                if (_waiting.TryGetValue(name, out var older))
                    older.TrySetCanceled();
                waiter = new TaskCompletionSource<TcpClient>(TaskCreationOptions.RunContinuationsAsynchronously);
                _waiting[name] = waiter;
            }

            if (await Task.WhenAny(waiter.Task, Task.Delay(timeout)) == waiter.Task)
                return await waiter.Task;

            lock (_lock)
            {
                if (_waiting.TryGetValue(name, out var current) && current == waiter)
                    _waiting.Remove(name);
            }
            //Arrived at the last moment: put it back for the next attempt
            if (waiter.Task.Status == TaskStatus.RanToCompletion)
                Deliver(name, waiter.Task.Result);
            waiter.TrySetCanceled();
            throw new TimeoutException($"{name} hasn't connected to this PC yet");
        }

        /// <summary>Nodes that connected in but haven't been picked up yet</summary>
        public static string[] ParkedNames()
        {
            lock (_lock)
                return _parked.Keys.ToArray();
        }

        /// <summary>This PC's IPv4 addresses, to tell nodes where to connect</summary>
        public static string[] LocalAddresses()
        {
            try
            {
                return Dns.GetHostEntry(Dns.GetHostName()).AddressList
                    .Where(x => x.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(x))
                    .Select(x => x.ToString())
                    .ToArray();
            }
            catch
            {
                return new string[0];
            }
        }
    }
}
