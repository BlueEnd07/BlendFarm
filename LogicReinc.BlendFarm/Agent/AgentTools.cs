using LogicReinc.BlendFarm.Client;
using LogicReinc.BlendFarm.Client.ImageTypes;
using LogicReinc.BlendFarm.Client.Tasks;
using LogicReinc.BlendFarm.Objects;
using LogicReinc.BlendFarm.Shared;
using LogicReinc.BlendFarm.Shared.Communication.RenderNode;
using LogicReinc.BlendFarm.Windows;
using SkiaSharp;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace LogicReinc.BlendFarm.Agent
{
    /// <summary>The BlendFarm tools offered to AI agents, and their implementation against the running app.</summary>
    public static class AgentTools
    {
        public const int MaxWaitSeconds = 900;

        public const string Instructions =
@"BlendFarm renders Blender .blend files across the computers (render nodes) on this network. It runs on the user's computer; file paths are paths on that computer.
Typical flow: get_status -> open_project (if BlendFarm is on its start screen) -> connect_nodes (if no node is connected) -> inspect_project (scenes, cameras, resolution, frame range) -> render_image or render_animation -> wait_for_job -> get_job with include_preview, or view_image.
Renders go into BlendFarm's render queue, which the user sees in the app: they run one after another. Settings you leave out come from the .blend file. Outputs default to Documents/BlendFarm Renders/<project>.";

        private const string NotReadyHint = "Blender is still being installed on the connected node(s) (list_nodes shows blender_ready). A job that starts before that fails with \"No ready nodes available\": then call retry_job.";

        private static readonly string[] Denoisers = { "Inherit", "None", "NLM", "OPTIX", "OPENIMAGEDENOISE" };

        public static IReadOnlyList<McpTool> Definitions { get; } = BuildDefinitions();

        private static McpTool Tool(string name, string title, string description, string schema, bool readOnly = false, bool destructive = false)
        {
            return new McpTool
            {
                Name = name,
                Title = title,
                Description = description,
                InputSchema = (JsonObject)JsonNode.Parse(schema),
                ReadOnly = readOnly,
                Destructive = destructive
            };
        }

        private static string RenderProperties(bool animation)
        {
            string formats = string.Join(",", ImageFormats.Formats.Select(x => $"\"{x}\""));
            string strategies = string.Join(",", Enum.GetNames(typeof(RenderStrategy)).Select(x => $"\"{x}\""));
            string frame = animation ? "" : @"""frame"": { ""type"": ""integer"", ""description"": ""Frame to render. Default: the project's start frame."" },";
            return $@"
        ""blend_file"": {{ ""type"": ""string"", ""description"": ""Absolute path of the .blend file on the computer running BlendFarm. Opened automatically if it isn't open yet."" }},
        {frame}
        ""width"": {{ ""type"": ""integer"", ""minimum"": 1, ""description"": ""Output width in pixels (before resolution_percent). Default: from the .blend."" }},
        ""height"": {{ ""type"": ""integer"", ""minimum"": 1, ""description"": ""Output height in pixels (before resolution_percent). Default: from the .blend."" }},
        ""resolution_percent"": {{ ""type"": ""integer"", ""minimum"": 1, ""maximum"": 1000, ""description"": ""Scale applied to width and height, e.g. 25 for a quick draft. Default: the project's setting (normally 100)."" }},
        ""samples"": {{ ""type"": ""integer"", ""minimum"": 1, ""description"": ""Render samples. Default: from the .blend."" }},
        ""scene"": {{ ""type"": ""string"", ""description"": ""Scene name (see inspect_project). Default: the file's active scene."" }},
        ""camera"": {{ ""type"": ""string"", ""description"": ""Camera object name (see inspect_project). Default: the scene's camera."" }},
        ""engine"": {{ ""type"": ""string"", ""enum"": [""Cycles"", ""Eevee"", ""OptiX""], ""description"": ""Render engine. Default: the project's setting (Cycles)."" }},
        ""denoiser"": {{ ""type"": ""string"", ""enum"": [""Inherit"", ""None"", ""NLM"", ""OPTIX"", ""OPENIMAGEDENOISE""], ""description"": ""Denoiser. Inherit uses the one set in the .blend."" }},
        ""format"": {{ ""type"": ""string"", ""enum"": [{formats}], ""description"": ""Output image format. Default: PNG, or what the output file's extension says."" }},
        ""strategy"": {{ ""type"": ""string"", ""enum"": [{strategies}], ""description"": ""How a frame is divided between nodes (stills). Default: the app's current choice."" }},
        ""chunk_size"": {{ ""type"": ""integer"", ""minimum"": 16, ""description"": ""Tile size in pixels for chunked strategies."" }},
        ""wait_seconds"": {{ ""type"": ""integer"", ""minimum"": 0, ""maximum"": {MaxWaitSeconds}, ""description"": ""Wait up to this many seconds for the render to finish before answering. 0 (default) answers right away; use wait_for_job later."" }}";
        }

        private static IReadOnlyList<McpTool> BuildDefinitions()
        {
            return new List<McpTool>
            {
                Tool("get_status", "Farm status",
                    "Overview of BlendFarm: whether it is on its start screen or has a project open, the Blender version, render nodes (connected / enabled), the render queue and the job that is rendering. Call this first.",
                    @"{ ""type"": ""object"", ""properties"": {} }", readOnly: true),

                Tool("list_nodes", "List render nodes",
                    "All render nodes (computers that render): name, address, connected, enabled, CPU/GPU device type, hardware, benchmark performance, current activity and the last error.",
                    @"{ ""type"": ""object"", ""properties"": {} }", readOnly: true),

                Tool("connect_nodes", "Connect render nodes",
                    "Connects render nodes and installs the project's Blender version on them (the first time on a node this downloads Blender and can take minutes). Connects all enabled nodes unless names are given. Returns the node list.",
                    @"{ ""type"": ""object"", ""properties"": {
                        ""names"": { ""type"": ""array"", ""items"": { ""type"": ""string"" }, ""description"": ""Node names to connect. Default: every enabled node."" },
                        ""timeout_seconds"": { ""type"": ""integer"", ""minimum"": 5, ""maximum"": 900, ""description"": ""Stop waiting after this long (connecting continues in the background). Default 120."" }
                    } }"),

                Tool("set_node_enabled", "Enable or disable a node",
                    "Turns a render node's \"Use for rendering\" on or off. Disabled nodes stay in the list but get no work.",
                    @"{ ""type"": ""object"", ""properties"": {
                        ""name"": { ""type"": ""string"", ""description"": ""Node name (see list_nodes)"" },
                        ""enabled"": { ""type"": ""boolean"" }
                    }, ""required"": [""name"", ""enabled""] }"),

                Tool("open_project", "Open a .blend file",
                    "Opens a .blend file in BlendFarm. On the start screen this opens the main window with the given (or last used) Blender version; otherwise the file is added as a project tab. Rendering tools open files themselves, so this is only needed to pick the Blender version or to leave the start screen.",
                    @"{ ""type"": ""object"", ""properties"": {
                        ""blend_file"": { ""type"": ""string"", ""description"": ""Absolute path of the .blend file on the computer running BlendFarm"" },
                        ""blender_version"": { ""type"": ""string"", ""description"": ""Blender version to render with, e.g. \""blender-4.2.3\"" (only used on the start screen; see get_status). Default: the last used one."" }
                    }, ""required"": [""blend_file""] }"),

                Tool("inspect_project", "Inspect a .blend file",
                    "Reads a .blend file's scenes, cameras, resolution, frame range and samples (Blender opens it on a render node, so a node must be connected). Also updates the project's settings in BlendFarm to match the file.",
                    @"{ ""type"": ""object"", ""properties"": {
                        ""blend_file"": { ""type"": ""string"", ""description"": ""Absolute path of the .blend file"" }
                    }, ""required"": [""blend_file""] }"),

                Tool("render_image", "Render a still image",
                    "Adds a still render to the queue and returns its job. The frame is split between all connected, enabled nodes. Settings you leave out come from the .blend file.",
                    $@"{{ ""type"": ""object"", ""properties"": {{
                        {RenderProperties(false)},
                        ""output_path"": {{ ""type"": ""string"", ""description"": ""File (e.g. C:/renders/shot.png) or folder to save to. Default: Documents/BlendFarm Renders/<project>/"" }}
                    }}, ""required"": [""blend_file""] }}"),

                Tool("render_animation", "Render an animation",
                    "Adds an animation render to the queue and returns its job. Frames are shared out between all connected, enabled nodes and saved as image files; optionally encoded to MP4 with ffmpeg afterwards.",
                    $@"{{ ""type"": ""object"", ""properties"": {{
                        {RenderProperties(true)},
                        ""frame_start"": {{ ""type"": ""integer"", ""description"": ""First frame. Default: from the .blend."" }},
                        ""frame_end"": {{ ""type"": ""integer"", ""description"": ""Last frame. Default: from the .blend."" }},
                        ""frame_step"": {{ ""type"": ""integer"", ""minimum"": 1, ""description"": ""Render every Nth frame. Default 1."" }},
                        ""frames"": {{ ""type"": ""string"", ""description"": ""Exact frames instead of a range, e.g. \""1-50, 75, 100-120\"". Overrides frame_start/frame_end/frame_step."" }},
                        ""output_dir"": {{ ""type"": ""string"", ""description"": ""Folder for the frames. Default: Documents/BlendFarm Renders/<project>/<date-time>/"" }},
                        ""file_name"": {{ ""type"": ""string"", ""description"": ""Frame file name with # for the frame number (#### pads to 4 digits); tokens {{scene}} {{camera}} {{date}} {{time}} work too. Default: <project>_####.<ext>"" }},
                        ""skip_existing"": {{ ""type"": ""boolean"", ""description"": ""Skip frames whose file already exists (resume). Default false."" }},
                        ""encode_mp4"": {{ ""type"": ""boolean"", ""description"": ""Encode the frames into an MP4 with ffmpeg when done. Default false."" }},
                        ""fps"": {{ ""type"": ""integer"", ""minimum"": 1, ""description"": ""MP4 frame rate. Default: the file's frame rate, else 24."" }}
                    }}, ""required"": [""blend_file""] }}"),

                Tool("list_jobs", "List render jobs",
                    "Jobs in the render queue (newest last) with their state: queued, rendering, completed, failed or cancelled, and progress.",
                    @"{ ""type"": ""object"", ""properties"": {
                        ""include_finished"": { ""type"": ""boolean"", ""description"": ""Include completed, failed and cancelled jobs. Default true."" }
                    } }", readOnly: true),

                Tool("get_job", "Get a render job",
                    "One job's state, progress, settings, output files and errors. With include_preview the rendered image (or the latest animation frame) is attached so you can look at it.",
                    @"{ ""type"": ""object"", ""properties"": {
                        ""job_id"": { ""type"": ""string"" },
                        ""include_preview"": { ""type"": ""boolean"", ""description"": ""Attach the latest rendered image. Default false."" },
                        ""preview_size"": { ""type"": ""integer"", ""minimum"": 64, ""maximum"": 2048, ""description"": ""Longest side of the preview in pixels. Default 1024."" }
                    }, ""required"": [""job_id""] }", readOnly: true),

                Tool("wait_for_job", "Wait for a render job",
                    "Waits until a job is completed, failed or cancelled, or the timeout passes, then returns it like get_job. Call again if it is still running.",
                    $@"{{ ""type"": ""object"", ""properties"": {{
                        ""job_id"": {{ ""type"": ""string"" }},
                        ""timeout_seconds"": {{ ""type"": ""integer"", ""minimum"": 1, ""maximum"": {MaxWaitSeconds}, ""description"": ""Default 60."" }},
                        ""include_preview"": {{ ""type"": ""boolean"", ""description"": ""Attach the rendered image when finished. Default false."" }},
                        ""preview_size"": {{ ""type"": ""integer"", ""minimum"": 64, ""maximum"": 2048 }}
                    }}, ""required"": [""job_id""] }}", readOnly: true),

                Tool("cancel_job", "Cancel a render job",
                    "Stops a rendering job, or takes a queued one out of the running. The job stays in the list as cancelled (retry_job puts it back).",
                    @"{ ""type"": ""object"", ""properties"": {
                        ""job_id"": { ""type"": ""string"" }
                    }, ""required"": [""job_id""] }", destructive: true),

                Tool("remove_job", "Remove a render job",
                    "Removes a job from the queue list (cancelling it first if it is rendering). Files already saved are kept.",
                    @"{ ""type"": ""object"", ""properties"": {
                        ""job_id"": { ""type"": ""string"" }
                    }, ""required"": [""job_id""] }", destructive: true),

                Tool("retry_job", "Retry a render job",
                    "Puts a cancelled or failed job back in the queue. A stopped animation continues where it left off.",
                    @"{ ""type"": ""object"", ""properties"": {
                        ""job_id"": { ""type"": ""string"" },
                        ""failed_frames_only"": { ""type"": ""boolean"", ""description"": ""For a failed animation: render only the frames that failed. Default false."" }
                    }, ""required"": [""job_id""] }"),

                Tool("pause_queue", "Pause the queue",
                    "Pauses the render queue: no new job starts. The rendering job finishes, unless stop_current is set (it then goes back to the queue).",
                    @"{ ""type"": ""object"", ""properties"": {
                        ""stop_current"": { ""type"": ""boolean"", ""description"": ""Also stop the job that is rendering now and put it back in the queue. Default false."" }
                    } }"),

                Tool("resume_queue", "Resume the queue",
                    "Resumes (or starts) the render queue now; replaces a scheduled start.",
                    @"{ ""type"": ""object"", ""properties"": {} }"),

                Tool("get_activity_log", "Read the activity log",
                    "Recent lines of BlendFarm's activity log (connections, syncs, renders, errors), oldest first.",
                    @"{ ""type"": ""object"", ""properties"": {
                        ""limit"": { ""type"": ""integer"", ""minimum"": 1, ""maximum"": 500, ""description"": ""Default 40."" },
                        ""level"": { ""type"": ""string"", ""enum"": [""all"", ""warning"", ""error""], ""description"": ""warning = warnings and errors. Default all."" }
                    } }", readOnly: true),

                Tool("view_image", "View an image file",
                    "Returns an image file (PNG, JPEG, BMP, WebP, ...) from the computer running BlendFarm as an image you can look at, scaled down to fit preview_size. EXR/HDR can't be previewed.",
                    @"{ ""type"": ""object"", ""properties"": {
                        ""path"": { ""type"": ""string"", ""description"": ""Absolute path of the image file"" },
                        ""preview_size"": { ""type"": ""integer"", ""minimum"": 64, ""maximum"": 2048, ""description"": ""Longest side in pixels. Default 1024."" }
                    }, ""required"": [""path""] }", readOnly: true),
            };
        }

        #region Arguments

        internal static string GetString(JsonObject args, string name, bool required = false)
        {
            JsonNode node = args[name];
            if (node == null)
            {
                if (required)
                    throw new ToolArgumentException($"Missing argument: {name}");
                return null;
            }
            if (node is JsonValue value && value.TryGetValue(out string text))
            {
                if (required && string.IsNullOrWhiteSpace(text))
                    throw new ToolArgumentException($"Missing argument: {name}");
                return string.IsNullOrWhiteSpace(text) ? null : text.Trim();
            }
            throw new ToolArgumentException($"{name} must be a string");
        }

        internal static int? GetInt(JsonObject args, string name, int? min = null, int? max = null)
        {
            JsonNode node = args[name];
            if (node == null)
                return null;
            int result;
            if (node is JsonValue value)
            {
                if (value.TryGetValue(out int i)) result = i;
                else if (value.TryGetValue(out double d) && Math.Abs(d - Math.Round(d)) < 1e-9 && d >= int.MinValue && d <= int.MaxValue) result = (int)Math.Round(d);
                else if (value.TryGetValue(out string s) && int.TryParse(s, out int parsed)) result = parsed;
                else throw new ToolArgumentException($"{name} must be a whole number");
            }
            else
                throw new ToolArgumentException($"{name} must be a whole number");
            if (min.HasValue && result < min.Value)
                throw new ToolArgumentException($"{name} must be at least {min.Value}");
            if (max.HasValue && result > max.Value)
                throw new ToolArgumentException($"{name} must be at most {max.Value}");
            return result;
        }

        internal static bool? GetBool(JsonObject args, string name)
        {
            JsonNode node = args[name];
            if (node == null)
                return null;
            if (node is JsonValue value)
            {
                if (value.TryGetValue(out bool b)) return b;
                if (value.TryGetValue(out string s) && bool.TryParse(s, out bool parsed)) return parsed;
            }
            throw new ToolArgumentException($"{name} must be true or false");
        }

        internal static List<string> GetStringList(JsonObject args, string name)
        {
            JsonNode node = args[name];
            if (node == null)
                return null;
            if (node is JsonArray array)
                return array.Select(x => x is JsonValue v && v.TryGetValue(out string s) ? s : throw new ToolArgumentException($"{name} must be a list of strings"))
                    .Where(x => !string.IsNullOrWhiteSpace(x)).ToList();
            if (node is JsonValue value && value.TryGetValue(out string single))
                return single.Split(',').Select(x => x.Trim()).Where(x => x.Length > 0).ToList();
            throw new ToolArgumentException($"{name} must be a list of strings");
        }

        #endregion

        #region Value helpers

        /// <summary>Blender output format for a name or file extension (jpg, exr, ...), or null</summary>
        public static string NormalizeFormat(string format)
        {
            if (string.IsNullOrWhiteSpace(format))
                return null;
            string upper = format.Trim().TrimStart('.').ToUpperInvariant();
            if (ImageFormats.Formats.Contains(upper))
                return upper;
            switch (upper)
            {
                case "JPG": return "JPEG";
                case "JP2": return "JPEG2000";
                case "EXR": return "OPEN_EXR";
                case "TIF": return "TIFF";
                case "TGA": return "TARGA";
                case "CIN": return "CINEON";
                default: return null;
            }
        }

        public static string SafeFileName(string name)
        {
            if (string.IsNullOrWhiteSpace(name))
                return "render";
            StringBuilder builder = new StringBuilder();
            char[] invalid = Path.GetInvalidFileNameChars();
            foreach (char c in name)
                builder.Append(invalid.Contains(c) || c == '#' || c == '{' || c == '}' ? '_' : c);
            return builder.ToString().Trim();
        }

        public static string DefaultOutputRoot()
        {
            string documents = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
            if (string.IsNullOrEmpty(documents))
                documents = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (string.IsNullOrEmpty(documents))
                return AppPaths.Resolve("Renders");
            return Path.Combine(documents, "BlendFarm Renders");
        }

        private static bool LooksLikeFolder(string path)
        {
            return path.EndsWith("/") || path.EndsWith("\\") || Directory.Exists(path) || string.IsNullOrEmpty(Path.GetExtension(path));
        }

        #endregion

        internal static RenderWindow RequireMain()
        {
            RenderWindow window = AgentHost.Main;
            if (window != null)
                return window;
            if (AgentHost.Launcher != null)
                throw new ToolArgumentException("BlendFarm is on its start screen. Call open_project with a .blend file first (it opens the main window).");
            throw new ToolArgumentException("BlendFarm is still starting. Try again in a moment.");
        }

        /// <summary>Tool host that runs against the windows of this BlendFarm instance</summary>
        public class LiveHost : IMcpToolHost
        {
            public IReadOnlyList<McpTool> Tools => Definitions;

            public Task<McpToolResult> CallAsync(string name, JsonObject args, CancellationToken token)
            {
                switch (name)
                {
                    case "get_status": return GetStatus();
                    case "list_nodes": return Task.FromResult(ListNodes());
                    case "connect_nodes": return ConnectNodes(args);
                    case "set_node_enabled": return SetNodeEnabled(args);
                    case "open_project": return OpenProject(args);
                    case "inspect_project": return InspectProject(args);
                    case "render_image": return Render(args, false, token);
                    case "render_animation": return Render(args, true, token);
                    case "list_jobs": return Task.FromResult(ListJobs(args));
                    case "get_job": return GetJob(args, false, token);
                    case "wait_for_job": return GetJob(args, true, token);
                    case "cancel_job": return CancelJob(args);
                    case "remove_job": return RemoveJob(args);
                    case "retry_job": return RetryJob(args);
                    case "pause_queue": return PauseQueue(args);
                    case "resume_queue": return ResumeQueue();
                    case "get_activity_log": return ActivityLog(args);
                    case "view_image": return Task.FromResult(ViewImage(args));
                    default: return Task.FromResult(McpToolResult.Error($"Unknown tool: {name}"));
                }
            }

            #region Status and nodes

            private async Task<McpToolResult> GetStatus()
            {
                JsonObject status = new JsonObject
                {
                    ["running"] = true,
                    ["app_version"] = typeof(AgentTools).Assembly.GetName().Version?.ToString(),
                    ["endpoint"] = AgentHost.Server?.Endpoint
                };

                RenderWindow window = AgentHost.Main;
                if (window == null)
                {
                    ProjectWindow launcher = AgentHost.Launcher;
                    status["screen"] = launcher != null ? "start" : "starting";
                    if (launcher != null)
                    {
                        (string selected, List<string> versions) = await launcher.AgentVersions();
                        status["selected_blender_version"] = selected;
                        status["blender_versions"] = new JsonArray(versions.Take(15).Select(x => (JsonNode)x).ToArray());
                        status["blender_versions_total"] = versions.Count;
                        status["next_step"] = "Call open_project with a .blend file to open the main window (optionally with blender_version).";
                    }
                    return McpToolResult.Json(status);
                }

                status["screen"] = "main";
                status["blender_version"] = window.Version?.Name;

                List<RenderNode> nodes = window.AgentNodes();
                status["nodes"] = new JsonObject
                {
                    ["total"] = nodes.Count,
                    ["enabled"] = nodes.Count(x => x.IsEnabled),
                    ["connected"] = nodes.Count(x => x.Connected),
                    ["usable"] = nodes.Count(x => x.Connected && x.IsEnabled),
                    ["names"] = new JsonArray(nodes.Select(x => (JsonNode)$"{x.Name} ({(x.Connected ? "connected" : "not connected")}{(x.IsEnabled ? "" : ", disabled")})").ToArray())
                };

                var queue = window.AgentQueueState();
                List<QueueItem> jobs = window.AgentJobs();
                QueueItem current = jobs.FirstOrDefault(x => x.IsRendering);
                status["queue"] = new JsonObject
                {
                    ["status"] = queue.Status,
                    ["paused"] = queue.Paused,
                    ["processing"] = queue.Running,
                    ["scheduled_start"] = queue.ScheduledStart?.ToString("o"),
                    ["eta"] = queue.Eta,
                    ["queued"] = jobs.Count(x => x.IsQueued),
                    ["completed"] = jobs.Count(x => JobState(x) == "completed"),
                    ["failed"] = jobs.Count(x => JobState(x) == "failed"),
                    ["cancelled"] = jobs.Count(x => JobState(x) == "cancelled")
                };
                status["current_job"] = current != null ? JobJson(window, current, false) : null;
                status["manual_render_running"] = window.IsRendering && current == null;

                List<OpenBlenderProject> projects = await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() => window.Projects.ToList());
                status["projects"] = new JsonArray(projects.Select(x => (JsonNode)new JsonObject
                {
                    ["name"] = x.Name,
                    ["blend_file"] = x.BlendFile,
                    ["current"] = ReferenceEquals(x, window.CurrentProject)
                }).ToArray());

                List<string> hints = new List<string>();
                if (!nodes.Any(x => x.Connected && x.IsEnabled))
                    hints.Add("No render node is connected: call connect_nodes.");
                else if (!nodes.Any(x => x.Connected && x.IsEnabled && x.IsPrepared))
                    hints.Add(NotReadyHint);
                if (queue.Paused)
                    hints.Add("The queue is paused: call resume_queue to run queued jobs.");
                if (hints.Count > 0)
                    status["hints"] = new JsonArray(hints.Select(x => (JsonNode)x).ToArray());
                return McpToolResult.Json(status);
            }

            private static JsonObject NodeJson(RenderNode node)
            {
                return new JsonObject
                {
                    ["name"] = node.Name,
                    ["address"] = node.Address,
                    ["connected"] = node.Connected,
                    ["enabled"] = node.IsEnabled,
                    ["connects_in"] = node.IsIncoming,
                    ["blender_ready"] = node.IsPrepared,
                    ["device"] = node.RenderType.ToString(),
                    ["activity"] = node.Activity,
                    ["status"] = node.LastStatus,
                    ["error"] = string.IsNullOrWhiteSpace(node.Exception) ? null : node.Exception,
                    ["reconnecting"] = node.IsReconnecting ? node.ReconnectStatus : null,
                    ["computer"] = node.ComputerName,
                    ["os"] = node.OS,
                    ["cpu_cores"] = node.Cores > 0 ? node.Cores : (int?)null,
                    ["gpus"] = node.GpuNames,
                    ["performance"] = node.Performance > 0 ? Math.Round(node.Performance, 3) : (double?)null
                };
            }

            private McpToolResult ListNodes()
            {
                RenderWindow window = RequireMain();
                return McpToolResult.Json(new JsonObject
                {
                    ["nodes"] = new JsonArray(window.AgentNodes().Select(x => (JsonNode)NodeJson(x)).ToArray())
                });
            }

            private async Task<McpToolResult> ConnectNodes(JsonObject args)
            {
                RenderWindow window = RequireMain();
                List<string> names = GetStringList(args, "names");
                int timeout = GetInt(args, "timeout_seconds", 5, 900) ?? 120;
                bool finished = await window.AgentConnectNodes(names, TimeSpan.FromSeconds(timeout));
                List<RenderNode> nodes = window.AgentNodes();
                JsonObject result = new JsonObject
                {
                    ["finished"] = finished,
                    ["connected"] = nodes.Count(x => x.Connected),
                    ["nodes"] = new JsonArray(nodes.Select(x => (JsonNode)NodeJson(x)).ToArray())
                };
                if (!finished)
                    result["note"] = "Still connecting or installing Blender in the background. Check list_nodes again shortly.";
                return McpToolResult.Json(result);
            }

            private async Task<McpToolResult> SetNodeEnabled(JsonObject args)
            {
                RenderWindow window = RequireMain();
                string name = GetString(args, "name", true);
                bool enabled = GetBool(args, "enabled") ?? throw new ToolArgumentException("Missing argument: enabled");
                RenderNode node = window.AgentNodes().FirstOrDefault(x => string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase))
                    ?? throw new ToolArgumentException($"No node named '{name}'. Nodes: {string.Join(", ", window.AgentNodes().Select(x => x.Name))}");
                await window.AgentSetNodeEnabled(node, enabled);
                return McpToolResult.Json(NodeJson(node));
            }

            #endregion

            #region Projects

            private static JsonObject ProjectJson(OpenBlenderProject project)
            {
                return new JsonObject
                {
                    ["name"] = project.Name,
                    ["blend_file"] = project.BlendFile,
                    ["scenes"] = new JsonArray(project.ScenesAvailable.Select(x => (JsonNode)x).ToArray()),
                    ["scene"] = project.Scene,
                    ["cameras"] = new JsonArray(project.CamerasAvailable.Select(x => (JsonNode)x).ToArray()),
                    ["camera"] = project.Camera,
                    ["width"] = project.RenderWidth,
                    ["height"] = project.RenderHeight,
                    ["resolution_percent"] = project.RenderScale,
                    ["frame_start"] = project.FrameStart,
                    ["frame_end"] = project.FrameEnd,
                    ["samples"] = project.Samples,
                    ["engine"] = project.Engine.ToString(),
                    ["denoiser"] = project.Denoiser,
                    ["format"] = project.RenderFormat,
                    ["read_from_file"] = project.ScenesAvailable.Count > 0
                };
            }

            private async Task<McpToolResult> OpenProject(JsonObject args)
            {
                string file = GetString(args, "blend_file", true);
                string version = GetString(args, "blender_version");
                string path = Path.GetFullPath(file);
                if (!File.Exists(path))
                    throw new ToolArgumentException($"File not found: {path}");
                if (!path.EndsWith(".blend", StringComparison.OrdinalIgnoreCase))
                    throw new ToolArgumentException("Not a .blend file: " + path);

                RenderWindow window = AgentHost.Main;
                List<string> notes = new List<string>();
                if (window == null)
                {
                    ProjectWindow launcher = AgentHost.Launcher ?? throw new ToolArgumentException("BlendFarm is still starting. Try again in a moment.");
                    await launcher.AgentOpen(path, version);
                    DateTime until = DateTime.UtcNow.AddSeconds(120);
                    while ((window = AgentHost.Main) == null && DateTime.UtcNow < until)
                        await Task.Delay(250);
                    if (window == null)
                        throw new InvalidOperationException("The main window didn't open. Check BlendFarm on screen for a message.");
                    notes.Add("Opened the main window. BlendFarm now connects the render nodes and reads the file's settings; this can take a moment.");
                }
                else if (!string.IsNullOrEmpty(version) && !string.Equals(version, window.Version?.Name, StringComparison.OrdinalIgnoreCase))
                    notes.Add($"BlendFarm already runs with {window.Version?.Name}; the Blender version can only be chosen on the start screen.");

                (OpenBlenderProject project, bool opened) = await window.AgentOpenProject(path);
                JsonObject result = new JsonObject
                {
                    ["opened"] = opened,
                    ["blender_version"] = window.Version?.Name,
                    ["project"] = ProjectJson(project)
                };
                if (notes.Count > 0)
                    result["notes"] = new JsonArray(notes.Select(x => (JsonNode)x).ToArray());
                return McpToolResult.Json(result);
            }

            private async Task<McpToolResult> InspectProject(JsonObject args)
            {
                RenderWindow window = RequireMain();
                string file = GetString(args, "blend_file", true);
                (OpenBlenderProject project, _) = await window.AgentOpenProject(file);
                BlenderPeekResponse peek = await window.AgentInspect(project, true);
                return McpToolResult.Json(new JsonObject
                {
                    ["blend_file"] = project.BlendFile,
                    ["scenes"] = new JsonArray(peek.Scenes.Select(x => (JsonNode)x).ToArray()),
                    ["active_scene"] = peek.SelectedScene,
                    ["cameras"] = new JsonArray(peek.Cameras.Select(x => (JsonNode)x).ToArray()),
                    ["active_camera"] = peek.SelectedCamera,
                    ["width"] = peek.RenderWidth,
                    ["height"] = peek.RenderHeight,
                    ["frame_start"] = peek.FrameStart,
                    ["frame_end"] = peek.FrameEnd,
                    ["samples"] = peek.Samples
                });
            }

            #endregion

            #region Rendering

            private async Task<McpToolResult> Render(JsonObject args, bool animation, CancellationToken token)
            {
                RenderWindow window = RequireMain();
                string file = GetString(args, "blend_file", true);
                List<string> warnings = new List<string>();

                //Validate everything that doesn't need the project before opening anything
                string engineArg = GetString(args, "engine");
                string denoiserArg = GetString(args, "denoiser");
                string formatArg = GetString(args, "format");
                string strategyArg = GetString(args, "strategy");
                int? width = GetInt(args, "width", 1, 65536);
                int? height = GetInt(args, "height", 1, 65536);
                int? percent = GetInt(args, "resolution_percent", 1, 1000);
                int? samples = GetInt(args, "samples", 1, 1000000);
                int? chunk = GetInt(args, "chunk_size", 16, 65536);
                int wait = GetInt(args, "wait_seconds", 0, MaxWaitSeconds) ?? 0;
                string scene = GetString(args, "scene");
                string camera = GetString(args, "camera");

                EngineType? engine = null;
                if (engineArg != null)
                    engine = Enum.TryParse(engineArg, true, out EngineType parsedEngine) && Enum.IsDefined(typeof(EngineType), parsedEngine)
                        ? parsedEngine : throw new ToolArgumentException($"Unknown engine '{engineArg}'. Use: {string.Join(", ", Enum.GetNames(typeof(EngineType)))}");
                string denoiser = null;
                if (denoiserArg != null)
                    denoiser = Denoisers.FirstOrDefault(x => string.Equals(x, denoiserArg, StringComparison.OrdinalIgnoreCase))
                        ?? throw new ToolArgumentException($"Unknown denoiser '{denoiserArg}'. Use: {string.Join(", ", Denoisers)}");
                string format = null;
                if (formatArg != null)
                    format = NormalizeFormat(formatArg) ?? throw new ToolArgumentException($"Unknown format '{formatArg}'. Use: {string.Join(", ", ImageFormats.Formats)}");
                RenderStrategy? strategy = null;
                if (strategyArg != null)
                    strategy = Enum.TryParse(strategyArg, true, out RenderStrategy parsedStrategy) && Enum.IsDefined(typeof(RenderStrategy), parsedStrategy)
                        ? parsedStrategy : throw new ToolArgumentException($"Unknown strategy '{strategyArg}'. Use: {string.Join(", ", Enum.GetNames(typeof(RenderStrategy)))}");

                (OpenBlenderProject project, _) = await window.AgentOpenProject(file);

                //Settings that aren't given come from the .blend: read it once per project
                if (project.ScenesAvailable.Count == 0)
                {
                    if (window.AgentNodes().Any(x => x.Connected && x.IsEnabled))
                    {
                        try
                        {
                            await window.AgentInspect(project, true);
                        }
                        catch (Exception ex)
                        {
                            warnings.Add($"Couldn't read the .blend's own settings ({ex.Message}); BlendFarm's project settings are used for anything not given.");
                        }
                    }
                    else
                        warnings.Add("No render node is connected yet, so the .blend's own settings weren't read; BlendFarm's project settings are used for anything not given. Call connect_nodes so the job can run.");
                }

                if (scene != null && project.ScenesAvailable.Count > 0 && !project.ScenesAvailable.Contains(scene))
                    throw new ToolArgumentException($"No scene '{scene}' in {project.Name}. Scenes: {string.Join(", ", project.ScenesAvailable)}");
                if (camera != null && project.CamerasAvailable.Count > 0 && !project.CamerasAvailable.Contains(camera))
                    warnings.Add($"'{camera}' isn't one of the cameras BlendFarm read from the file ({string.Join(", ", project.CamerasAvailable)}); Blender falls back to the scene camera if it doesn't exist.");

                RenderManagerSettings settings = await window.AgentBaseSettings(project);
                if (scene != null) settings.Scene = scene;
                if (camera != null) settings.Camera = camera;
                if (samples.HasValue) settings.Samples = samples.Value;
                if (engine.HasValue) settings.Engine = engine.Value;
                if (denoiser != null) settings.Denoiser = denoiser == "Inherit" ? "" : denoiser;
                if (strategy.HasValue) settings.Strategy = strategy.Value;

                if (width.HasValue || height.HasValue || percent.HasValue || chunk.HasValue)
                {
                    int scale = percent ?? project.RenderScale;
                    settings.OutputWidth = Scale(width ?? project.RenderWidth, scale);
                    settings.OutputHeight = Scale(height ?? project.RenderHeight, scale);
                    int chunkSize = chunk ?? project.ChunkSize;
                    settings.ChunkWidth = (decimal)chunkSize / settings.OutputWidth;
                    settings.ChunkHeight = (decimal)chunkSize / settings.OutputHeight;
                }

                QueueItem item = animation
                    ? await CreateAnimation(window, project, settings, args, format, warnings)
                    : await CreateStill(window, project, settings, args, format, warnings);

                await window.AgentEnqueue(item);

                if (wait > 0)
                    await WaitForJob(item, TimeSpan.FromSeconds(wait), token);

                JsonObject result = new JsonObject { ["job"] = JobJson(window, item, true) };
                List<RenderNode> usable = window.AgentNodes().Where(x => x.Connected && x.IsEnabled).ToList();
                if (usable.Count == 0)
                    warnings.Add("No render node is connected: the job waits (up to 2 minutes, then the queue pauses). Call connect_nodes.");
                else if (!usable.Any(x => x.IsPrepared))
                    warnings.Add(NotReadyHint);
                if (window.AgentQueueState().Paused)
                    warnings.Add("The queue is paused: the job runs after resume_queue.");
                if (warnings.Count > 0)
                    result["warnings"] = new JsonArray(warnings.Select(x => (JsonNode)x).ToArray());
                if (!IsDone(item))
                    result["next_step"] = $"Call wait_for_job with job_id \"{item.ID}\" to wait for it.";
                return McpToolResult.Json(result);
            }

            private static int Scale(int dimension, int percent)
            {
                if (dimension <= 0) dimension = 1;
                if (percent <= 0) percent = 100;
                return Math.Max(1, (int)Math.Round(dimension * (percent / 100.0)));
            }

            private static async Task<QueueItem> CreateStill(RenderWindow window, OpenBlenderProject project, RenderManagerSettings settings, JsonObject args, string format, List<string> warnings)
            {
                int? frame = GetInt(args, "frame");
                if (frame.HasValue) settings.Frame = frame.Value;

                string output = GetString(args, "output_path");
                string target;
                if (output != null && !LooksLikeFolder(output))
                {
                    target = Path.GetFullPath(output);
                    string fromExtension = NormalizeFormat(Path.GetExtension(target));
                    if (format == null && fromExtension != null)
                        format = fromExtension;
                    else if (format != null && fromExtension != null && fromExtension != format &&
                        ImageFormats.GetExtension(fromExtension) != ImageFormats.GetExtension(format))
                        warnings.Add($"The file is saved in the format its extension says ({Path.GetExtension(target)}), not {format}.");
                    if (format != null) settings.RenderFormat = format;
                }
                else
                {
                    if (format != null) settings.RenderFormat = format;
                    string folder = output != null ? Path.GetFullPath(output) : Path.Combine(DefaultOutputRoot(), SafeFileName(project.Name));
                    string extension = ImageFormats.GetExtension(settings.RenderFormat ?? "PNG") ?? "png";
                    target = Path.Combine(folder, $"{SafeFileName(project.Name)}_{settings.Frame}_{DateTime.Now:yyyyMMdd-HHmmss}.{extension}");
                }
                if (string.IsNullOrEmpty(settings.RenderFormat))
                    settings.RenderFormat = "PNG";
                Directory.CreateDirectory(Path.GetDirectoryName(target));
                return await window.AgentCreateQueueItem(project, settings, target, 1);
            }

            private static async Task<QueueItem> CreateAnimation(RenderWindow window, OpenBlenderProject project, RenderManagerSettings settings, JsonObject args, string format, List<string> warnings)
            {
                if (GetInt(args, "frame").HasValue)
                    throw new ToolArgumentException("render_animation takes frame_start/frame_end or frames, not frame.");
                int start = GetInt(args, "frame_start") ?? project.FrameStart;
                int end = GetInt(args, "frame_end") ?? project.FrameEnd;
                int step = GetInt(args, "frame_step", 1, 100000) ?? 1;
                string list = GetString(args, "frames");
                IReadOnlyList<int> frames;
                try
                {
                    frames = AnimationFrameSelection.Parse(start, end, step, list);
                }
                catch (FormatException ex)
                {
                    throw new ToolArgumentException(ex.Message);
                }
                if (frames.Count == 0)
                    throw new ToolArgumentException("No frames selected.");

                if (format != null) settings.RenderFormat = format;
                if (string.IsNullOrEmpty(settings.RenderFormat)) settings.RenderFormat = "PNG";
                string extension = ImageFormats.GetExtension(settings.RenderFormat) ?? "png";

                string fileName = GetString(args, "file_name") ?? $"{SafeFileName(project.Name)}_####.{extension}";
                if (!fileName.Contains("#"))
                    throw new ToolArgumentException("file_name must contain # where the frame number goes, e.g. shot_####.png");
                if (!OutputNaming.TryValidateTemplate(fileName, out string error))
                    throw new ToolArgumentException("file_name: " + error);
                if (!OutputNaming.HasImageExtension(fileName))
                    fileName += "." + extension;

                string output = GetString(args, "output_dir");
                string folder = output != null
                    ? Path.GetFullPath(output)
                    : Path.Combine(DefaultOutputRoot(), SafeFileName(project.Name), DateTime.Now.ToString("yyyyMMdd-HHmmss"));
                Directory.CreateDirectory(folder);

                bool encode = GetBool(args, "encode_mp4") ?? false;
                int? fps = GetInt(args, "fps", 1, 1000);
                if (encode && string.IsNullOrWhiteSpace(BlendFarmSettings.Instance.FfmpegPath))
                    warnings.Add("MP4 encoding uses ffmpeg from PATH, or the ffmpeg path set in BlendFarm; if neither works the frames are still saved.");

                settings.Frame = frames[0];
                QueueItem item = await window.AgentCreateQueueItem(project, settings, folder, frames.Count);
                item.Animation = true;
                item.FrameNumbers = frames.ToArray();
                item.FrameStep = step;
                item.FrameList = list ?? "";
                item.FrameFormat = fileName;
                item.EncodeMp4 = encode;
                item.EncodingFPS = fps ?? project.EncodingFPS;
                item.SkipExistingFrames = GetBool(args, "skip_existing") ?? false;
                return item;
            }

            #endregion

            #region Jobs

            internal static string JobState(QueueItem item)
            {
                if (item.IsRendering) return "rendering";
                if (item.Completed) return "completed";
                if (item.IsFailed) return "failed";
                if (item.Cancelled) return "cancelled";
                return "queued";
            }

            internal static bool IsDone(QueueItem item) => !item.IsRendering && (item.Completed || item.Cancelled);

            private static JsonObject JobJson(RenderWindow window, QueueItem item, bool detailed)
            {
                string state = JobState(item);
                RenderManagerSettings settings = item.Settings;
                int[] frames = item.IsAnimation ? item.GetFrameNumbers() : null;
                double progress;
                if (state == "completed")
                    progress = 1;
                else if (item.IsAnimation && item.RunFrames != null && item.RunFrames.Length > 0)
                    progress = Math.Min(1, item.RunCompletedFrames / (double)item.RunFrames.Length);
                else
                    progress = item.Progress;
                TimeSpan elapsed = item.IsRendering ? item.RunElapsed : item.PriorRunTime;

                JsonObject job = new JsonObject
                {
                    ["job_id"] = item.ID,
                    ["kind"] = item.IsAnimation ? "animation" : "image",
                    ["state"] = state,
                    ["progress"] = Math.Round(progress, 3),
                    ["project"] = item.Name,
                    ["blend_file"] = item.Project?.BlendFile,
                    ["elapsed_seconds"] = elapsed > TimeSpan.Zero ? Math.Round(elapsed.TotalSeconds, 1) : (double?)null,
                    ["error"] = string.IsNullOrWhiteSpace(item.Exception) ? null : item.Exception
                };
                if (state == "queued")
                    job["queue_position"] = window.AgentQueuePosition(item);

                if (item.IsAnimation)
                {
                    job["frames_total"] = frames.Length;
                    job["frames"] = frames.Length > 0 ? $"{frames.First()}-{frames.Last()}" + (frames.Length != frames.Last() - frames.First() + 1 ? $" ({frames.Length} frames)" : "") : "";
                    if (item.RunFrames != null)
                    {
                        job["frames_done"] = item.RunCompletedFrames;
                        if (item.IsRendering) job["current_frame"] = item.RunCurrentFrame;
                    }
                    job["output_dir"] = item.SaveTo;
                    job["file_name"] = item.FrameFormat;
                }
                else
                {
                    job["frame"] = settings?.Frame;
                    job["output_file"] = item.OutputPath ?? item.SaveTo;
                }

                if (detailed && settings != null)
                {
                    job["settings"] = new JsonObject
                    {
                        ["width"] = settings.OutputWidth,
                        ["height"] = settings.OutputHeight,
                        ["samples"] = settings.Samples,
                        ["engine"] = settings.Engine.ToString(),
                        ["scene"] = string.IsNullOrEmpty(settings.Scene) ? null : settings.Scene,
                        ["camera"] = string.IsNullOrEmpty(settings.Camera) ? null : settings.Camera,
                        ["denoiser"] = string.IsNullOrEmpty(settings.Denoiser) ? "Inherit" : settings.Denoiser,
                        ["format"] = settings.RenderFormat,
                        ["strategy"] = settings.Strategy.ToString()
                    };
                    if (item.IsAnimation)
                    {
                        List<string> existing = frames.Select(item.GetFramePath).Where(File.Exists).ToList();
                        job["files_on_disk"] = existing.Count;
                        if (existing.Count > 0)
                        {
                            job["first_file"] = existing.First();
                            job["last_file"] = existing.Last();
                        }
                        if (item.EncodeMp4)
                            job["encode_mp4"] = true;
                    }
                    if (item.Task is AnimationTask animationTask && animationTask.FailedFrames.Frames.Count > 0)
                    {
                        JsonObject failed = new JsonObject();
                        foreach (var pair in animationTask.FailedFrames.Frames.OrderBy(x => x.Key).Take(100))
                            failed[pair.Key.ToString()] = pair.Value;
                        job["failed_frames"] = failed;
                    }
                }
                return job;
            }

            private McpToolResult ListJobs(JsonObject args)
            {
                RenderWindow window = RequireMain();
                bool includeFinished = GetBool(args, "include_finished") ?? true;
                List<QueueItem> jobs = window.AgentJobs().Where(x => includeFinished || x.Active || x.IsRendering).ToList();
                var queue = window.AgentQueueState();
                return McpToolResult.Json(new JsonObject
                {
                    ["queue_status"] = queue.Status,
                    ["paused"] = queue.Paused,
                    ["jobs"] = new JsonArray(jobs.Select(x => (JsonNode)JobJson(window, x, false)).ToArray())
                });
            }

            private static QueueItem RequireJob(RenderWindow window, JsonObject args)
            {
                string id = GetString(args, "job_id", true);
                return window.AgentFindJob(id) ?? throw new ToolArgumentException($"No job '{id}' in the queue (list_jobs shows the jobs).");
            }

            private static async Task<bool> WaitForJob(QueueItem item, TimeSpan timeout, CancellationToken token)
            {
                DateTime until = DateTime.UtcNow + timeout;
                while (!IsDone(item))
                {
                    if (DateTime.UtcNow >= until)
                        return false;
                    await Task.Delay(500, token);
                }
                return true;
            }

            private async Task<McpToolResult> GetJob(JsonObject args, bool wait, CancellationToken token)
            {
                RenderWindow window = RequireMain();
                QueueItem item = RequireJob(window, args);
                bool preview = GetBool(args, "include_preview") ?? false;
                int previewSize = GetInt(args, "preview_size", 64, AgentImages.MaxMaxSize) ?? AgentImages.DefaultMaxSize;

                bool finished = IsDone(item);
                if (wait)
                {
                    int timeout = GetInt(args, "timeout_seconds", 1, MaxWaitSeconds) ?? 60;
                    finished = await WaitForJob(item, TimeSpan.FromSeconds(timeout), token);
                }

                JsonObject job = JobJson(window, item, true);
                if (wait)
                    job["finished"] = finished;
                if (wait && !finished)
                {
                    var queue = window.AgentQueueState();
                    if (item.IsQueued && queue.Paused)
                        job["note"] = "The queue is paused; call resume_queue.";
                    else if (item.IsQueued && !window.AgentNodes().Any(x => x.Connected && x.IsEnabled))
                        job["note"] = "No render node is connected; call connect_nodes.";
                    else
                        job["note"] = "Still running; call wait_for_job again.";
                }

                McpToolResult result = McpToolResult.Json(job);
                if (preview)
                    AttachPreview(result, item, previewSize);
                return result;
            }

            private static void AttachPreview(McpToolResult result, QueueItem item, int maxSize)
            {
                SKBitmap bitmap = null;
                try
                {
                    string file = null;
                    if (!item.IsAnimation)
                        file = item.OutputPath;
                    else if (item.SaveTo != null)
                        file = item.GetFrameNumbers().Select(item.GetFramePath).LastOrDefault(File.Exists);
                    if (file != null)
                        bitmap = AgentImages.LoadFile(file, maxSize);
                    if (bitmap == null)
                        bitmap = item.CopyLastImage(maxSize);
                    if (bitmap == null)
                    {
                        result.AddText("No preview yet (nothing has been rendered, or the output format can't be previewed).");
                        return;
                    }
                    (byte[] data, string mime) = AgentImages.Encode(bitmap);
                    result.AddImage(data, mime);
                }
                catch (Exception ex)
                {
                    result.AddText("Preview failed: " + ex.Message);
                }
                finally
                {
                    bitmap?.Dispose();
                }
            }

            private async Task<McpToolResult> CancelJob(JsonObject args)
            {
                RenderWindow window = RequireMain();
                QueueItem item = RequireJob(window, args);
                if (IsDone(item))
                    return McpToolResult.Json(new JsonObject { ["note"] = $"The job is already {JobState(item)}.", ["job"] = JobJson(window, item, false) });
                await window.AgentCancelJob(item);
                for (int i = 0; i < 40 && item.IsRendering; i++)
                    await Task.Delay(250);
                return McpToolResult.Json(new JsonObject { ["job"] = JobJson(window, item, false) });
            }

            private async Task<McpToolResult> RemoveJob(JsonObject args)
            {
                RenderWindow window = RequireMain();
                QueueItem item = RequireJob(window, args);
                await window.AgentRemoveJob(item);
                return McpToolResult.Json(new JsonObject { ["removed"] = item.ID });
            }

            private async Task<McpToolResult> RetryJob(JsonObject args)
            {
                RenderWindow window = RequireMain();
                QueueItem item = RequireJob(window, args);
                bool failedOnly = GetBool(args, "failed_frames_only") ?? false;
                string done = await window.AgentRetryJob(item, failedOnly);
                if (done == null)
                {
                    string state = JobState(item);
                    return McpToolResult.Error(state == "completed"
                        ? "The job is completed. Start a new render_image / render_animation to render it again."
                        : $"A {state} job can't be retried; only cancelled or failed ones.");
                }
                return McpToolResult.Json(new JsonObject { ["result"] = done, ["job"] = JobJson(window, item, false) });
            }

            #endregion

            #region Queue and log

            private async Task<McpToolResult> PauseQueue(JsonObject args)
            {
                RenderWindow window = RequireMain();
                await window.AgentPauseQueue(GetBool(args, "stop_current") ?? false);
                var queue = window.AgentQueueState();
                return McpToolResult.Json(new JsonObject { ["paused"] = queue.Paused, ["queue_status"] = queue.Status });
            }

            private async Task<McpToolResult> ResumeQueue()
            {
                RenderWindow window = RequireMain();
                await window.AgentResumeQueue();
                var queue = window.AgentQueueState();
                return McpToolResult.Json(new JsonObject { ["paused"] = queue.Paused, ["queue_status"] = queue.Status });
            }

            private async Task<McpToolResult> ActivityLog(JsonObject args)
            {
                RenderWindow window = RequireMain();
                int limit = GetInt(args, "limit", 1, 500) ?? 40;
                string level = (GetString(args, "level") ?? "all").ToLowerInvariant();
                if (level != "all" && level != "warning" && level != "error")
                    throw new ToolArgumentException("level must be all, warning or error");
                List<RenderActivityLogEntry> entries = await window.AgentActivityLog();
                IEnumerable<RenderActivityLogEntry> filtered = entries.Where(x =>
                    level == "all" ||
                    (level == "warning" && (x.LogType == ActivityLogType.Warning || x.LogType == ActivityLogType.Error)) ||
                    (level == "error" && x.LogType == ActivityLogType.Error));
                List<string> lines = filtered.Reverse().Take(limit).Reverse()
                    .Select(x => $"{x.Time} [{x.LogType}] {x.Message}").ToList();
                return McpToolResult.Text(lines.Count == 0 ? "(no entries)" : string.Join("\n", lines));
            }

            private McpToolResult ViewImage(JsonObject args)
            {
                string path = Path.GetFullPath(GetString(args, "path", true));
                int size = GetInt(args, "preview_size", 64, AgentImages.MaxMaxSize) ?? AgentImages.DefaultMaxSize;
                if (!File.Exists(path))
                    throw new ToolArgumentException($"File not found: {path}");
                using (SKBitmap bitmap = AgentImages.LoadFile(path, size))
                {
                    if (bitmap == null)
                        return McpToolResult.Error($"Can't preview {Path.GetFileName(path)}: not an image format that can be shown (EXR, HDR and similar can't).");
                    (byte[] data, string mime) = AgentImages.Encode(bitmap);
                    return McpToolResult.Text($"{path} ({new FileInfo(path).Length / 1024} KB)").AddImage(data, mime);
                }
            }

            #endregion
        }
    }
}
