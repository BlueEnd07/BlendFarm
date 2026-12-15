using LogicReinc.BlendFarm.Server;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace LogicReinc.BlendFarm.Agent
{
    /// <summary>
    /// "LogicReinc.BlendFarm --mcp": an MCP server over stdin/stdout for agents that launch MCP servers as a command
    /// (Claude Desktop, Claude Code, Hermes, ...). It forwards every message to the BlendFarm app that is running on
    /// this computer. When a tool is called and BlendFarm isn't running, it starts BlendFarm first.
    /// Listing the tools never starts BlendFarm, so an agent connecting at startup doesn't open the app.
    /// </summary>
    public static class McpStdioBridge
    {
        private static readonly TimeSpan StartupWait = TimeSpan.FromSeconds(60);

        public static int Run(string[] args)
        {
            //stdout carries the protocol: anything else that writes to the console goes to stderr
            Stream rawStdout = Console.OpenStandardOutput();
            Console.SetOut(Console.Error);
            StreamWriter output = new StreamWriter(rawStdout, new UTF8Encoding(false)) { AutoFlush = true, NewLine = "\n" };
            object outputLock = new object();

            int port = GetArgInt(args, "--port") ?? ReadConfiguredPort();
            bool allowLaunch = !args.Contains("--no-launch");
            Bridge bridge = new Bridge(port, allowLaunch);

            StreamReader input = new StreamReader(Console.OpenStandardInput(), new UTF8Encoding(false));
            List<Task> pending = new List<Task>();
            string line;
            while ((line = input.ReadLine()) != null)
            {
                if (string.IsNullOrWhiteSpace(line))
                    continue;
                string message = line;
                //Messages run side by side, so a long wait_for_job doesn't hold up a ping
                void Emit(string reply)
                {
                    if (string.IsNullOrWhiteSpace(reply))
                        return;
                    reply = reply.Replace("\r", "").Replace("\n", "");
                    lock (outputLock)
                        output.WriteLine(reply);
                }
                Task task = Task.Run(async () => Emit(await bridge.Forward(message, Emit)));
                lock (pending)
                {
                    pending.RemoveAll(x => x.IsCompleted);
                    pending.Add(task);
                }
            }
            Task[] remaining;
            lock (pending)
                remaining = pending.ToArray();
            Task.WaitAll(remaining, TimeSpan.FromSeconds(5));
            return 0;
        }

        private class Bridge
        {
            private readonly HttpClient _http = new HttpClient() { Timeout = TimeSpan.FromHours(1) };
            private readonly string _endpoint;
            private readonly bool _allowLaunch;
            private readonly McpProtocol _offline;
            private readonly SemaphoreSlim _launchLock = new SemaphoreSlim(1, 1);
            private bool _launched;

            public Bridge(int port, bool allowLaunch)
            {
                _endpoint = $"http://127.0.0.1:{port}/mcp";
                _allowLaunch = allowLaunch;
                _offline = new McpProtocol(new OfflineToolHost(port), null, AgentTools.Instructions);
            }

            /// <summary>
            /// Sends the message to BlendFarm and returns the reply. Messages streamed before the reply
            /// (progress notifications) go to <paramref name="emit"/> as they arrive.
            /// </summary>
            public async Task<string> Forward(string message, Action<string> emit)
            {
                string method = McpProtocol.PeekMethod(message);
                //Only using a tool or reading data is worth starting BlendFarm for
                bool mayLaunch = method == "tools/call" || method == "resources/read";

                (bool reached, string reply) = await TryPost(message, emit);
                if (reached)
                    return reply;

                if (mayLaunch && _allowLaunch && await EnsureRunning())
                {
                    (reached, reply) = await TryPost(message, emit);
                    if (reached)
                        return reply;
                }
                return await _offline.HandleAsync(message);
            }

            private async Task<(bool, string)> TryPost(string message, Action<string> emit)
            {
                try
                {
                    using (StringContent content = new StringContent(message, Encoding.UTF8, "application/json"))
                    using (HttpRequestMessage request = new HttpRequestMessage(HttpMethod.Post, _endpoint) { Content = content })
                    {
                        request.Headers.Accept.ParseAdd("application/json");
                        request.Headers.Accept.ParseAdd("text/event-stream");
                        using (HttpResponseMessage response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead))
                        {
                            if ((int)response.StatusCode == 202)
                                return (true, null);
                            if (response.IsSuccessStatusCode && response.Content.Headers.ContentType?.MediaType == "text/event-stream")
                            {
                                await ReadEvents(await response.Content.ReadAsStreamAsync(), emit);
                                return (true, null);
                            }
                            string body = await response.Content.ReadAsStringAsync();
                            if (!response.IsSuccessStatusCode)
                                return (false, null);
                            return (true, string.IsNullOrWhiteSpace(body) ? null : body);
                        }
                    }
                }
                catch (HttpRequestException)
                {
                    return (false, null);
                }
                catch (TaskCanceledException)
                {
                    return (false, null);
                }
            }

            /// <summary>Passes on the data of every server-sent event, as it arrives</summary>
            internal static async Task ReadEvents(Stream stream, Action<string> emit)
            {
                using (StreamReader reader = new StreamReader(stream, new UTF8Encoding(false)))
                {
                    StringBuilder data = new StringBuilder();
                    string line;
                    while ((line = await reader.ReadLineAsync()) != null)
                    {
                        if (line.Length == 0)
                        {
                            if (data.Length > 0)
                                emit(data.ToString());
                            data.Clear();
                        }
                        else if (line.StartsWith("data:"))
                        {
                            if (data.Length > 0)
                                data.Append('\n');
                            data.Append(line.Substring(line.StartsWith("data: ") ? 6 : 5));
                        }
                    }
                    if (data.Length > 0)
                        emit(data.ToString());
                }
            }

            private async Task<bool> IsUp()
            {
                try
                {
                    using (CancellationTokenSource cts = new CancellationTokenSource(TimeSpan.FromSeconds(2)))
                    using (HttpResponseMessage response = await _http.GetAsync(_endpoint.Replace("/mcp", "/health"), cts.Token))
                        return response.IsSuccessStatusCode;
                }
                catch
                {
                    return false;
                }
            }

            private async Task<bool> EnsureRunning()
            {
                await _launchLock.WaitAsync();
                try
                {
                    if (await IsUp())
                        return true;
                    if (!_launched)
                    {
                        _launched = true;
                        if (!LaunchApp())
                            return false;
                    }
                    DateTime until = DateTime.UtcNow + StartupWait;
                    while (DateTime.UtcNow < until)
                    {
                        if (await IsUp())
                            return true;
                        await Task.Delay(500);
                    }
                    return false;
                }
                finally
                {
                    _launchLock.Release();
                }
            }
        }

        /// <summary>Starts the BlendFarm app (this executable without --mcp), detached from this process' console.</summary>
        public static bool LaunchApp()
        {
            try
            {
                string exe = Environment.ProcessPath;
                if (string.IsNullOrEmpty(exe))
                    return false;
                ProcessStartInfo info = new ProcessStartInfo(exe)
                {
                    WorkingDirectory = Path.GetDirectoryName(exe)
                };
                if (OperatingSystem.IsWindows())
                {
                    //Own console window, so the app's output never reaches the agent's pipe
                    info.UseShellExecute = true;
                }
                else
                {
                    info.UseShellExecute = false;
                    info.RedirectStandardOutput = true;
                    info.RedirectStandardError = true;
                    info.RedirectStandardInput = true;
                }
                Process process = Process.Start(info);
                if (process != null && !info.UseShellExecute)
                {
                    process.OutputDataReceived += (_, __) => { };
                    process.ErrorDataReceived += (_, __) => { };
                    process.BeginOutputReadLine();
                    process.BeginErrorReadLine();
                }
                return process != null;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"Failed to start BlendFarm: {ex.Message}");
                return false;
            }
        }

        private static int? GetArgInt(string[] args, string name)
        {
            int index = Array.IndexOf(args, name);
            if (index >= 0 && index + 1 < args.Length && int.TryParse(args[index + 1], out int value))
                return value;
            return null;
        }

        /// <summary>The agent port from the client settings, read without loading (and re-saving) them</summary>
        public static int ReadConfiguredPort()
        {
            try
            {
                string path = AppPaths.Resolve("ClientSettings");
                if (File.Exists(path) && JsonNode.Parse(File.ReadAllText(path)) is JsonObject settings &&
                    settings["AgentApiPort"] is JsonValue value && value.TryGetValue(out int port) && port > 0 && port < 65536)
                    return port;
            }
            catch { }
            return BlendFarmSettings.DefaultAgentApiPort;
        }

        /// <summary>Answers for a BlendFarm that isn't running: the tool list, and a clear error for every call.</summary>
        private class OfflineToolHost : IMcpToolHost, IMcpResourceHost
        {
            private readonly int _port;
            public OfflineToolHost(int port) { _port = port; }
            public IReadOnlyList<McpTool> Tools => AgentTools.Definitions;
            public IReadOnlyList<McpResource> Resources => AgentTools.ResourceList;
            public IReadOnlyList<McpResourceTemplate> ResourceTemplates => AgentTools.ResourceTemplateList;
            public Task<(string Text, string MimeType)> ReadResourceAsync(string uri, CancellationToken token)
            {
                if (!AgentTools.IsKnownResource(uri))
                    throw new McpResourceNotFoundException(uri);
                throw new ToolArgumentException($"BlendFarm isn't running and couldn't be started (nothing answers on 127.0.0.1:{_port}).");
            }
            public Task<McpToolResult> CallAsync(string name, JsonObject arguments, CancellationToken token)
            {
                if (name == "get_status")
                    return Task.FromResult(McpToolResult.Json(new JsonObject
                    {
                        ["running"] = false,
                        ["message"] = $"BlendFarm isn't running (nothing answers on 127.0.0.1:{_port}). Start BlendFarm on this computer; any other tool call starts it automatically."
                    }));
                return Task.FromResult(McpToolResult.Error(
                    $"BlendFarm isn't running and couldn't be started (nothing answers on 127.0.0.1:{_port}). " +
                    "Start BlendFarm on this computer, and check that \"Agent access (MCP)\" is on and uses the same port."));
            }
        }
    }
}
