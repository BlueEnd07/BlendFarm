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
                new McpTool { Name = "bad_args", Description = "Rejects its arguments" }
            };
            public Task<McpToolResult> CallAsync(string name, JsonObject arguments, CancellationToken token)
            {
                Calls.Add((name, arguments));
                switch (name)
                {
                    case "echo": return Task.FromResult(McpToolResult.Text("echo:" + arguments["text"]));
                    case "fails": throw new InvalidOperationException("boom");
                    default: throw new ToolArgumentException("width must be at least 1");
                }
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
            Assert.AreEqual(3, tools.Count);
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
    }
}
