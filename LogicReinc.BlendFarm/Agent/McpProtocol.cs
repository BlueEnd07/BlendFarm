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

    /// <summary>
    /// Model Context Protocol (JSON-RPC 2.0) message handling, independent of the transport.
    /// Supports the tools capability: initialize, ping, tools/list and tools/call.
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
        /// </summary>
        public async Task<string> HandleAsync(string message, CancellationToken token = default)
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
                    JsonObject response = await HandleSingleAsync(entry, token);
                    if (response != null)
                        responses.Add(response);
                }
                return responses.Count == 0 ? null : responses.ToJsonString(WireOptions);
            }

            return (await HandleSingleAsync(parsed, token))?.ToJsonString(WireOptions);
        }

        private async Task<JsonObject> HandleSingleAsync(JsonNode node, CancellationToken token)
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
                        return await CallTool(id, parameters, token);
                    case "resources/list":
                        return Response(id, new JsonObject { ["resources"] = new JsonArray() });
                    case "resources/templates/list":
                        return Response(id, new JsonObject { ["resourceTemplates"] = new JsonArray() });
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
            if (!string.IsNullOrEmpty(Instructions))
                result["instructions"] = Instructions;
            return result;
        }

        private async Task<JsonObject> CallTool(JsonNode id, JsonObject parameters, CancellationToken token)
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
