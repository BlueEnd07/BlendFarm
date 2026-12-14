using LogicReinc.BlendFarm.Client;
using LogicReinc.BlendFarm.Server;
using LogicReinc.BlendFarm.Shared.Communication;
using LogicReinc.BlendFarm.Shared.Communication.RenderNode;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading.Tasks;

namespace LogicReinc.BlendFarm.Tests
{
    /// <summary>
    /// "Connect out" mode: the render node dials the main PC. Everything runs on loopback.
    /// </summary>
    [TestClass]
    public class IncomingNodeTests
    {
        private int _hubPort;
        private readonly ConcurrentQueue<(string name, bool pickedUp)> _arrivals = new ConcurrentQueue<(string, bool)>();
        private Action<string, string, bool> _handler;

        [TestInitialize]
        public void Setup()
        {
            _hubPort = FreePort();
            IncomingNodes.Start(_hubPort, IPAddress.Loopback);
            _handler = (name, ip, picked) => _arrivals.Enqueue((name, picked));
            IncomingNodes.OnNodeArrived += _handler;
        }

        [TestCleanup]
        public void Cleanup()
        {
            IncomingNodes.OnNodeArrived -= _handler;
            IncomingNodes.Stop();
        }

        private sealed class PreparedNode : RenderNode
        {
            public string PreparedVersion;
            public override Task<PrepareResponse> PrepareVersion(string version)
            {
                PreparedVersion = version;
                UpdatePreparedStatus(true);
                return Task.FromResult(new PrepareResponse { Success = true });
            }
        }

        private static int FreePort()
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;
            listener.Stop();
            return port;
        }

        private static async Task WaitUntil(Func<bool> condition, int milliseconds = 15000)
        {
            var deadline = DateTime.UtcNow.AddMilliseconds(milliseconds);
            while (!condition() && DateTime.UtcNow < deadline) await Task.Delay(50);
            Assert.IsTrue(condition(), "Condition did not become true before timeout");
        }

        private RenderServer StartNode(string name)
        {
            //Same as the server's connect-out mode: no listening port, dial the main PC
            var server = new RenderServer(FreePort(), -1, true, IPAddress.Loopback);
            server.StartOutgoing("127.0.0.1", _hubPort, name);
            return server;
        }

        [TestMethod]
        public void Handshake_RoundTripsAndSanitizes()
        {
            string line = Encoding.UTF8.GetString(IncomingNodeHandshake.Build("RENDER-PC2")).TrimEnd('\n');
            Assert.IsTrue(IncomingNodeHandshake.TryParse(line, out string name));
            Assert.AreEqual("RENDER-PC2", name);
            Assert.AreEqual("badname", IncomingNodeHandshake.Sanitize("bad|na:me\r"));
            Assert.AreEqual("Node", IncomingNodeHandshake.Sanitize("  "));
            Assert.IsFalse(IncomingNodeHandshake.TryParse("GET / HTTP/1.1", out _));
        }

        [TestMethod]
        public void ConnectTo_AddressParsing()
        {
            Assert.IsTrue(Program.TryParseHostPort("192.168.1.80", 15001, out string host, out int port));
            Assert.AreEqual(("192.168.1.80", 15001), (host, port));
            Assert.IsTrue(Program.TryParseHostPort(" main-pc:16000 ", 15001, out host, out port));
            Assert.AreEqual(("main-pc", 16000), (host, port));
            Assert.IsFalse(Program.TryParseHostPort("", 15001, out _, out _));
            Assert.IsFalse(Program.TryParseHostPort("1.2.3.4:99999", 15001, out _, out _));
            Assert.IsFalse(Program.TryParseHostPort("http://x", 15001, out _, out _));
        }

