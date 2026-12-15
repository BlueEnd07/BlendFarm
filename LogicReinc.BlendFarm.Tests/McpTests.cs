using LogicReinc.BlendFarm.Agent;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace LogicReinc.BlendFarm.Tests
{
    /// <summary>The MCP endpoint for AI agents: protocol, loopback HTTP transport and the tool catalogue.</summary>
    [TestClass]
    public class McpTests
    {
        private class FakeHost : IMcpToolHost
        {
            public List<(string Name, JsonObject Args)> Calls { get; } = new List<(string, JsonObject)>();
            public IReadOnlyList<McpTool> Tools { get; } = new List<McpTool>
            {
                new McpTool { Name = "echo", Description = "Echoes", InputSchema = new JsonObject { ["type"] = "object", ["properties"] = new JsonObject() }, ReadOnly = true },
                new McpTool { Name = "fails", Description = "Throws" },
                new McpTool { Name = "bad_args", Description = "Rejects its arguments" },
                new McpTool { Name = "slow", Description = "Reports progress" }
            };
            public Task<McpToolResult> CallAsync(string name, JsonObject arguments, CancellationToken token)
            {
                Calls.Add((name, arguments));
                switch (name)
                {
                    case "echo": return Task.FromResult(McpToolResult.Text("echo:" + arguments["text"]));
                    case "fails": throw new InvalidOperationException("boom");
                    case "slow":
                        McpProgress.Report(1, 3, "one");
                        McpProgress.Report(1, 3, "one"); //a repeat is dropped
                        McpProgress.Report(2, 3, "two");
                        McpProgress.Report(3, 3, "three");
                        McpProgress.Report(3, 3, "finished"); //would pass the total: dropped
                        return Task.FromResult(McpToolResult.Text("done"));
                    default: throw new ToolArgumentException("width must be at least 1");
                }
            }
        }

        private class FakeResourceHost : FakeHost, IMcpResourceHost
        {
            public IReadOnlyList<McpResource> Resources { get; } = new List<McpResource> { new McpResource { Uri = "test://a", Name = "a" } };
            public IReadOnlyList<McpResourceTemplate> ResourceTemplates { get; } = new List<McpResourceTemplate> { new McpResourceTemplate { UriTemplate = "test://items/{id}", Name = "item" } };
            public Task<(string Text, string MimeType)> ReadResourceAsync(string uri, CancellationToken token)
            {
                if (uri == "test://a")
                    return Task.FromResult(("{\"a\":1}", "application/json"));
                if (uri == "test://broken")
                    throw new ToolArgumentException("not running");
                throw new McpResourceNotFoundException(uri);
            }
        }

        private static JsonObject Call(McpProtocol protocol, string json)
        {
            string reply = protocol.HandleAsync(json).GetAwaiter().GetResult();
            return reply == null ? null : (JsonObject)JsonNode.Parse(reply);
        }

        [TestMethod]
        public void Initialize_NegotiatesVersion()
        {
            McpProtocol protocol = new McpProtocol(new FakeHost(), "1.2.3", "Use it well");
            JsonObject reply = Call(protocol, @"{""jsonrpc"":""2.0"",""id"":1,""method"":""initialize"",""params"":{""protocolVersion"":""2025-06-18"",""capabilities"":{},""clientInfo"":{""name"":""test"",""version"":""1""}}}");
            Assert.AreEqual(1, (int)reply["id"]);
            Assert.AreEqual("2025-06-18", (string)reply["result"]["protocolVersion"]);
            Assert.AreEqual("blendfarm", (string)reply["result"]["serverInfo"]["name"]);
            Assert.AreEqual("1.2.3", (string)reply["result"]["serverInfo"]["version"]);
            Assert.AreEqual("Use it well", (string)reply["result"]["instructions"]);
            Assert.IsNotNull(reply["result"]["capabilities"]["tools"]);

            //An unknown revision gets the newest one we speak
            reply = Call(protocol, @"{""jsonrpc"":""2.0"",""id"":""a"",""method"":""initialize"",""params"":{""protocolVersion"":""1999-01-01""}}");
            Assert.AreEqual(McpProtocol.SupportedVersions[0], (string)reply["result"]["protocolVersion"]);
            Assert.AreEqual("a", (string)reply["id"]);
        }

        [TestMethod]
        public void Notifications_GetNoReply()
        {
            McpProtocol protocol = new McpProtocol(new FakeHost());
            Assert.IsNull(Call(protocol, @"{""jsonrpc"":""2.0"",""method"":""notifications/initialized""}"));
            Assert.IsNull(Call(protocol, @"{""jsonrpc"":""2.0"",""method"":""notifications/cancelled"",""params"":{""requestId"":3}}"));
        }

        [TestMethod]
        public void ToolsList_HasSchemasAndAnnotations()
        {
            McpProtocol protocol = new McpProtocol(new FakeHost());
            JsonObject reply = Call(protocol, @"{""jsonrpc"":""2.0"",""id"":2,""method"":""tools/list""}");
            JsonArray tools = (JsonArray)reply["result"]["tools"];
            Assert.AreEqual(4, tools.Count);
            Assert.AreEqual("echo", (string)tools[0]["name"]);
            Assert.AreEqual("object", (string)tools[0]["inputSchema"]["type"]);
            Assert.IsTrue((bool)tools[0]["annotations"]["readOnlyHint"]);
            //A tool without a schema still gets a valid empty object schema
            Assert.AreEqual("object", (string)tools[1]["inputSchema"]["type"]);
        }

        [TestMethod]
        public void ToolsCall_ResultsAndErrors()
        {
            FakeHost host = new FakeHost();
            McpProtocol protocol = new McpProtocol(host);

            JsonObject reply = Call(protocol, @"{""jsonrpc"":""2.0"",""id"":3,""method"":""tools/call"",""params"":{""name"":""echo"",""arguments"":{""text"":""hi""}}}");
            Assert.IsFalse((bool)reply["result"]["isError"]);
            Assert.AreEqual("echo:hi", (string)reply["result"]["content"][0]["text"]);

            //Failures inside a tool are tool results the agent can read, not protocol errors
            reply = Call(protocol, @"{""jsonrpc"":""2.0"",""id"":4,""method"":""tools/call"",""params"":{""name"":""fails""}}");
            Assert.IsTrue((bool)reply["result"]["isError"]);
            StringAssert.Contains((string)reply["result"]["content"][0]["text"], "boom");
            reply = Call(protocol, @"{""jsonrpc"":""2.0"",""id"":5,""method"":""tools/call"",""params"":{""name"":""bad_args"",""arguments"":{}}}");
            Assert.IsTrue((bool)reply["result"]["isError"]);
            Assert.AreEqual("width must be at least 1", (string)reply["result"]["content"][0]["text"]);

            //Unknown tools and bad requests are protocol errors
            reply = Call(protocol, @"{""jsonrpc"":""2.0"",""id"":6,""method"":""tools/call"",""params"":{""name"":""nope""}}");
            Assert.AreEqual(McpProtocol.InvalidParams, (int)reply["error"]["code"]);
            reply = Call(protocol, @"{""jsonrpc"":""2.0"",""id"":7,""method"":""tools/call"",""params"":{""name"":""echo"",""arguments"":[1]}}");
            Assert.AreEqual(McpProtocol.InvalidParams, (int)reply["error"]["code"]);
            reply = Call(protocol, @"{""jsonrpc"":""2.0"",""id"":8,""method"":""does/not/exist""}");
            Assert.AreEqual(McpProtocol.MethodNotFound, (int)reply["error"]["code"]);
            reply = Call(protocol, "{not json");
            Assert.AreEqual(McpProtocol.ParseError, (int)reply["error"]["code"]);

            Assert.AreEqual(3, host.Calls.Count);
        }

        [TestMethod]
        public void Progress_SentOnlyWhenAskedFor()
        {
            McpProtocol protocol = new McpProtocol(new FakeHost());
            List<string> sent = new List<string>();
            string withToken = @"{""jsonrpc"":""2.0"",""id"":1,""method"":""tools/call"",""params"":{""name"":""slow"",""_meta"":{""progressToken"":""p1""}}}";
            string reply = protocol.HandleAsync(withToken, default, x => { sent.Add(x); return Task.CompletedTask; }).GetAwaiter().GetResult();
            Assert.AreEqual("done", (string)JsonNode.Parse(reply)["result"]["content"][0]["text"]);
            Assert.AreEqual(3, sent.Count);
            JsonNode first = JsonNode.Parse(sent[0]);
            Assert.AreEqual("notifications/progress", (string)first["method"]);
            Assert.AreEqual("p1", (string)first["params"]["progressToken"]);
            Assert.AreEqual(1, (double)first["params"]["progress"]);
            Assert.AreEqual(3, (double)first["params"]["total"]);
            Assert.AreEqual("one", (string)first["params"]["message"]);
            Assert.AreEqual("three", (string)JsonNode.Parse(sent[2])["params"]["message"]);
            Assert.IsTrue(McpProtocol.WantsProgress(withToken));

            //No token, or no way to send: nothing is sent and nothing breaks
            sent.Clear();
            protocol.HandleAsync(@"{""jsonrpc"":""2.0"",""id"":2,""method"":""tools/call"",""params"":{""name"":""slow""}}", default, x => { sent.Add(x); return Task.CompletedTask; }).GetAwaiter().GetResult();
            Assert.AreEqual(0, sent.Count);
            Assert.AreEqual("done", (string)Call(protocol, withToken)["result"]["content"][0]["text"]);
            Assert.IsNull(McpProgress.Current);
        }

        [TestMethod]
        public void Resources_ListReadAndErrors()
        {
            McpProtocol protocol = new McpProtocol(new FakeResourceHost());
            JsonObject init = Call(protocol, @"{""jsonrpc"":""2.0"",""id"":1,""method"":""initialize"",""params"":{}}");
            Assert.IsNotNull(init["result"]["capabilities"]["resources"]);

            JsonObject list = Call(protocol, @"{""jsonrpc"":""2.0"",""id"":2,""method"":""resources/list""}");
            Assert.AreEqual("test://a", (string)list["result"]["resources"][0]["uri"]);
            JsonObject templates = Call(protocol, @"{""jsonrpc"":""2.0"",""id"":3,""method"":""resources/templates/list""}");
            Assert.AreEqual("test://items/{id}", (string)templates["result"]["resourceTemplates"][0]["uriTemplate"]);

            JsonObject read = Call(protocol, @"{""jsonrpc"":""2.0"",""id"":4,""method"":""resources/read"",""params"":{""uri"":""test://a""}}");
            Assert.AreEqual("{\"a\":1}", (string)read["result"]["contents"][0]["text"]);
            Assert.AreEqual("test://a", (string)read["result"]["contents"][0]["uri"]);

            JsonObject missing = Call(protocol, @"{""jsonrpc"":""2.0"",""id"":5,""method"":""resources/read"",""params"":{""uri"":""test://zzz""}}");
            Assert.AreEqual(McpProtocol.ResourceNotFound, (int)missing["error"]["code"]);
            JsonObject broken = Call(protocol, @"{""jsonrpc"":""2.0"",""id"":6,""method"":""resources/read"",""params"":{""uri"":""test://broken""}}");
            Assert.AreEqual("not running", (string)broken["error"]["message"]);

            //A host without resources doesn't advertise them
            JsonObject plain = Call(new McpProtocol(new FakeHost()), @"{""jsonrpc"":""2.0"",""id"":1,""method"":""initialize"",""params"":{}}");
            Assert.IsNull(plain["result"]["capabilities"]["resources"]);
        }

        [TestMethod]
        public void Batch_RepliesToRequestsOnly()
        {
            McpProtocol protocol = new McpProtocol(new FakeHost());
            string reply = protocol.HandleAsync(@"[{""jsonrpc"":""2.0"",""id"":1,""method"":""ping""},{""jsonrpc"":""2.0"",""method"":""notifications/initialized""}]").GetAwaiter().GetResult();
            JsonArray replies = (JsonArray)JsonNode.Parse(reply);
            Assert.AreEqual(1, replies.Count);
            Assert.AreEqual(1, (int)replies[0]["id"]);
        }

        [TestMethod]
        public void ImageResult_IsBase64Content()
        {
            McpToolResult result = McpToolResult.Text("x").AddImage(new byte[] { 1, 2, 3 }, "image/png");
            JsonObject json = result.ToJson();
            Assert.AreEqual("image", (string)json["content"][1]["type"]);
            Assert.AreEqual("AQID", (string)json["content"][1]["data"]);
            Assert.AreEqual("image/png", (string)json["content"][1]["mimeType"]);
        }

        #region HTTP transport

        private static int FreePort()
        {
            TcpListener listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;
            listener.Stop();
            return port;
        }

        [TestMethod]
        public async Task Http_PostAnd202AndKeepAlive()
        {
            using McpHttpServer server = new McpHttpServer(new McpProtocol(new FakeHost()), 0);
            server.Start();
            using HttpClient http = new HttpClient();

            HttpResponseMessage response = await http.PostAsync(server.Endpoint,
                new StringContent(@"{""jsonrpc"":""2.0"",""id"":1,""method"":""tools/call"",""params"":{""name"":""echo"",""arguments"":{""text"":""över""}}}", Encoding.UTF8, "application/json"));
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            Assert.AreEqual("application/json", response.Content.Headers.ContentType.MediaType);
            JsonNode body = JsonNode.Parse(await response.Content.ReadAsStringAsync());
            Assert.AreEqual("echo:över", (string)body["result"]["content"][0]["text"]);

            //Same connection, a notification: 202 with no body
            response = await http.PostAsync(server.Endpoint, new StringContent(@"{""jsonrpc"":""2.0"",""method"":""notifications/initialized""}", Encoding.UTF8, "application/json"));
            Assert.AreEqual(HttpStatusCode.Accepted, response.StatusCode);

            response = await http.GetAsync(server.Endpoint);
            Assert.AreEqual(HttpStatusCode.MethodNotAllowed, response.StatusCode);
            response = await http.GetAsync($"http://127.0.0.1:{server.Port}/health");
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            response = await http.GetAsync($"http://127.0.0.1:{server.Port}/other");
            Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
        }

        [TestMethod]
        public async Task Http_LocalhostNameWorks()
        {
            using McpHttpServer server = new McpHttpServer(new McpProtocol(new FakeHost()), 0);
            server.Start();
            using HttpClient http = new HttpClient();
            HttpResponseMessage response = await http.PostAsync($"http://localhost:{server.Port}/mcp",
                new StringContent(@"{""jsonrpc"":""2.0"",""id"":1,""method"":""ping""}", Encoding.UTF8, "application/json"));
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        }

        [TestMethod]
        public async Task Http_RefusesWebPages()
        {
            using McpHttpServer server = new McpHttpServer(new McpProtocol(new FakeHost()), 0);
            server.Start();
            using HttpClient http = new HttpClient();

            HttpRequestMessage fromWebsite = new HttpRequestMessage(HttpMethod.Post, server.Endpoint)
            {
                Content = new StringContent(@"{""jsonrpc"":""2.0"",""id"":1,""method"":""ping""}", Encoding.UTF8, "application/json")
            };
            fromWebsite.Headers.Add("Origin", "https://evil.example");
            Assert.AreEqual(HttpStatusCode.Forbidden, (await http.SendAsync(fromWebsite)).StatusCode);

            //DNS rebinding: a foreign name that resolves to 127.0.0.1
            HttpRequestMessage rebound = new HttpRequestMessage(HttpMethod.Post, server.Endpoint)
            {
                Content = new StringContent(@"{""jsonrpc"":""2.0"",""id"":1,""method"":""ping""}", Encoding.UTF8, "application/json")
            };
            rebound.Headers.Host = "evil.example:" + server.Port;
            Assert.AreEqual(HttpStatusCode.Forbidden, (await http.SendAsync(rebound)).StatusCode);

            HttpRequestMessage localPage = new HttpRequestMessage(HttpMethod.Post, server.Endpoint)
            {
                Content = new StringContent(@"{""jsonrpc"":""2.0"",""id"":1,""method"":""ping""}", Encoding.UTF8, "application/json")
            };
            localPage.Headers.Add("Origin", "http://localhost:6274");
            Assert.AreEqual(HttpStatusCode.OK, (await http.SendAsync(localPage)).StatusCode);
        }

        [TestMethod]
        public async Task Http_ChunkedBody()
        {
            using McpHttpServer server = new McpHttpServer(new McpProtocol(new FakeHost()), 0);
            server.Start();
            using TcpClient client = new TcpClient();
            await client.ConnectAsync(IPAddress.Loopback, server.Port);
            NetworkStream stream = client.GetStream();
            string json = @"{""jsonrpc"":""2.0"",""id"":9,""method"":""ping""}";
            string first = json.Substring(0, 10), rest = json.Substring(10);
            string request = "POST /mcp HTTP/1.1\r\nHost: 127.0.0.1\r\nContent-Type: application/json\r\nTransfer-Encoding: chunked\r\nConnection: close\r\n\r\n" +
                $"{first.Length:x}\r\n{first}\r\n{rest.Length:x}\r\n{rest}\r\n0\r\n\r\n";
            byte[] bytes = Encoding.ASCII.GetBytes(request);
            await stream.WriteAsync(bytes, 0, bytes.Length);
            string response = await new StreamReader(stream).ReadToEndAsync();
            StringAssert.StartsWith(response, "HTTP/1.1 200");
            StringAssert.Contains(response, @"""id"":9");
        }

        [TestMethod]
        public async Task Http_StreamsProgressAsEvents()
        {
            using McpHttpServer server = new McpHttpServer(new McpProtocol(new FakeHost()), 0);
            server.Start();
            using HttpClient http = new HttpClient();
            HttpRequestMessage request = new HttpRequestMessage(HttpMethod.Post, server.Endpoint)
            {
                Content = new StringContent(@"{""jsonrpc"":""2.0"",""id"":7,""method"":""tools/call"",""params"":{""name"":""slow"",""_meta"":{""progressToken"":5}}}", Encoding.UTF8, "application/json")
            };
            request.Headers.Accept.ParseAdd("application/json");
            request.Headers.Accept.ParseAdd("text/event-stream");
            HttpResponseMessage response = await http.SendAsync(request);
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            Assert.AreEqual("text/event-stream", response.Content.Headers.ContentType.MediaType);
            List<JsonNode> events = (await response.Content.ReadAsStringAsync())
                .Split("\n").Where(x => x.StartsWith("data: ")).Select(x => JsonNode.Parse(x.Substring(6))).ToList();
            Assert.AreEqual(4, events.Count);
            Assert.AreEqual("notifications/progress", (string)events[0]["method"]);
            Assert.AreEqual(5, (int)events[0]["params"]["progressToken"]);
            Assert.AreEqual(7, (int)events[3]["id"]);
            Assert.AreEqual("done", (string)events[3]["result"]["content"][0]["text"]);

            //Without text/event-stream in Accept the same call is plain JSON
            HttpResponseMessage plain = await http.PostAsync(server.Endpoint,
                new StringContent(@"{""jsonrpc"":""2.0"",""id"":8,""method"":""tools/call"",""params"":{""name"":""slow"",""_meta"":{""progressToken"":5}}}", Encoding.UTF8, "application/json"));
            Assert.AreEqual("application/json", plain.Content.Headers.ContentType.MediaType);
        }

        [TestMethod]
        public void Http_PortInUseFails()
        {
            using McpHttpServer first = new McpHttpServer(new McpProtocol(new FakeHost()), 0);
            first.Start();
            using McpHttpServer second = new McpHttpServer(new McpProtocol(new FakeHost()), first.Port);
            Assert.ThrowsException<SocketException>(() => second.Start());
        }

        [TestMethod]
        public void HostAndOriginChecks()
        {
            Assert.IsTrue(McpHttpServer.IsLocalHost("127.0.0.1:15180"));
            Assert.IsTrue(McpHttpServer.IsLocalHost("localhost"));
            Assert.IsTrue(McpHttpServer.IsLocalHost("[::1]:15180"));
            Assert.IsFalse(McpHttpServer.IsLocalHost("192.168.1.5:15180"));
            Assert.IsFalse(McpHttpServer.IsLocalHost("localhost.evil.com"));
            Assert.IsTrue(McpHttpServer.IsLocalOrigin("http://127.0.0.1:3000"));
            Assert.IsFalse(McpHttpServer.IsLocalOrigin("null"));
            Assert.IsFalse(McpHttpServer.IsLocalOrigin("http://localhost.evil.com"));
        }

        #endregion

        #region Tool catalogue

        [TestMethod]
        public void Catalogue_SchemasAreConsistent()
        {
            IReadOnlyList<McpTool> tools = AgentTools.Definitions;
            Assert.IsTrue(tools.Count >= 15);
            Assert.AreEqual(tools.Count, tools.Select(x => x.Name).Distinct().Count());
            foreach (McpTool tool in tools)
            {
                StringAssert.Matches(tool.Name, new System.Text.RegularExpressions.Regex("^[a-z_]+$"));
                Assert.IsFalse(string.IsNullOrWhiteSpace(tool.Description), tool.Name);
                Assert.AreEqual("object", (string)tool.InputSchema["type"], tool.Name);
                JsonObject properties = tool.InputSchema["properties"] as JsonObject;
                Assert.IsNotNull(properties, tool.Name);
                foreach (var property in properties)
                    Assert.IsNotNull(property.Value["type"], $"{tool.Name}.{property.Key}");
                if (tool.InputSchema["required"] is JsonArray required)
                    foreach (JsonNode name in required)
                        Assert.IsTrue(properties.ContainsKey((string)name), $"{tool.Name} requires missing {(string)name}");
            }
            JsonObject render = tools.First(x => x.Name == "render_image").InputSchema;
            Assert.IsTrue(((JsonObject)render["properties"]).ContainsKey("frame"));
            JsonObject animation = tools.First(x => x.Name == "render_animation").InputSchema;
            Assert.IsFalse(((JsonObject)animation["properties"]).ContainsKey("frame"));
            StringAssert.Contains((string)animation["properties"]["file_name"]["description"], "{scene}");
        }

        [TestMethod]
        public void OfflineCatalogue_ListsSameTools()
        {
            //What the bridge lists when BlendFarm isn't running must match the live list
            McpProtocol live = new McpProtocol(new AgentTools.LiveHost());
            JsonObject reply = Call(live, @"{""jsonrpc"":""2.0"",""id"":1,""method"":""tools/list""}");
            Assert.AreEqual(AgentTools.Definitions.Count, ((JsonArray)reply["result"]["tools"]).Count);
        }

        [TestMethod]
        public void LiveHost_WithoutWindow_ExplainsWhatToDo()
        {
            McpProtocol live = new McpProtocol(new AgentTools.LiveHost());
            JsonObject reply = Call(live, @"{""jsonrpc"":""2.0"",""id"":1,""method"":""tools/call"",""params"":{""name"":""list_jobs"",""arguments"":{}}}");
            Assert.IsTrue((bool)reply["result"]["isError"]);
            StringAssert.Contains((string)reply["result"]["content"][0]["text"], "BlendFarm");
        }

        [TestMethod]
        public void Catalogue_NewToolsAndResources()
        {
            IReadOnlyList<McpTool> tools = AgentTools.Definitions;
            foreach (string name in new[] { "list_presets", "save_preset", "delete_preset", "encode_video", "estimate_render", "render_folder" })
                Assert.IsTrue(tools.Any(x => x.Name == name), name);
            JsonObject folder = (JsonObject)tools.First(x => x.Name == "render_folder").InputSchema["properties"];
            Assert.IsFalse(folder.ContainsKey("blend_file"));
            Assert.IsTrue(folder.ContainsKey("folder") && folder.ContainsKey("preset") && folder.ContainsKey("frame_start"));
            Assert.AreEqual("folder", (string)tools.First(x => x.Name == "render_folder").InputSchema["required"][0]);
            JsonObject estimate = (JsonObject)tools.First(x => x.Name == "estimate_render").InputSchema["properties"];
            Assert.IsFalse(estimate.ContainsKey("wait_seconds"));
            Assert.IsTrue(estimate.ContainsKey("watts_per_node") && estimate.ContainsKey("blend_file"));
            Assert.IsTrue(tools.First(x => x.Name == "estimate_render").ReadOnly);

            foreach (McpResource resource in AgentTools.ResourceList)
                Assert.IsTrue(AgentTools.IsKnownResource(resource.Uri), resource.Uri);
            Assert.IsTrue(AgentTools.IsKnownResource("blendfarm://jobs/abc123"));
            Assert.IsFalse(AgentTools.IsKnownResource("blendfarm://jobs/"));
            Assert.IsFalse(AgentTools.IsKnownResource("blendfarm://secrets"));

            McpProtocol live = new McpProtocol(new AgentTools.LiveHost());
            JsonObject list = Call(live, @"{""jsonrpc"":""2.0"",""id"":1,""method"":""resources/list""}");
            Assert.AreEqual(AgentTools.ResourceList.Count, ((JsonArray)list["result"]["resources"]).Count);
            JsonObject unknown = Call(live, @"{""jsonrpc"":""2.0"",""id"":2,""method"":""resources/read"",""params"":{""uri"":""blendfarm://nope""}}");
            Assert.AreEqual(McpProtocol.ResourceNotFound, (int)unknown["error"]["code"]);
        }

        [TestMethod]
        public void Estimator_ScalesFromHistoryThenNodes()
        {
            var nodes = new List<RenderEstimator.NodeSpeed> { new RenderEstimator.NodeSpeed { PixelsPerMs = 50 }, new RenderEstimator.NodeSpeed { PixelsPerMs = 50, StartupMs = 2000 } };
            var history = new List<RenderEstimator.PastJob>
            {
                new RenderEstimator.PastJob { SameFile = false, Pixels = 1000000, Samples = 100, Frames = 1, Seconds = 999 },
                //This file: 1 MP at 64 samples took 32 s
                new RenderEstimator.PastJob { SameFile = true, Pixels = 1000000, Samples = 64, Frames = 1, Seconds = 32 }
            };

            //Twice the pixels, twice the samples, 10 frames: 4 x 10 x 32 s
            RenderEstimate same = RenderEstimator.Estimate(history, nodes, 2000000, 128, 10);
            Assert.AreEqual(1280, same.Seconds, 0.01);
            Assert.AreEqual("medium", same.Confidence);

            //Only other files: low confidence
            history.RemoveAt(1);
            RenderEstimate other = RenderEstimator.Estimate(history, nodes, 1000000, 100, 1);
            Assert.AreEqual(999, other.Seconds, 0.01);
            Assert.AreEqual("low", other.Confidence);

            //No history: node speed, 100 px/ms in total plus the average start-up
            RenderEstimate fromNodes = RenderEstimator.Estimate(null, nodes, 1000000, 64, 1);
            Assert.AreEqual(10 + 1, fromNodes.Seconds, 0.01);

            Assert.IsNull(RenderEstimator.Estimate(history, new List<RenderEstimator.NodeSpeed>(), 1000, 1, 1));
            Assert.IsNull(RenderEstimator.Estimate(null, new List<RenderEstimator.NodeSpeed> { new RenderEstimator.NodeSpeed() }, 1000, 1, 1));
        }

        [TestMethod]
        public void Estimator_ReadableDurations()
        {
            Assert.AreEqual("45 s", RenderEstimator.Readable(45));
            Assert.AreEqual("1 min", RenderEstimator.Readable(59.7));
            Assert.AreEqual("12 min", RenderEstimator.Readable(720));
            Assert.AreEqual("1 h", RenderEstimator.Readable(3599));
            Assert.AreEqual("1 h 20 min", RenderEstimator.Readable(4800));
            Assert.AreEqual("2 d 3 h", RenderEstimator.Readable(51 * 3600));
        }

        [TestMethod]
        public void Video_FindsFramesInNumberOrder()
        {
            string folder = Path.Combine(Path.GetTempPath(), "bf-frames-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(folder);
            try
            {
                foreach (string name in new[] { "shot_10.png", "shot_2.png", "shot_1.png", "other_1.jpg", "notes.txt", "shot.mp4" })
                    File.WriteAllText(Path.Combine(folder, name), "x");
                (List<string> frames, string stem) = AgentVideo.FindFrames(folder);
                CollectionAssert.AreEqual(new[] { "shot_1.png", "shot_2.png", "shot_10.png" }, frames.Select(Path.GetFileName).ToArray());
                Assert.AreEqual("shot", stem);
            }
            finally
            {
                Directory.Delete(folder, true);
            }
            Assert.AreEqual("shot", AgentVideo.StemFromPattern("shot_####.png"));
            Assert.IsNull(AgentVideo.StemFromPattern("####.png"));
            Assert.IsNull(AgentVideo.StemFromPattern("{scene}_####.png"));
        }

        [TestMethod]
        public void Folder_FindsBlendFilesOnly()
        {
            string folder = Path.Combine(Path.GetTempPath(), "bf-blends-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path.Combine(folder, "sub"));
            try
            {
                foreach (string name in new[] { "b.blend", "a.BLEND", "a.blend1", "readme.txt", Path.Combine("sub", "c.blend") })
                    File.WriteAllText(Path.Combine(folder, name), "x");
                CollectionAssert.AreEqual(new[] { "a.BLEND", "b.blend" }, AgentTools.FindBlendFiles(folder, false).Select(Path.GetFileName).ToArray());
                Assert.AreEqual(3, AgentTools.FindBlendFiles(folder, true).Count);
            }
            finally
            {
                Directory.Delete(folder, true);
            }
        }

        [TestMethod]
        public void FormatNames()
        {
            Assert.AreEqual("JPEG", AgentTools.NormalizeFormat("jpg"));
            Assert.AreEqual("JPEG", AgentTools.NormalizeFormat(".JPG"));
            Assert.AreEqual("OPEN_EXR", AgentTools.NormalizeFormat("exr"));
            Assert.AreEqual("PNG", AgentTools.NormalizeFormat("png"));
            Assert.AreEqual("TIFF", AgentTools.NormalizeFormat("tif"));
            Assert.IsNull(AgentTools.NormalizeFormat("gif"));
            Assert.IsNull(AgentTools.NormalizeFormat(""));
        }

        [TestMethod]
        public void SafeFileNames()
        {
            //# and {} would be read as frame number / token in output templates
            Assert.AreEqual("shot_1", AgentTools.SafeFileName("shot#1"));
            Assert.AreEqual("a_b_c_", AgentTools.SafeFileName("a#b{c}"));
            Assert.IsFalse(AgentTools.SafeFileName("x/y:z").IndexOfAny(Path.GetInvalidFileNameChars()) >= 0);
            Assert.AreEqual("render", AgentTools.SafeFileName(" "));
        }

        [TestMethod]
        public void PreviewEncoding()
        {
            using SkiaSharp.SKBitmap opaque = new SkiaSharp.SKBitmap(3000, 1500, SkiaSharp.SKColorType.Rgba8888, SkiaSharp.SKAlphaType.Premul);
            opaque.Erase(SkiaSharp.SKColors.Red);
            using SkiaSharp.SKBitmap fitted = AgentImages.Fit(opaque, 1024);
            Assert.AreEqual(1024, fitted.Width);
            Assert.AreEqual(512, fitted.Height);
            Assert.AreEqual("image/jpeg", AgentImages.Encode(fitted).MimeType);

            using SkiaSharp.SKBitmap clear = new SkiaSharp.SKBitmap(10, 10, SkiaSharp.SKColorType.Rgba8888, SkiaSharp.SKAlphaType.Premul);
            clear.Erase(SkiaSharp.SKColors.Transparent);
            Assert.AreEqual("image/png", AgentImages.Encode(clear).MimeType);
        }

        #endregion

        #region Blender link

        [TestMethod]
        public void Catalogue_RenderBlenderScene()
        {
            McpTool tool = AgentTools.Definitions.First(x => x.Name == "render_blender_scene");
            JsonObject properties = (JsonObject)tool.InputSchema["properties"];
            Assert.IsFalse(properties.ContainsKey("blend_file"));
            foreach (string name in new[] { "kind", "frame", "frame_start", "camera", "preset", "blender_port", "blender_scene", "save_folder", "encode_mp4" })
                Assert.IsTrue(properties.ContainsKey(name), name);
            Assert.IsNull(tool.InputSchema["required"]);
            StringAssert.Contains(AgentTools.Instructions, "render_blender_scene");
        }

        private static string WriteBlend(string folder)
        {
            Directory.CreateDirectory(folder);
            string file = Path.Combine(folder, "shot_blendfarm.blend");
            File.WriteAllText(file, "BLENDER");
            return file;
        }

        [TestMethod]
        public void BlenderLink_ParsesTheAddonsAnswer()
        {
            string folder = Path.Combine(Path.GetTempPath(), "bf_link_" + Guid.NewGuid().ToString("N"));
            try
            {
                string file = WriteBlend(folder);
                JsonObject scene = new JsonObject { ["blend_file"] = file, ["width"] = 1920, ["engine"] = "CYCLES" };
                string stdout = "some print from the scene\n" + BlenderLink.Marker + scene.ToJsonString() + "\n";
                JsonObject parsed = BlenderLink.ParseReply(new JsonObject
                {
                    ["status"] = "success",
                    ["result"] = new JsonObject { ["executed"] = true, ["result"] = stdout }
                });
                Assert.AreEqual(Path.GetFullPath(file), (string)parsed["blend_file"]);
                Assert.AreEqual(1920, (int)parsed["width"]);

                InvalidOperationException error = Assert.ThrowsException<InvalidOperationException>(() => BlenderLink.ParseReply(new JsonObject
                {
                    ["status"] = "error",
                    ["message"] = new JsonObject { ["exception_type"] = "RuntimeError", ["message"] = "Could not save", ["traceback"] = "..." }.ToJsonString()
                }));
                StringAssert.Contains(error.Message, "RuntimeError: Could not save");
                Assert.ThrowsException<InvalidOperationException>(() => BlenderLink.ParseReply(new JsonObject
                {
                    ["status"] = "success",
                    ["result"] = new JsonObject { ["executed"] = true, ["result"] = "no marker" }
                }));
                Assert.ThrowsException<ToolArgumentException>(() => BlenderLink.ValidateScene(new JsonObject { ["blend_file"] = Path.Combine(folder, "missing.blend") }));
                Assert.ThrowsException<ToolArgumentException>(() => BlenderLink.ValidateScene(new JsonObject { ["blend_file"] = Path.Combine(folder, "x.png") }));
            }
            finally
            {
                Directory.Delete(folder, true);
            }
        }

        [TestMethod]
        public void BlenderLink_TalksToTheAddonSocket()
        {
            string folder = Path.Combine(Path.GetTempPath(), "bf_link_" + Guid.NewGuid().ToString("N"));
            TcpListener listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            try
            {
                string file = WriteBlend(folder);
                int port = ((IPEndPoint)listener.LocalEndpoint).Port;
                string receivedCode = null;
                Task fakeBlender = Task.Run(async () =>
                {
                    using TcpClient client = await listener.AcceptTcpClientAsync();
                    NetworkStream stream = client.GetStream();
                    List<byte> bytes = new List<byte>();
                    byte[] buffer = new byte[65536];
                    JsonNode command = null;
                    while (command == null)
                    {
                        int read = await stream.ReadAsync(buffer, 0, buffer.Length);
                        bytes.AddRange(buffer.Take(read));
                        try { command = JsonNode.Parse(bytes.ToArray()); } catch (System.Text.Json.JsonException) { }
                    }
                    Assert.AreEqual("execute_code", (string)command["type"]);
                    receivedCode = (string)command["params"]["code"];
                    string stdout = BlenderLink.Marker + new JsonObject { ["blend_file"] = file, ["scene"] = "Scene" }.ToJsonString();
                    byte[] reply = Encoding.UTF8.GetBytes(new JsonObject { ["status"] = "success", ["result"] = new JsonObject { ["result"] = stdout } }.ToJsonString());
                    //In two parts, like a large answer
                    await stream.WriteAsync(reply, 0, 10);
                    await stream.FlushAsync();
                    await Task.Delay(50);
                    await stream.WriteAsync(reply, 10, reply.Length - 10);
                });

                JsonObject scene = BlenderLink.SaveOpenScene(port, "C:\\out \"q\"", CancellationToken.None).GetAwaiter().GetResult();
                fakeBlender.GetAwaiter().GetResult();
                Assert.AreEqual("Scene", (string)scene["scene"]);
                StringAssert.Contains(receivedCode, "save_as_mainfile");
                StringAssert.Contains(receivedCode, "\"C:\\\\out \\u0022q\\u0022\"");
                Assert.IsFalse(receivedCode.Contains("__FALLBACK__") || receivedCode.Contains("__OVERRIDE__"));
            }
            finally
            {
                listener.Stop();
                Directory.Delete(folder, true);
            }

            //Nothing listening: a clear instruction instead of a socket error
            TcpListener closed = new TcpListener(IPAddress.Loopback, 0);
            closed.Start();
            int freePort = ((IPEndPoint)closed.LocalEndpoint).Port;
            closed.Stop();
            ToolArgumentException missing = Assert.ThrowsException<ToolArgumentException>(() =>
                BlenderLink.SaveOpenScene(freePort, null, CancellationToken.None).GetAwaiter().GetResult());
            StringAssert.Contains(missing.Message, "Couldn't reach Blender");
        }

        [TestMethod]
        public void BlenderLink_EnginesAndVersions()
        {
            Assert.AreEqual(Shared.EngineType.Cycles, BlenderLink.MapEngine("CYCLES"));
            Assert.AreEqual(Shared.EngineType.Eevee, BlenderLink.MapEngine("BLENDER_EEVEE_NEXT"));
            Assert.AreEqual(Shared.EngineType.Eevee, BlenderLink.MapEngine("BLENDER_EEVEE"));
            Assert.IsNull(BlenderLink.MapEngine("BLENDER_WORKBENCH"));

            Assert.AreEqual((4, 2), BlenderLink.ParseVersion("blender-4.2.3"));
            Assert.AreEqual((5, 1), BlenderLink.ParseVersion("5.1.0 Alpha"));
            Assert.IsNotNull(BlenderLink.VersionWarning("5.1.0", "blender-4.2.3"));
            Assert.IsNotNull(BlenderLink.VersionWarning("4.5.1", "blender-4.2.3"));
            Assert.IsNull(BlenderLink.VersionWarning("4.2.1", "blender-4.2.3"));
            Assert.IsNull(BlenderLink.VersionWarning("4.1.0", "blender-4.2.3"));
            Assert.IsNull(BlenderLink.VersionWarning(null, "blender-4.2.3"));
        }

        #endregion
    }
}
