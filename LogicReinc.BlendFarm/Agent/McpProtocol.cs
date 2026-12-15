using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace LogicReinc.BlendFarm.Agent
{
    /// <summary>A tool offered to AI agents over MCP.</summary>
    public class McpTool
    {
        public string Name { get; set; }
        public string Title { get; set; }
        public string Description { get; set; }
        /// <summary>JSON Schema of the arguments (an object schema)</summary>
        public JsonObject InputSchema { get; set; }
        /// <summary>The tool only reads state</summary>
        public bool ReadOnly { get; set; }
        /// <summary>The tool can throw work away (cancel, remove)</summary>
        public bool Destructive { get; set; }

        public JsonObject ToJson()
        {
            return new JsonObject
            {
                ["name"] = Name,
                ["title"] = Title ?? Name,
                ["description"] = Description,
                ["inputSchema"] = InputSchema?.DeepClone() ?? new JsonObject { ["type"] = "object", ["properties"] = new JsonObject() },
                ["annotations"] = new JsonObject
                {
                    ["title"] = Title ?? Name,
                    ["readOnlyHint"] = ReadOnly,
                    ["destructiveHint"] = Destructive,
                    ["openWorldHint"] = false
                }
            };
        }
    }

    /// <summary>What a tool call returns: text and/or images, and whether it failed.</summary>
    public class McpToolResult
    {
        public List<JsonObject> Content { get; } = new List<JsonObject>();
        public bool IsError { get; set; }

        private static readonly JsonSerializerOptions _jsonOptions = new JsonSerializerOptions
        {
            WriteIndented = true,
            //Agents read this text: keep quotes, apostrophes and accents readable instead of \u0027
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
            DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
        };

        public static McpToolResult Text(string text)
        {
            McpToolResult result = new McpToolResult();
            result.AddText(text);
            return result;
        }
        public static McpToolResult Error(string text)
        {
            McpToolResult result = Text(text);
            result.IsError = true;
            return result;
        }
        /// <summary>A result whose text is the given value as indented JSON</summary>
        public static McpToolResult Json(object value) => Text(ToJsonText(value));

        public static string ToJsonText(object value)
        {
            if (value is JsonNode node)
                return node.ToJsonString(_jsonOptions);
            return JsonSerializer.Serialize(value, value?.GetType() ?? typeof(object), _jsonOptions);
        }

        public McpToolResult AddText(string text)
        {
            Content.Add(new JsonObject { ["type"] = "text", ["text"] = text ?? "" });
            return this;
        }
        public McpToolResult AddImage(byte[] data, string mimeType)
        {
            Content.Add(new JsonObject { ["type"] = "image", ["data"] = Convert.ToBase64String(data), ["mimeType"] = mimeType });
            return this;
        }

        public JsonObject ToJson()
        {
            JsonArray content = new JsonArray();
            foreach (JsonObject item in Content)
                content.Add(item.DeepClone());
            return new JsonObject { ["content"] = content, ["isError"] = IsError };
        }
    }

    /// <summary>Lists and runs the tools behind an <see cref="McpProtocol"/>.</summary>
    public interface IMcpToolHost
    {
        IReadOnlyList<McpTool> Tools { get; }
        Task<McpToolResult> CallAsync(string name, JsonObject arguments, CancellationToken token);
    }

    /// <summary>
    /// A tool's arguments were wrong. Reported to the agent as a failed tool call (so it can correct itself),
    /// not as a protocol error.
    /// </summary>
    public class ToolArgumentException : Exception
    {
        public ToolArgumentException(string message) : base(message) { }
    }

    /// <summary>A resource (readable data) offered to AI agents over MCP.</summary>
    public class McpResource
    {
        public string Uri { get; set; }
        public string Name { get; set; }
        public string Title { get; set; }
        public string Description { get; set; }
        public string MimeType { get; set; } = "application/json";

        public JsonObject ToJson() => new JsonObject
        {
            ["uri"] = Uri,
            ["name"] = Name,
            ["title"] = Title ?? Name,
            ["description"] = Description,
            ["mimeType"] = MimeType
        };
    }

    /// <summary>A family of resources addressed by an RFC 6570 URI template, e.g. blendfarm://jobs/{job_id}</summary>
    public class McpResourceTemplate
    {
        public string UriTemplate { get; set; }
        public string Name { get; set; }
        public string Title { get; set; }
        public string Description { get; set; }
        public string MimeType { get; set; } = "application/json";

        public JsonObject ToJson() => new JsonObject
        {
            ["uriTemplate"] = UriTemplate,
            ["name"] = Name,
            ["title"] = Title ?? Name,
            ["description"] = Description,
            ["mimeType"] = MimeType
        };
    }

    /// <summary>A tool host that also offers resources (resources/list, resources/read).</summary>
    public interface IMcpResourceHost
    {
        IReadOnlyList<McpResource> Resources { get; }
        IReadOnlyList<McpResourceTemplate> ResourceTemplates { get; }
        /// <summary>The resource's text and MIME type; throws <see cref="McpResourceNotFoundException"/> for an unknown URI</summary>
        Task<(string Text, string MimeType)> ReadResourceAsync(string uri, CancellationToken token);
    }

    public class McpResourceNotFoundException : Exception
    {
        public McpResourceNotFoundException(string uri) : base($"Resource not found: {uri}") { }
    }

    /// <summary>
    /// Progress of the tool call that is running on this async flow, sent to the agent as notifications/progress
    /// when it asked for progress (a progressToken in the request's _meta) and the transport can stream.
    /// Tools call <see cref="Report"/>; it does nothing when nobody listens.
    /// </summary>
    public sealed class McpProgress
    {
        private static readonly AsyncLocal<McpProgress> _current = new AsyncLocal<McpProgress>();
        public static McpProgress Current
        {
            get => _current.Value;
            internal set => _current.Value = value;
        }

        /// <summary>Least time between two notifications, unless the message changes</summary>
        public static TimeSpan MinInterval { get; set; } = TimeSpan.FromSeconds(1);

        private readonly JsonNode _token;
        private readonly Func<string, Task> _send;
        private readonly object _lock = new object();
        private double _last = double.NegativeInfinity;
        private string _lastMessage;
        private DateTime _lastSent = DateTime.MinValue;

        internal McpProgress(JsonNode token, Func<string, Task> send)
        {
            _token = token;
            _send = send;
        }

        /// <summary>Reports progress (must grow; equal or smaller values are dropped) out of total, with an optional message</summary>
        public static void Report(double progress, double? total = null, string message = null) => Current?.Send(progress, total, message);

        private void Send(double progress, double? total, string message)
        {
            JsonObject parameters;
            lock (_lock)
            {
                if (progress <= _last && message == _lastMessage)
                    return;
                if (progress <= _last)
                {
                    //The spec wants progress to grow with every notification: a new message at the same point
                    //nudges it up a hair, unless that would pass the total (then the message is dropped)
                    progress = _last + 1e-6;
                    if (total.HasValue && progress > total.Value)
                        return;
                }
                bool final = total.HasValue && progress >= total.Value;
                if (!final && message == _lastMessage && DateTime.UtcNow - _lastSent < MinInterval)
                    return;
                _last = progress;
                _lastMessage = message;
                _lastSent = DateTime.UtcNow;
                parameters = new JsonObject { ["progressToken"] = _token.DeepClone(), ["progress"] = Math.Round(progress, 6) };
                if (total.HasValue)
                    parameters["total"] = total.Value;
                if (!string.IsNullOrEmpty(message))
                    parameters["message"] = message;
            }
            string notification = new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["method"] = "notifications/progress",
                ["params"] = parameters
            }.ToJsonString(McpProtocol.WireOptions);
            try
            {
                _send(notification).GetAwaiter().GetResult();
            }
            catch
            {
                //The agent hung up; the tool keeps running
            }
        }
    }

    /// <summary>
    /// Model Context Protocol (JSON-RPC 2.0) message handling, independent of the transport.
    /// Supports tools (with progress notifications) and, when the host offers them, resources.
    /// </summary>
    public class McpProtocol
    {
        /// <summary>Protocol revisions this server speaks, newest first</summary>
        public static readonly string[] SupportedVersions = { "2025-11-25", "2025-06-18", "2025-03-26", "2024-11-05" };

        public const string ServerName = "blendfarm";
        public const string ServerTitle = "BlendFarm";

        public const int ParseError = -32700;
        public const int InvalidRequest = -32600;
        public const int MethodNotFound = -32601;
        public const int InvalidParams = -32602;
        public const int InternalError = -32603;
        public const int ResourceNotFound = -32002;

        //Messages are JSON-RPC over loopback/stdio, never embedded in HTML: no need to escape <, >, & or non-ASCII
        internal static readonly JsonSerializerOptions WireOptions = new JsonSerializerOptions
        {
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        };

        private readonly IMcpToolHost _host;
        public string Instructions { get; set; }
        public string Version { get; set; }

        public McpProtocol(IMcpToolHost host, string version = null, string instructions = null)
        {
            _host = host ?? throw new ArgumentNullException(nameof(host));
            Version = version ?? typeof(McpProtocol).Assembly.GetName().Version?.ToString() ?? "0.0.0";
            Instructions = instructions;
        }

        /// <summary>
        /// Handles one JSON-RPC message (or batch) and returns the response text,
        /// or null when nothing is to be sent back (notifications and responses).
        /// With <paramref name="notify"/>, a tool call that carries a progressToken sends notifications/progress
        /// through it while it runs (the transport streams them before the response).
        /// </summary>
        public async Task<string> HandleAsync(string message, CancellationToken token = default, Func<string, Task> notify = null)
        {
            JsonNode parsed;
            try
            {
                parsed = JsonNode.Parse(message);
            }
            catch (JsonException ex)
            {
                return ErrorResponse(null, ParseError, "Parse error: " + ex.Message).ToJsonString(WireOptions);
            }

            if (parsed is JsonArray batch)
            {
                if (batch.Count == 0)
                    return ErrorResponse(null, InvalidRequest, "Empty batch").ToJsonString(WireOptions);
                JsonArray responses = new JsonArray();
                foreach (JsonNode entry in batch.ToList())
                {
                    JsonObject response = await HandleSingleAsync(entry, token, notify);
                    if (response != null)
                        responses.Add(response);
                }
                return responses.Count == 0 ? null : responses.ToJsonString(WireOptions);
            }

            return (await HandleSingleAsync(parsed, token, notify))?.ToJsonString(WireOptions);
        }

        private async Task<JsonObject> HandleSingleAsync(JsonNode node, CancellationToken token, Func<string, Task> notify)
        {
            if (!(node is JsonObject request))
                return ErrorResponse(null, InvalidRequest, "Request must be a JSON object");

            JsonNode id = request["id"]?.DeepClone();
            string method = (request["method"] as JsonValue)?.TryGetValue(out string m) == true ? m : null;
            bool isNotification = !request.ContainsKey("id");

            //A response to something we sent: we never send requests, so there's nothing to do
            if (method == null)
                return isNotification ? null : ErrorResponse(id, InvalidRequest, "Missing method");

            if (isNotification)
                return null; //notifications/initialized, notifications/cancelled, ...

            JsonObject parameters = request["params"] as JsonObject ?? new JsonObject();
            try
            {
                switch (method)
                {
                    case "initialize":
                        return Response(id, Initialize(parameters));
                    case "ping":
                        return Response(id, new JsonObject());
                    case "tools/list":
                        JsonArray tools = new JsonArray();
                        foreach (McpTool tool in _host.Tools)
                            tools.Add(tool.ToJson());
                        return Response(id, new JsonObject { ["tools"] = tools });
                    case "tools/call":
                        return await CallTool(id, parameters, token, notify);
                    case "resources/list":
                        JsonArray resources = new JsonArray();
                        if (_host is IMcpResourceHost listHost)
                            foreach (McpResource resource in listHost.Resources)
                                resources.Add(resource.ToJson());
                        return Response(id, new JsonObject { ["resources"] = resources });
                    case "resources/templates/list":
                        JsonArray templates = new JsonArray();
                        if (_host is IMcpResourceHost templateHost)
                            foreach (McpResourceTemplate template in templateHost.ResourceTemplates)
                                templates.Add(template.ToJson());
                        return Response(id, new JsonObject { ["resourceTemplates"] = templates });
                    case "resources/read":
                        return await ReadResource(id, parameters, token);
                    case "prompts/list":
                        return Response(id, new JsonObject { ["prompts"] = new JsonArray() });
                    case "logging/setLevel":
                        return Response(id, new JsonObject());
                    default:
                        return ErrorResponse(id, MethodNotFound, $"Method not found: {method}");
                }
            }
            catch (Exception ex)
            {
                return ErrorResponse(id, InternalError, ex.Message);
            }
        }

        private JsonObject Initialize(JsonObject parameters)
        {
            string requested = (parameters["protocolVersion"] as JsonValue)?.TryGetValue(out string v) == true ? v : null;
            string version = SupportedVersions.Contains(requested) ? requested : SupportedVersions[0];
            JsonObject result = new JsonObject
            {
                ["protocolVersion"] = version,
                ["capabilities"] = new JsonObject
                {
                    ["tools"] = new JsonObject { ["listChanged"] = false }
                },
                ["serverInfo"] = new JsonObject
                {
                    ["name"] = ServerName,
                    ["title"] = ServerTitle,
                    ["version"] = Version
                }
            };
            if (_host is IMcpResourceHost)
                result["capabilities"]["resources"] = new JsonObject { ["subscribe"] = false, ["listChanged"] = false };
            if (!string.IsNullOrEmpty(Instructions))
                result["instructions"] = Instructions;
            return result;
        }

        private async Task<JsonObject> ReadResource(JsonNode id, JsonObject parameters, CancellationToken token)
        {
            string uri = (parameters["uri"] as JsonValue)?.TryGetValue(out string u) == true ? u : null;
            if (string.IsNullOrEmpty(uri))
                return ErrorResponse(id, InvalidParams, "Missing uri");
            if (!(_host is IMcpResourceHost host))
                return ErrorResponse(id, ResourceNotFound, $"Resource not found: {uri}");
            try
            {
                (string text, string mimeType) = await host.ReadResourceAsync(uri, token);
                return Response(id, new JsonObject
                {
                    ["contents"] = new JsonArray(new JsonObject { ["uri"] = uri, ["mimeType"] = mimeType, ["text"] = text ?? "" })
                });
            }
            catch (McpResourceNotFoundException ex)
            {
                JsonObject error = ErrorResponse(id, ResourceNotFound, ex.Message);
                error["error"]["data"] = new JsonObject { ["uri"] = uri };
                return error;
            }
            catch (ToolArgumentException ex)
            {
                return ErrorResponse(id, InternalError, ex.Message);
            }
        }

        private async Task<JsonObject> CallTool(JsonNode id, JsonObject parameters, CancellationToken token, Func<string, Task> notify)
        {
            string name = (parameters["name"] as JsonValue)?.TryGetValue(out string n) == true ? n : null;
            if (string.IsNullOrEmpty(name))
                return ErrorResponse(id, InvalidParams, "Missing tool name");
            if (!_host.Tools.Any(x => x.Name == name))
                return ErrorResponse(id, InvalidParams, $"Unknown tool: {name}");

            JsonNode argumentsNode = parameters["arguments"];
            if (argumentsNode != null && !(argumentsNode is JsonObject))
                return ErrorResponse(id, InvalidParams, "Tool arguments must be an object");
            JsonObject arguments = (JsonObject)argumentsNode?.DeepClone() ?? new JsonObject();

            JsonNode progressToken = (parameters["_meta"] as JsonObject)?["progressToken"];
            McpProgress previous = McpProgress.Current;
            if (notify != null && progressToken is JsonValue)
                McpProgress.Current = new McpProgress(progressToken.DeepClone(), notify);
            else
                McpProgress.Current = null;

            McpToolResult result;
            try
            {
                result = await _host.CallAsync(name, arguments, token) ?? McpToolResult.Text("");
            }
            catch (ToolArgumentException ex)
            {
                result = McpToolResult.Error(ex.Message);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                result = McpToolResult.Error($"{name} failed: {ex.Message}");
            }
            finally
            {
                McpProgress.Current = previous;
            }
            return Response(id, result.ToJson());
        }

        private static JsonObject Response(JsonNode id, JsonNode result)
        {
            return new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["result"] = result };
        }
        private static JsonObject ErrorResponse(JsonNode id, int code, string message)
        {
            return new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = id,
                ["error"] = new JsonObject { ["code"] = code, ["message"] = message }
            };
        }

        /// <summary>Whether the message is a single tools/call that asks for progress (a progressToken in params._meta)</summary>
        public static bool WantsProgress(string message)
        {
            try
            {
                return JsonNode.Parse(message) is JsonObject obj &&
                    (obj["method"] as JsonValue)?.TryGetValue(out string method) == true && method == "tools/call" &&
                    obj.ContainsKey("id") &&
                    ((obj["params"] as JsonObject)?["_meta"] as JsonObject)?["progressToken"] is JsonValue;
            }
            catch
            {
                return false;
            }
        }

        /// <summary>The JSON-RPC method of a message, or null (batches, responses, invalid JSON)</summary>
        public static string PeekMethod(string message)
        {
            try
            {
                return JsonNode.Parse(message) is JsonObject obj && (obj["method"] as JsonValue)?.TryGetValue(out string method) == true ? method : null;
            }
            catch
            {
                return null;
            }
        }
    }
}