        [TestMethod]
        public void IncomingAddress_HasItsOwnWaitingMessage()
        {
            Assert.AreEqual(NodeConnectionPolicy.WaitingForIncomingMessage,
                NodeConnectionPolicy.DescribeFailure(new TimeoutException(), IncomingNodes.AddressFor("pc2")));
            Assert.AreEqual("pc2", IncomingNodes.NameOf(IncomingNodes.AddressFor("pc2")));
        }

        [TestMethod]
        public async Task NodeConnectsOut_IsParked_ThenConnectsLikeANormalNode()
        {
            var server = StartNode("render-pc2");
            var node = new PreparedNode { Name = "render-pc2", Address = IncomingNodes.AddressFor("render-pc2") };
            try
            {
                await WaitUntil(() => _arrivals.Any(a => a.name == "render-pc2"));
                Assert.IsFalse(_arrivals.First().pickedUp, "nobody was waiting, so it's parked");
                CollectionAssert.Contains(IncomingNodes.ParkedNames(), "render-pc2");

                await node.ConnectAndPrepare("4.2.0");
                Assert.IsTrue(node.Connected);
                Assert.AreEqual(Environment.MachineName, node.ComputerName, "real protocol traffic over the node's own connection");
                Assert.AreEqual("4.2.0", node.PreparedVersion);
                Assert.AreEqual(0, IncomingNodes.ParkedNames().Length);
            }
            finally { node.Disconnect(); server.Stop(); }
        }

        [TestMethod]
        public async Task ConnectWaits_ForANodeThatDialsInLater()
        {
            var node = new PreparedNode { Name = "late-pc", Address = IncomingNodes.AddressFor("late-pc") };
            RenderServer server = null;
            try
            {
                Task connecting = node.Connect();
                await Task.Delay(1500);
                Assert.IsFalse(connecting.IsCompleted);
                server = StartNode("late-pc");
                await connecting;
                Assert.IsTrue(node.Connected);
                await WaitUntil(() => _arrivals.Any(a => a.name == "late-pc"));
                Assert.IsTrue(_arrivals.First(a => a.name == "late-pc").pickedUp);
            }
            finally { node.Disconnect(); server?.Stop(); }
        }

        [TestMethod]
        public async Task NodeRestart_ReconnectsByItself()
        {
            var server = StartNode("restart-pc");
            var node = new PreparedNode { Name = "restart-pc", Address = IncomingNodes.AddressFor("restart-pc") };
            node.ConfigureReconnect(true, () => "v1");
            try
            {
                await WaitUntil(() => IncomingNodes.ParkedNames().Contains("restart-pc"));
                await node.ConnectAndPrepare("v1");
                Assert.IsTrue(node.Connected);

                server.Stop();
                await WaitUntil(() => !node.Connected);
                server = StartNode("restart-pc");
                await WaitUntil(() => node.Connected && node.IsPrepared, 30000);
            }
            finally { node.Disconnect(); server.Stop(); }
        }

        [TestMethod]
        public async Task NoNode_TimesOutWithAClearMessage()
        {
            var node = new RenderNode { Name = "ghost", Address = IncomingNodes.AddressFor("ghost") };
            Exception error = null;
            try { await node.Connect(); }
            catch (Exception ex) { error = ex; }
            Assert.IsNotNull(error);
            Assert.AreEqual(NodeConnectionPolicy.WaitingForIncomingMessage, NodeConnectionPolicy.DescribeFailure(error, node.Address));
        }

        [TestMethod]
        public async Task SomethingElseConnecting_IsRejected()
        {
            using (var stranger = new TcpClient())
            {
                await stranger.ConnectAsync(IPAddress.Loopback, _hubPort);
                byte[] junk = Encoding.UTF8.GetBytes("GET / HTTP/1.1\r\n\r\n");
                await stranger.GetStream().WriteAsync(junk, 0, junk.Length);
                await Task.Delay(500);
            }
            Assert.AreEqual(0, IncomingNodes.ParkedNames().Length);
            Assert.AreEqual(0, _arrivals.Count);
        }
    }
}
