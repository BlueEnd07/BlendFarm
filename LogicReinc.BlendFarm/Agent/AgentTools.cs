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
Renders go into BlendFarm's render queue, which the user sees in the app: they run one after another. Settings you leave out come from the .blend file (or from a preset: list_presets). Outputs default to Documents/BlendFarm Renders/<project>.
Working in Blender through the Blender MCP? render_blender_scene renders the scene open in Blender on the farm, unsaved changes included (no need to save the file or pass a path).
Before a long render, estimate_render says roughly how long it takes on the connected nodes (and what it costs in electricity when given watts and a price). render_folder queues every .blend in a folder. encode_video turns rendered frames into an MP4.
Long waits (wait_for_job, connect_nodes, encode_video) send progress notifications when the client asks for them. Status, nodes, queue, presets and the log can also be read as resources (blendfarm://...).";

        private const string NotReadyHint = "Blender is still being installed on the connected node(s) (list_nodes shows blender_ready). A job that starts before that fails with \"No ready nodes available\": then call retry_job.";

        private static readonly string[] Denoisers = { "Inherit", "None", "NLM", "OPTIX", "OPENIMAGEDENOISE" };

        private static string FormatEnum => string.Join(",", ImageFormats.Formats.Select(x => "\"" + x + "\""));
        private static string StrategyEnum => string.Join(",", Enum.GetNames(typeof(RenderStrategy)).Select(x => "\"" + x + "\""));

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
        ""preset"": {{ ""type"": ""string"", ""description"": ""Name of a render preset (list_presets) to start from; the other arguments override it."" }},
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

                WithExtra(Tool("render_blender_scene", "Render the scene open in Blender",
                    "Renders the scene that is open in the user's Blender right now on the farm, unsaved changes included: Blender saves a copy " +
                    "(<file>_blendfarm.blend next to the file, or in Documents/BlendFarm Renders/From Blender for an untitled one) and the copy is queued. " +
                    "Use it when you are working in Blender through the Blender MCP and want the render made on the farm. Needs the MCP for Blender add-on's " +
                    "server running in Blender (the one the Blender MCP uses). Settings you leave out come from the Blender scene (resolution, samples, engine, " +
                    "camera, frame range; a still renders Blender's current frame). Returns the job like render_image / render_animation.",
                    $@"{{ ""type"": ""object"", ""properties"": {{
                        {RenderProperties(false)}
                    }} }}"),
                    new[] { "blend_file" },
                    $@"{{
                        ""kind"": {{ ""type"": ""string"", ""enum"": [""image"", ""animation""], ""description"": ""A still (default) or the animation."" }},
                        ""output_path"": {{ ""type"": ""string"", ""description"": ""Image: file or folder to save to. Default: Documents/BlendFarm Renders/<file>/"" }},
                        ""frame_start"": {{ ""type"": ""integer"", ""description"": ""Animation: first frame. Default: the scene's."" }},
                        ""frame_end"": {{ ""type"": ""integer"", ""description"": ""Animation: last frame. Default: the scene's."" }},
                        ""frame_step"": {{ ""type"": ""integer"", ""minimum"": 1, ""description"": ""Animation: every Nth frame. Default: the scene's frame step."" }},
                        ""frames"": {{ ""type"": ""string"", ""description"": ""Animation: exact frames, e.g. \""1-50, 75\"". Overrides the range."" }},
                        ""output_dir"": {{ ""type"": ""string"", ""description"": ""Animation: folder for the frames. Default: Documents/BlendFarm Renders/<file>/<date-time>/"" }},
                        ""file_name"": {{ ""type"": ""string"", ""description"": ""Animation: frame file name with # for the frame number. Default: <file>_####.<ext>"" }},
                        ""skip_existing"": {{ ""type"": ""boolean"", ""description"": ""Animation: skip frames whose file exists. Default false."" }},
                        ""encode_mp4"": {{ ""type"": ""boolean"", ""description"": ""Animation: encode the frames into an MP4 when done. Default false."" }},
                        ""fps"": {{ ""type"": ""integer"", ""minimum"": 1, ""description"": ""MP4 frame rate. Default: the scene's."" }},
                        ""save_folder"": {{ ""type"": ""string"", ""description"": ""Folder for the saved copy instead of next to the file. Use it when the file's folder isn't writable."" }},
                        ""blender_port"": {{ ""type"": ""integer"", ""minimum"": 1, ""maximum"": 65535, ""description"": ""Port of the MCP for Blender add-on's server. Default {BlenderLink.DefaultPort}."" }},
                        ""blender_scene"": {{ ""type"": ""object"", ""description"": ""Used by the BlendFarm add-on in Blender, which saves the copy itself: its description of the saved scene (blend_file, width, height, ...). Agents leave this out."" }}
                    }}"),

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

                Tool("list_presets", "List render presets",
                    "The render presets: the built-in Preview and Final ones and the user's own. Pass a preset's name as preset to render_image, render_animation, render_folder or estimate_render.",
                    @"{ ""type"": ""object"", ""properties"": {} }", readOnly: true),

                Tool("save_preset", "Save a render preset",
                    "Saves a named render preset (replacing one with the same name). Only the values given are stored; the rest are left to the .blend file when the preset is used. The preset also shows up in BlendFarm's preset list.",
                    $@"{{ ""type"": ""object"", ""properties"": {{
                        ""name"": {{ ""type"": ""string"" }},
                        ""width"": {{ ""type"": ""integer"", ""minimum"": 1 }},
                        ""height"": {{ ""type"": ""integer"", ""minimum"": 1 }},
                        ""resolution_percent"": {{ ""type"": ""integer"", ""minimum"": 1, ""maximum"": 1000 }},
                        ""samples"": {{ ""type"": ""integer"", ""minimum"": 1 }},
                        ""engine"": {{ ""type"": ""string"", ""enum"": [""Cycles"", ""Eevee"", ""OptiX""] }},
                        ""denoiser"": {{ ""type"": ""string"", ""enum"": [""Inherit"", ""None"", ""NLM"", ""OPTIX"", ""OPENIMAGEDENOISE""] }},
                        ""format"": {{ ""type"": ""string"", ""enum"": [{FormatEnum}] }},
                        ""strategy"": {{ ""type"": ""string"", ""enum"": [{StrategyEnum}] }},
                        ""chunk_size"": {{ ""type"": ""integer"", ""minimum"": 16 }}
                    }}, ""required"": [""name""] }}"),

                Tool("delete_preset", "Delete a render preset",
                    "Deletes one of the user's render presets. Built-in presets can't be deleted.",
                    @"{ ""type"": ""object"", ""properties"": {
                        ""name"": { ""type"": ""string"" }
                    }, ""required"": [""name""] }", destructive: true),

                Tool("encode_video", "Encode frames to MP4",
                    "Encodes rendered frames into an H.264 MP4 with ffmpeg: the frames of an animation job, or the numbered images in a folder. Waits for ffmpeg to finish (with progress) and returns the video's path.",
                    $@"{{ ""type"": ""object"", ""properties"": {{
                        ""job_id"": {{ ""type"": ""string"", ""description"": ""An animation job whose frames to encode."" }},
                        ""folder"": {{ ""type"": ""string"", ""description"": ""Instead of job_id: a folder of numbered frames (e.g. shot_0001.png ...), encoded in frame-number order."" }},
                        ""fps"": {{ ""type"": ""integer"", ""minimum"": 1, ""maximum"": 240, ""description"": ""Frame rate. Default: the job's / project's, else 24."" }},
                        ""output_path"": {{ ""type"": ""string"", ""description"": ""Where to write the .mp4. Default: next to the frames, named after them."" }},
                        ""timeout_seconds"": {{ ""type"": ""integer"", ""minimum"": 5, ""maximum"": {MaxWaitSeconds}, ""description"": ""Stop waiting after this long (ffmpeg keeps going). Default 600."" }}
                    }} }}"),

                WithExtra(Tool("estimate_render", "Estimate render time and cost",
                    "Estimates how long a render would take on the connected, enabled nodes, from the speed they showed on earlier renders (best: earlier jobs of the same file). With watts_per_node and price_per_kwh it also estimates the electricity used and its cost. Nothing is rendered.",
                    $@"{{ ""type"": ""object"", ""properties"": {{
                        {RenderProperties(false)}
                    }}, ""required"": [""blend_file""] }}", readOnly: true),
                    new[] { "wait_seconds", "strategy", "chunk_size", "format" },
                    $@"{{
                        ""kind"": {{ ""type"": ""string"", ""enum"": [""image"", ""animation""], ""description"": ""Default image."" }},
                        ""frame_start"": {{ ""type"": ""integer"", ""description"": ""Animation: first frame. Default: from the .blend."" }},
                        ""frame_end"": {{ ""type"": ""integer"", ""description"": ""Animation: last frame. Default: from the .blend."" }},
                        ""frame_step"": {{ ""type"": ""integer"", ""minimum"": 1 }},
                        ""frames"": {{ ""type"": ""string"", ""description"": ""Animation: exact frames, e.g. \""1-50, 75\"""" }},
                        ""watts_per_node"": {{ ""type"": ""number"", ""minimum"": 1, ""description"": ""Average power one node draws while rendering, in watts (a desktop with a GPU: 300-600)."" }},
                        ""price_per_kwh"": {{ ""type"": ""number"", ""minimum"": 0, ""description"": ""Electricity price per kWh."" }},
                        ""currency"": {{ ""type"": ""string"", ""description"": ""Currency of price_per_kwh, e.g. INR, USD. Only used in the answer."" }}
                    }}"),

                WithExtra(Tool("render_folder", "Render every .blend in a folder",
                    "Queues a render of every .blend file in a folder (optionally its subfolders), one job per file, with the same settings. Each file's output goes into its own subfolder. Returns the jobs; use wait_for_job / list_jobs to follow them.",
                    $@"{{ ""type"": ""object"", ""properties"": {{
                        {RenderProperties(false)}
                    }} }}"),
                    new[] { "blend_file", "wait_seconds" },
                    $@"{{
                        ""folder"": {{ ""type"": ""string"", ""description"": ""Absolute path of the folder with the .blend files"" }},
                        ""recursive"": {{ ""type"": ""boolean"", ""description"": ""Include subfolders. Default false."" }},
                        ""kind"": {{ ""type"": ""string"", ""enum"": [""image"", ""animation""], ""description"": ""A still of each file (default) or each file's animation."" }},
                        ""frame_start"": {{ ""type"": ""integer"", ""description"": ""Animation: first frame. Default: each file's own."" }},
                        ""frame_end"": {{ ""type"": ""integer"", ""description"": ""Animation: last frame. Default: each file's own."" }},
                        ""frame_step"": {{ ""type"": ""integer"", ""minimum"": 1 }},
                        ""frames"": {{ ""type"": ""string"" }},
                        ""encode_mp4"": {{ ""type"": ""boolean"", ""description"": ""Animation: encode each file's frames to MP4. Default false."" }},
                        ""fps"": {{ ""type"": ""integer"", ""minimum"": 1 }},
                        ""output_dir"": {{ ""type"": ""string"", ""description"": ""Root folder; each file renders into <output_dir>/<file name>/. Default: Documents/BlendFarm Renders/<file name>/"" }},
                        ""max_files"": {{ ""type"": ""integer"", ""minimum"": 1, ""maximum"": {MaxFolderFiles}, ""description"": ""Refuse folders with more files than this. Default 50."" }}
                    }}", required: new[] { "folder" }),
            };
        }

        public const int MaxFolderFiles = 200;

        #region Resources

        public const string ResourcePrefix = "blendfarm://";
        public const string JobResourcePrefix = ResourcePrefix + "jobs/";

        public static IReadOnlyList<McpResource> ResourceList { get; } = new List<McpResource>
        {
            new McpResource { Uri = ResourcePrefix + "status", Name = "status", Title = "Farm status", Description = "Same as get_status: screen, Blender version, nodes, queue and the job that is rendering." },
            new McpResource { Uri = ResourcePrefix + "nodes", Name = "nodes", Title = "Render nodes", Description = "Same as list_nodes: every render node with its connection, device, hardware and speed." },
            new McpResource { Uri = ResourcePrefix + "queue", Name = "queue", Title = "Render queue", Description = "Same as list_jobs: every job in the queue with its state and progress." },
            new McpResource { Uri = ResourcePrefix + "presets", Name = "presets", Title = "Render presets", Description = "Same as list_presets: built-in and user render presets." },
            new McpResource { Uri = ResourcePrefix + "log", Name = "log", Title = "Activity log", Description = "The last 100 lines of BlendFarm's activity log.", MimeType = "text/plain" }
        };

        public static IReadOnlyList<McpResourceTemplate> ResourceTemplateList { get; } = new List<McpResourceTemplate>
        {
            new McpResourceTemplate { UriTemplate = JobResourcePrefix + "{job_id}", Name = "job", Title = "Render job", Description = "Same as get_job: one job's state, progress, settings, output files and errors." }
        };

        public static bool IsKnownResource(string uri)
        {
            if (string.IsNullOrEmpty(uri))
                return false;
            if (ResourceList.Any(x => string.Equals(x.Uri, uri, StringComparison.OrdinalIgnoreCase)))
                return true;
            return uri.StartsWith(JobResourcePrefix, StringComparison.OrdinalIgnoreCase) && uri.Length > JobResourcePrefix.Length;
        }

        #endregion

        /// <summary>A tool with some properties removed and others added (for tools that share most of another's arguments)</summary>
        private static McpTool WithExtra(McpTool tool, string[] remove, string extraProperties, string[] required = null)
        {
            JsonObject properties = (JsonObject)tool.InputSchema["properties"];
            foreach (string name in remove)
                properties.Remove(name);
            foreach (var pair in ((JsonObject)JsonNode.Parse(extraProperties)).ToList())
            {
                JsonNode value = pair.Value;
                ((JsonObject)value.Parent).Remove(pair.Key);
                properties[pair.Key] = value;
            }
            if (required != null)
                tool.InputSchema["required"] = new JsonArray(required.Select(x => (JsonNode)x).ToArray());
            return tool;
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

        internal static double? GetDouble(JsonObject args, string name, double? min = null, double? max = null)
        {
            JsonNode node = args[name];
            if (node == null)
                return null;
            double result;
            if (node is JsonValue value && (value.TryGetValue(out double d) || (value.TryGetValue(out string s) &&
                double.TryParse(s, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out d))))
                result = d;
            else
                throw new ToolArgumentException($"{name} must be a number");
            if (double.IsNaN(result) || double.IsInfinity(result))
                throw new ToolArgumentException($"{name} must be a number");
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
        public class LiveHost : IMcpToolHost, IMcpResourceHost
        {
            public IReadOnlyList<McpTool> Tools => Definitions;
            public IReadOnlyList<McpResource> Resources => ResourceList;
            public IReadOnlyList<McpResourceTemplate> ResourceTemplates => ResourceTemplateList;

            /// <summary>Resources are the read-only tools' answers, so both always agree</summary>
            public async Task<(string Text, string MimeType)> ReadResourceAsync(string uri, CancellationToken token)
            {
                if (!IsKnownResource(uri))
                    throw new McpResourceNotFoundException(uri);
                string path = uri.Substring(ResourcePrefix.Length);
                McpToolResult result;
                string mime = "application/json";
                if (uri.StartsWith(JobResourcePrefix, StringComparison.OrdinalIgnoreCase))
                {
                    string id = Uri.UnescapeDataString(uri.Substring(JobResourcePrefix.Length));
                    if (AgentHost.Main?.AgentFindJob(id) == null)
                        throw new McpResourceNotFoundException(uri);
                    result = await CallAsync("get_job", new JsonObject { ["job_id"] = id }, token);
                }
                else
                {
                    switch (path.ToLowerInvariant())
                    {
                        case "status": result = await CallAsync("get_status", new JsonObject(), token); break;
                        case "nodes": result = await CallAsync("list_nodes", new JsonObject(), token); break;
                        case "queue": result = await CallAsync("list_jobs", new JsonObject(), token); break;
                        case "presets": result = await CallAsync("list_presets", new JsonObject(), token); break;
                        case "log":
                            result = await CallAsync("get_activity_log", new JsonObject { ["limit"] = 100 }, token);
                            mime = "text/plain";
                            break;
                        default: throw new McpResourceNotFoundException(uri);
                    }
                }
                string text = string.Join("\n", result.Content.Where(x => (string)x["type"] == "text").Select(x => (string)x["text"]));
                if (result.IsError)
                    throw new ToolArgumentException(text);
                return (text, mime);
            }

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
                    case "render_blender_scene": return RenderBlenderScene(args, token);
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
                    case "list_presets": return Task.FromResult(ListPresets());
                    case "save_preset": return SavePreset(args);
                    case "delete_preset": return DeletePreset(args);
                    case "encode_video": return EncodeVideo(args, token);
                    case "estimate_render": return EstimateRender(args);
                    case "render_folder": return RenderFolder(args, token);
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
                Task<bool> connecting = window.AgentConnectNodes(names, TimeSpan.FromSeconds(timeout));
                while (!connecting.IsCompleted && McpProgress.Current != null)
                {
                    List<RenderNode> watched = window.AgentNodes().Where(x => names == null || names.Count == 0 ? x.IsEnabled : names.Any(n => string.Equals(n, x.Name, StringComparison.OrdinalIgnoreCase))).ToList();
                    int ready = watched.Count(x => x.Connected && x.IsPrepared);
                    string busy = string.Join("; ", watched.Where(x => !(x.Connected && x.IsPrepared) && !string.IsNullOrWhiteSpace(x.Activity)).Select(x => $"{x.Name}: {x.Activity}"));
                    McpProgress.Report(ready, Math.Max(1, watched.Count), $"{ready}/{watched.Count} nodes ready" + (busy.Length > 0 ? " - " + busy : ""));
                    await Task.WhenAny(connecting, Task.Delay(1000));
                }
                bool finished = await connecting;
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

            private sealed class RenderRequest
            {
                public OpenBlenderProject Project;
                public RenderManagerSettings Settings;
                public string Format;
                public List<string> Warnings = new List<string>();
            }

            private static int? Positive(int? value) => value.HasValue && value.Value > 0 ? value : null;

            /// <summary>
            /// Opens the file and works out the render settings: the preset first, then the explicit arguments;
            /// anything else comes from the .blend (read once per project) or BlendFarm's project settings.
            /// </summary>
            private static async Task<RenderRequest> PrepareRender(RenderWindow window, JsonObject args, string file)
            {
                RenderRequest request = new RenderRequest();
                List<string> warnings = request.Warnings;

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
                string scene = GetString(args, "scene");
                string camera = GetString(args, "camera");
                string presetName = GetString(args, "preset");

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

                if (presetName != null)
                {
                    RenderPreset preset = FindPreset(presetName);
                    width ??= Positive(preset.Width);
                    height ??= Positive(preset.Height);
                    percent ??= Positive(preset.RenderScale);
                    samples ??= Positive(preset.Samples);
                    chunk ??= Positive(preset.ChunkSize);
                    if (engine == null && !string.IsNullOrEmpty(preset.Engine) && Enum.TryParse(preset.Engine, true, out EngineType presetEngine))
                        engine = presetEngine;
                    denoiser ??= Denoisers.FirstOrDefault(x => string.Equals(x, preset.Denoiser, StringComparison.OrdinalIgnoreCase));
                    format ??= NormalizeFormat(preset.OutputFormat);
                    if (strategy == null && !string.IsNullOrEmpty(preset.Strategy) && Enum.TryParse(preset.Strategy, true, out RenderStrategy presetStrategy))
                        strategy = presetStrategy;
                }

                (OpenBlenderProject project, _) = await window.AgentOpenProject(file);
                request.Project = project;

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
                request.Settings = settings;
                request.Format = format;
                return request;
            }

            private static async Task<QueueItem> Enqueue(RenderWindow window, RenderRequest request, JsonObject args, bool animation)
            {
                QueueItem item = animation
                    ? await CreateAnimation(window, request.Project, request.Settings, args, request.Format, request.Warnings)
                    : await CreateStill(window, request.Project, request.Settings, args, request.Format, request.Warnings);
                await window.AgentEnqueue(item);
                return item;
            }

            /// <summary>Warnings about why a queued job might not start</summary>
            private static void AddQueueWarnings(RenderWindow window, List<string> warnings)
            {
                List<RenderNode> usable = window.AgentNodes().Where(x => x.Connected && x.IsEnabled).ToList();
                if (usable.Count == 0)
                    warnings.Add("No render node is connected: the job waits (up to 2 minutes, then the queue pauses). Call connect_nodes.");
                else if (!usable.Any(x => x.IsPrepared))
                    warnings.Add(NotReadyHint);
                if (window.AgentQueueState().Paused)
                    warnings.Add("The queue is paused: the job runs after resume_queue.");
            }

            private async Task<McpToolResult> Render(JsonObject args, bool animation, CancellationToken token,
                IEnumerable<string> extraWarnings = null, Action<JsonObject> decorate = null)
            {
                RenderWindow window = RequireMain();
                string file = GetString(args, "blend_file", true);
                int wait = GetInt(args, "wait_seconds", 0, MaxWaitSeconds) ?? 0;

                RenderRequest request = await PrepareRender(window, args, file);
                QueueItem item = await Enqueue(window, request, args, animation);

                if (wait > 0)
                    await WaitForJob(item, TimeSpan.FromSeconds(wait), token);

                JsonObject result = new JsonObject { ["job"] = JobJson(window, item, true) };
                decorate?.Invoke(result);
                List<string> warnings = request.Warnings;
                if (extraWarnings != null)
                    warnings.InsertRange(0, extraWarnings);
                AddQueueWarnings(window, warnings);
                if (warnings.Count > 0)
                    result["warnings"] = new JsonArray(warnings.Select(x => (JsonNode)x).ToArray());
                if (!IsDone(item))
                    result["next_step"] = $"Call wait_for_job with job_id \"{item.ID}\" to wait for it.";
                return McpToolResult.Json(result);
            }

            private static readonly string[] BlenderSceneOnlyArgs = { "kind", "blender_port", "blender_scene", "save_folder" };
            private static readonly string[] AnimationOnlyArgs = { "frame_start", "frame_end", "frame_step", "frames", "output_dir", "file_name", "skip_existing", "encode_mp4", "fps" };

            /// <summary>Saves a copy of the scene open in Blender (or takes the one the BlendFarm add-on saved) and renders it like render_image / render_animation</summary>
            private async Task<McpToolResult> RenderBlenderScene(JsonObject args, CancellationToken token)
            {
                string kind = (GetString(args, "kind") ?? "image").ToLowerInvariant();
                if (kind != "image" && kind != "animation")
                    throw new ToolArgumentException("kind must be image or animation");
                bool animation = kind == "animation";
                int port = GetInt(args, "blender_port", 1, 65535) ?? BlenderLink.DefaultPort;
                string saveFolder = GetString(args, "save_folder");
                if (!animation)
                    foreach (string name in AnimationOnlyArgs)
                        if (args[name] != null)
                            throw new ToolArgumentException($"{name} is for animations: pass kind \"animation\".");
                if (animation && args["output_path"] != null)
                    throw new ToolArgumentException("Animations save into output_dir (with file_name), not output_path.");

                JsonNode given = args["blender_scene"];
                JsonObject scene = given != null
                    ? BlenderLink.ValidateScene(given as JsonObject ?? throw new ToolArgumentException("blender_scene must be an object."))
                    : await BlenderLink.SaveOpenScene(port, saveFolder != null ? Path.GetFullPath(saveFolder) : null, token);
                string blendFile = (string)scene["blend_file"];

                //From the start screen: open the main window with the copy
                if (AgentHost.Main == null && AgentHost.Launcher != null)
                    await OpenProject(new JsonObject { ["blend_file"] = blendFile });
                RenderWindow window = RequireMain();

                //The scene's own settings become the project's, so nothing has to be read from the file on a node
                (OpenBlenderProject project, _) = await window.AgentOpenProject(blendFile);
                List<string> warnings = new List<string>();
                string engineName = GetString(scene, "engine");
                EngineType? engine = BlenderLink.MapEngine(engineName);
                if (engineName != null && engine == null && GetString(args, "engine") == null)
                    warnings.Add($"The scene uses the {engineName} engine, which BlendFarm can't render with; it renders with {project.Engine} unless you pass engine.");
                double? fps = GetDouble(scene, "fps");
                BlenderPeekResponse peek = new BlenderPeekResponse
                {
                    Success = true,
                    RenderWidth = GetInt(scene, "width") ?? 0,
                    RenderHeight = GetInt(scene, "height") ?? 0,
                    FrameStart = GetInt(scene, "frame_start") ?? project.FrameStart,
                    FrameEnd = GetInt(scene, "frame_end") ?? project.FrameEnd,
                    Samples = GetInt(scene, "samples") ?? 0,
                    Scenes = GetStringList(scene, "scenes")?.ToArray() ?? new string[0],
                    SelectedScene = GetString(scene, "scene"),
                    Cameras = GetStringList(scene, "cameras")?.ToArray() ?? new string[0],
                    SelectedCamera = GetString(scene, "camera")
                };
                if (peek.Scenes.Length == 0 && peek.SelectedScene != null)
                    peek.Scenes = new[] { peek.SelectedScene };
                await window.AgentApplyBlenderScene(project, peek, GetInt(scene, "resolution_percent"), engine,
                    fps.HasValue ? (int?)Math.Max(1, (int)Math.Round(fps.Value)) : null);

                string versionWarning = BlenderLink.VersionWarning(GetString(scene, "blender_version"), window.Version?.Name);
                if (versionWarning != null)
                    warnings.Add(versionWarning);
                if (peek.SelectedCamera == null && GetString(args, "camera") == null)
                    warnings.Add("The scene has no active camera: Blender can't render it. Set one in Blender, or pass camera.");

                JsonObject renderArgs = (JsonObject)args.DeepClone();
                foreach (string name in BlenderSceneOnlyArgs)
                    renderArgs.Remove(name);
                renderArgs["blend_file"] = blendFile;
                int? current = GetInt(scene, "frame_current");
                if (!animation && renderArgs["frame"] == null && current.HasValue)
                    renderArgs["frame"] = current.Value;
                int? step = GetInt(scene, "frame_step");
                if (animation && renderArgs["frame_step"] == null && renderArgs["frames"] == null && step > 1)
                    renderArgs["frame_step"] = step.Value;

                JsonObject summary = new JsonObject
                {
                    ["saved_copy"] = blendFile,
                    ["source_file"] = GetString(scene, "source_file"),
                    ["unsaved_changes_included"] = GetBool(scene, "unsaved_changes") ?? false,
                    ["blender_version"] = GetString(scene, "blender_version"),
                    ["farm_blender_version"] = window.Version?.Name,
                    ["scene"] = peek.SelectedScene,
                    ["camera"] = peek.SelectedCamera,
                    ["engine"] = engineName
                };
                return await Render(renderArgs, animation, token, warnings, result => result["blender_scene"] = summary);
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
                double progress = JobProgress(item);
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
                    ReportJobProgress(item);
                    if (DateTime.UtcNow >= until)
                        return false;
                    await Task.Delay(500, token);
                }
                ReportJobProgress(item);
                return true;
            }

            internal static double JobProgress(QueueItem item)
            {
                if (JobState(item) == "completed")
                    return 1;
                if (item.IsAnimation && item.RunFrames != null && item.RunFrames.Length > 0)
                    return Math.Min(1, item.RunCompletedFrames / (double)item.RunFrames.Length);
                return Math.Max(0, Math.Min(1, item.Progress));
            }

            /// <summary>Sends the job's progress (0-100) to an agent that asked for progress notifications</summary>
            private static void ReportJobProgress(QueueItem item)
            {
                if (McpProgress.Current == null)
                    return;
                string state = JobState(item);
                string message;
                if (state == "rendering" && item.IsAnimation && item.RunFrames != null && item.RunFrames.Length > 0)
                    message = $"{item.Name}: frame {item.RunCurrentFrame} ({item.RunCompletedFrames}/{item.RunFrames.Length} done)";
                else if (state == "rendering")
                    message = $"{item.Name}: rendering {JobProgress(item):P0}";
                else if (state == "queued")
                    message = $"{item.Name}: queued (position {AgentHost.Main?.AgentQueuePosition(item) ?? 0})";
                else
                    message = $"{item.Name}: {state}";
                McpProgress.Report(Math.Round(JobProgress(item) * 100, 1), 100, message);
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

            #region Presets

            private static JsonObject PresetJson(RenderPreset preset)
            {
                JsonObject json = new JsonObject
                {
                    ["name"] = preset.Name,
                    ["built_in"] = preset.BuiltIn,
                    ["width"] = Positive(preset.Width),
                    ["height"] = Positive(preset.Height),
                    ["resolution_percent"] = Positive(preset.RenderScale),
                    ["samples"] = Positive(preset.Samples),
                    ["engine"] = string.IsNullOrEmpty(preset.Engine) ? null : preset.Engine,
                    ["denoiser"] = string.IsNullOrEmpty(preset.Denoiser) ? null : preset.Denoiser,
                    ["format"] = string.IsNullOrEmpty(preset.OutputFormat) ? null : preset.OutputFormat,
                    ["strategy"] = string.IsNullOrEmpty(preset.Strategy) ? null : preset.Strategy,
                    ["chunk_size"] = Positive(preset.ChunkSize)
                };
                if (preset.RestoreProjectSamples)
                    json["note"] = "Samples come from the .blend file.";
                //Leave out what the preset doesn't set: that comes from the .blend
                foreach (string key in json.Where(x => x.Value == null).Select(x => x.Key).ToList())
                    json.Remove(key);
                return json;
            }

            private McpToolResult ListPresets()
            {
                List<RenderPreset> all = RenderPreset.Combine(BlendFarmSettings.Instance.UserPresets);
                return McpToolResult.Json(new JsonObject
                {
                    ["presets"] = new JsonArray(all.Select(x => (JsonNode)PresetJson(x)).ToArray()),
                    ["note"] = "Values a preset leaves out come from the .blend file. Pass the name as preset to a render tool."
                });
            }

            private async Task<McpToolResult> SavePreset(JsonObject args)
            {
                string name = GetString(args, "name", true);
                if (RenderPreset.IsReservedName(name))
                    throw new ToolArgumentException("That name belongs to a built-in preset. Pick another name.");
                if (name.Length > 80)
                    throw new ToolArgumentException("name is too long (80 characters at most)");

                RenderPreset preset = new RenderPreset
                {
                    Name = name,
                    Width = GetInt(args, "width", 1, 65536),
                    Height = GetInt(args, "height", 1, 65536),
                    RenderScale = GetInt(args, "resolution_percent", 1, 1000),
                    Samples = GetInt(args, "samples", 1, 1000000),
                    ChunkSize = GetInt(args, "chunk_size", 16, 65536)
                };
                string engine = GetString(args, "engine");
                if (engine != null)
                    preset.Engine = Enum.TryParse(engine, true, out EngineType parsed) && Enum.IsDefined(typeof(EngineType), parsed)
                        ? parsed.ToString() : throw new ToolArgumentException($"Unknown engine '{engine}'. Use: {string.Join(", ", Enum.GetNames(typeof(EngineType)))}");
                string denoiser = GetString(args, "denoiser");
                if (denoiser != null)
                    preset.Denoiser = Denoisers.FirstOrDefault(x => string.Equals(x, denoiser, StringComparison.OrdinalIgnoreCase))
                        ?? throw new ToolArgumentException($"Unknown denoiser '{denoiser}'. Use: {string.Join(", ", Denoisers)}");
                string format = GetString(args, "format");
                if (format != null)
                    preset.OutputFormat = NormalizeFormat(format) ?? throw new ToolArgumentException($"Unknown format '{format}'. Use: {string.Join(", ", ImageFormats.Formats)}");
                string strategy = GetString(args, "strategy");
                if (strategy != null)
                    preset.Strategy = Enum.TryParse(strategy, true, out RenderStrategy parsed) && Enum.IsDefined(typeof(RenderStrategy), parsed)
                        ? parsed.ToString() : throw new ToolArgumentException($"Unknown strategy '{strategy}'. Use: {string.Join(", ", Enum.GetNames(typeof(RenderStrategy)))}");

                if (PresetJson(preset).Count <= 2)
                    throw new ToolArgumentException("Give at least one setting to store (width, height, resolution_percent, samples, engine, denoiser, format, strategy or chunk_size).");

                bool replaced = RenderPreset.Combine(BlendFarmSettings.Instance.UserPresets).Any(x => string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase));
                RenderWindow window = AgentHost.Main;
                if (window != null)
                    await window.AgentSavePreset(preset);
                else
                {
                    BlendFarmSettings settings = BlendFarmSettings.Instance;
                    settings.UserPresets ??= new List<RenderPreset>();
                    RenderPreset.Upsert(settings.UserPresets, preset);
                    settings.TrySave();
                }
                return McpToolResult.Json(new JsonObject { ["saved"] = true, ["replaced"] = replaced, ["preset"] = PresetJson(preset) });
            }

            private async Task<McpToolResult> DeletePreset(JsonObject args)
            {
                string name = GetString(args, "name", true);
                if (RenderPreset.IsReservedName(name))
                    throw new ToolArgumentException("Built-in presets can't be deleted.");
                BlendFarmSettings settings = BlendFarmSettings.Instance;
                RenderPreset existing = settings.UserPresets?.FirstOrDefault(x => string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase))
                    ?? throw new ToolArgumentException($"No preset named '{name}'. Presets: {string.Join(", ", RenderPreset.Combine(settings.UserPresets).Select(x => x.Name))}");
                RenderWindow window = AgentHost.Main;
                if (window != null)
                    await window.AgentDeletePreset(existing.Name);
                else if (RenderPreset.Remove(settings.UserPresets, existing.Name))
                    settings.TrySave();
                return McpToolResult.Json(new JsonObject { ["deleted"] = existing.Name });
            }

            #endregion

            #region Video

            private async Task<McpToolResult> EncodeVideo(JsonObject args, CancellationToken token)
            {
                string jobId = GetString(args, "job_id");
                string folder = GetString(args, "folder");
                if ((jobId == null) == (folder == null))
                    throw new ToolArgumentException("Give either job_id (an animation job) or folder (a folder of numbered frames).");
                int? fps = GetInt(args, "fps", 1, 240);
                string output = GetString(args, "output_path");
                int timeout = GetInt(args, "timeout_seconds", 5, MaxWaitSeconds) ?? 600;

                List<string> warnings = new List<string>();
                List<string> frames;
                string outputDir;
                string stem;
                if (jobId != null)
                {
                    RenderWindow window = RequireMain();
                    QueueItem item = RequireJob(window, args);
                    if (!item.IsAnimation)
                        throw new ToolArgumentException("That job is a still image, not an animation.");
                    if (item.IsRendering)
                        throw new ToolArgumentException("The job is still rendering. Wait for it (wait_for_job) and encode afterwards.");
                    int[] numbers = item.GetFrameNumbers();
                    frames = numbers.Select(item.GetFramePath).Where(File.Exists).ToList();
                    if (frames.Count > 0 && frames.Count < numbers.Length)
                        warnings.Add($"{numbers.Length - frames.Count} of the job's {numbers.Length} frames aren't on disk; the video has the {frames.Count} that are.");
                    if (!fps.HasValue && item.EncodingFPS > 0)
                        fps = item.EncodingFPS;
                    outputDir = item.SaveTo;
                    stem = AgentVideo.StemFromPattern(item.FrameFormat) ?? SafeFileName(item.Name);
                }
                else
                {
                    string path = Path.GetFullPath(folder);
                    if (!Directory.Exists(path))
                        throw new ToolArgumentException($"Folder not found: {path}");
                    (frames, stem) = AgentVideo.FindFrames(path);
                    outputDir = path;
                    stem ??= SafeFileName(new DirectoryInfo(path).Name);
                }
                if (frames.Count == 0)
                    throw new ToolArgumentException("No rendered frames found to encode.");
                if (frames.Count == 1)
                    warnings.Add("Only one frame: the video is a single still frame.");

                string target;
                if (output == null)
                    target = Path.Combine(outputDir, stem + ".mp4");
                else
                {
                    target = Path.GetFullPath(output);
                    if (LooksLikeFolder(output) && !output.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase))
                        target = Path.Combine(target, stem + ".mp4");
                    else if (!target.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase))
                        target += ".mp4";
                }

                string ffmpeg = RenderWindow.FindFfmpeg(BlendFarmSettings.Instance.FfmpegPath);
                if (ffmpeg == null)
                    return McpToolResult.Error("ffmpeg wasn't found. Install FFmpeg (ffmpeg.org), add it to PATH, or set its path in BlendFarm (Frames > ffmpeg path), then try again.");

                int rate = fps ?? 24;
                RenderWindow main = AgentHost.Main;
                if (main != null)
                    await main.AgentLog($"Agent: encoding {frames.Count} frames to {target} at {rate} fps");
                Task<string> encoding = AgentVideo.Encode(ffmpeg, frames, target, rate);
                Task finished = await Task.WhenAny(encoding, Task.Delay(TimeSpan.FromSeconds(timeout), token));

                JsonObject result = new JsonObject
                {
                    ["frames"] = frames.Count,
                    ["fps"] = rate,
                    ["duration_seconds"] = Math.Round(frames.Count / (double)rate, 2),
                    ["output_file"] = target
                };
                if (finished != encoding)
                {
                    result["finished"] = false;
                    result["note"] = "ffmpeg is still encoding in the background; the file is complete when it stops growing (check get_activity_log).";
                    _ = encoding.ContinueWith(t => main?.AgentLog(t.Status == TaskStatus.RanToCompletion && t.Result == null ? "MP4 encoded: " + target : "MP4 encoding failed: " + (t.Exception?.InnerException?.Message ?? t.Result),
                        t.Status == TaskStatus.RanToCompletion && t.Result == null ? ActivityLogType.Success : ActivityLogType.Error));
                }
                else
                {
                    string error = await encoding;
                    if (error != null)
                    {
                        if (main != null)
                            await main.AgentLog("MP4 encoding failed: " + error, ActivityLogType.Error);
                        return McpToolResult.Error("Encoding failed: " + error);
                    }
                    result["finished"] = true;
                    result["size_mb"] = Math.Round(new FileInfo(target).Length / 1048576.0, 2);
                    if (main != null)
                        await main.AgentLog("MP4 encoded: " + target, ActivityLogType.Success);
                }
                if (warnings.Count > 0)
                    result["warnings"] = new JsonArray(warnings.Select(x => (JsonNode)x).ToArray());
                return McpToolResult.Json(result);
            }

            #endregion

            #region Estimate

            private async Task<McpToolResult> EstimateRender(JsonObject args)
            {
                RenderWindow window = RequireMain();
                string file = GetString(args, "blend_file", true);
                string kind = (GetString(args, "kind") ?? "image").ToLowerInvariant();
                if (kind != "image" && kind != "animation")
                    throw new ToolArgumentException("kind must be image or animation");
                bool animation = kind == "animation";
                double? watts = GetDouble(args, "watts_per_node", 1, 100000);
                double? price = GetDouble(args, "price_per_kwh", 0, 1000000);
                string currency = GetString(args, "currency");
                if (!animation && (args["frame_start"] != null || args["frame_end"] != null || args["frames"] != null || args["frame_step"] != null))
                    throw new ToolArgumentException("frame_start/frame_end/frame_step/frames are for kind \"animation\".");

                RenderRequest request = await PrepareRender(window, args, file);
                RenderManagerSettings settings = request.Settings;
                OpenBlenderProject project = request.Project;

                int frameCount = 1;
                if (animation)
                {
                    try
                    {
                        frameCount = AnimationFrameSelection.Parse(GetInt(args, "frame_start") ?? project.FrameStart, GetInt(args, "frame_end") ?? project.FrameEnd,
                            GetInt(args, "frame_step", 1, 100000) ?? 1, GetString(args, "frames")).Count;
                    }
                    catch (FormatException ex)
                    {
                        throw new ToolArgumentException(ex.Message);
                    }
                    if (frameCount == 0)
                        throw new ToolArgumentException("No frames selected.");
                }

                long pixels = (long)Math.Max(1, settings.OutputWidth) * Math.Max(1, settings.OutputHeight);
                int samples = settings.Samples > 0 ? settings.Samples : Math.Max(1, project.Samples);
                List<RenderNode> usable = window.AgentNodes().Where(x => x.Connected && x.IsEnabled).ToList();

                RenderEstimate estimate = RenderEstimator.Estimate(
                    window.AgentJobs().Where(x => x.Completed && !x.IsFailed && x.Settings != null && x.PriorRunTime.TotalSeconds >= 1)
                        .Select(x => new RenderEstimator.PastJob
                        {
                            SameFile = RenderWindow.SamePath(x.Project?.BlendFile, project.BlendFile),
                            Pixels = (long)Math.Max(1, x.Settings.OutputWidth) * Math.Max(1, x.Settings.OutputHeight),
                            Samples = Math.Max(1, x.Settings.Samples),
                            Frames = x.IsAnimation ? Math.Max(1, x.GetFrameNumbers().Length) : 1,
                            Seconds = x.PriorRunTime.TotalSeconds
                        }).ToList(),
                    usable.Select(x => new RenderEstimator.NodeSpeed { PixelsPerMs = (double)x.PerformanceScorePP, StartupMs = x.StartupCostMs }).ToList(),
                    pixels, samples, frameCount);

                JsonObject result = new JsonObject
                {
                    ["blend_file"] = project.BlendFile,
                    ["kind"] = kind,
                    ["frames"] = frameCount,
                    ["width"] = settings.OutputWidth,
                    ["height"] = settings.OutputHeight,
                    ["samples"] = samples,
                    ["nodes"] = usable.Count
                };
                List<string> notes = new List<string>(request.Warnings);
                if (estimate == null)
                {
                    result["estimate"] = null;
                    notes.Add(usable.Count == 0
                        ? "No render node is connected, so there is nothing to time. Call connect_nodes first."
                        : "BlendFarm has no speed data yet for these nodes. Render a quick draft first (e.g. preset \"Preview\" or resolution_percent 25 with few samples), then estimate again: it scales from that render.");
                }
                else
                {
                    result["estimate"] = new JsonObject
                    {
                        ["seconds"] = Math.Round(estimate.Seconds),
                        ["readable"] = RenderEstimator.Readable(estimate.Seconds),
                        ["range"] = $"{RenderEstimator.Readable(estimate.Seconds * estimate.LowFactor)} to {RenderEstimator.Readable(estimate.Seconds * estimate.HighFactor)}",
                        ["per_frame_seconds"] = animation ? Math.Round(estimate.Seconds / frameCount, 1) : (double?)null,
                        ["confidence"] = estimate.Confidence,
                        ["basis"] = estimate.Basis
                    };
                    if (watts.HasValue)
                    {
                        int nodeCount = Math.Max(1, usable.Count);
                        double kwh = estimate.Seconds / 3600.0 * nodeCount * watts.Value / 1000.0;
                        JsonObject energy = new JsonObject
                        {
                            ["nodes"] = nodeCount,
                            ["watts_per_node"] = watts.Value,
                            ["kwh"] = Math.Round(kwh, 3)
                        };
                        if (price.HasValue)
                        {
                            energy["cost"] = Math.Round(kwh * price.Value, 2);
                            energy["price_per_kwh"] = price.Value;
                            if (currency != null)
                                energy["currency"] = currency;
                        }
                        result["energy"] = energy;
                    }
                    else if (price.HasValue)
                        notes.Add("Give watts_per_node too to estimate the electricity cost.");
                }

                var queue = window.AgentQueueState();
                int ahead = window.AgentJobs().Count(x => x.Active || x.IsRendering);
                if (ahead > 0)
                    result["queue"] = new JsonObject { ["jobs_ahead"] = ahead, ["queue_eta"] = queue.Eta, ["paused"] = queue.Paused };
                if (notes.Count > 0)
                    result["notes"] = new JsonArray(notes.Select(x => (JsonNode)x).ToArray());
                return McpToolResult.Json(result);
            }

            #endregion

            #region Folder

            private async Task<McpToolResult> RenderFolder(JsonObject args, CancellationToken token)
            {
                RenderWindow window = RequireMain();
                string folder = Path.GetFullPath(GetString(args, "folder", true));
                if (!Directory.Exists(folder))
                    throw new ToolArgumentException($"Folder not found: {folder}");
                bool recursive = GetBool(args, "recursive") ?? false;
                string kind = (GetString(args, "kind") ?? "image").ToLowerInvariant();
                if (kind != "image" && kind != "animation")
                    throw new ToolArgumentException("kind must be image or animation");
                bool animation = kind == "animation";
                int maxFiles = GetInt(args, "max_files", 1, MaxFolderFiles) ?? 50;
                string root = GetString(args, "output_dir");
                if (root != null)
                    root = Path.GetFullPath(root);
                if (!animation && (args["frame_start"] != null || args["frame_end"] != null || args["frames"] != null || args["frame_step"] != null || args["encode_mp4"] != null))
                    throw new ToolArgumentException("frame_start/frame_end/frame_step/frames/encode_mp4 are for kind \"animation\".");
                if (animation && args["frame"] != null)
                    throw new ToolArgumentException("For kind \"animation\" use frame_start/frame_end or frames, not frame.");

                List<string> files = FindBlendFiles(folder, recursive);
                if (files.Count == 0)
                    throw new ToolArgumentException($"No .blend files in {folder}" + (recursive ? " or its subfolders." : " (set recursive to include subfolders)."));
                if (files.Count > maxFiles)
                    throw new ToolArgumentException($"{files.Count} .blend files found, more than max_files ({maxFiles}). Raise max_files (up to {MaxFolderFiles}) if that's intended.");

                JsonArray jobs = new JsonArray();
                JsonArray failed = new JsonArray();
                List<string> outputNames = new List<string>();
                for (int i = 0; i < files.Count; i++)
                {
                    token.ThrowIfCancellationRequested();
                    string file = files[i];
                    McpProgress.Report(i, files.Count, $"Queuing {Path.GetFileName(file)} ({i + 1}/{files.Count})");

                    JsonObject fileArgs = (JsonObject)args.DeepClone();
                    foreach (string key in new[] { "folder", "recursive", "kind", "max_files", "output_dir" })
                        fileArgs.Remove(key);
                    fileArgs["blend_file"] = file;
                    if (root != null)
                    {
                        //Same file names in different subfolders get their own output folder
                        string name = SafeFileName(Path.GetFileNameWithoutExtension(file));
                        string unique = name;
                        for (int n = 2; outputNames.Contains(unique, StringComparer.OrdinalIgnoreCase); n++)
                            unique = $"{name}_{n}";
                        outputNames.Add(unique);
                        string target = Path.Combine(root, unique);
                        if (animation)
                            fileArgs["output_dir"] = target;
                        else
                            fileArgs["output_path"] = target + Path.DirectorySeparatorChar;
                    }

                    try
                    {
                        RenderRequest request = await PrepareRender(window, fileArgs, file);
                        QueueItem item = await Enqueue(window, request, fileArgs, animation);
                        JsonObject job = new JsonObject
                        {
                            ["blend_file"] = file,
                            ["job_id"] = item.ID,
                            ["state"] = JobState(item),
                            ["output"] = animation ? item.SaveTo : (item.OutputPath ?? item.SaveTo)
                        };
                        //The node-related warnings are the same for every file: reported once below
                        List<string> own = request.Warnings.Where(x => !x.Contains("No render node is connected")).ToList();
                        if (own.Count > 0)
                            job["warnings"] = new JsonArray(own.Select(x => (JsonNode)x).ToArray());
                        jobs.Add(job);
                    }
                    catch (Exception ex) when (!(ex is OperationCanceledException))
                    {
                        failed.Add(new JsonObject { ["blend_file"] = file, ["error"] = ex.Message });
                    }
                }
                McpProgress.Report(files.Count, files.Count, $"Queued {jobs.Count} of {files.Count} files");
                await window.AgentLog($"Agent queued {jobs.Count} render(s) from {folder}");

                List<string> warnings = new List<string>();
                AddQueueWarnings(window, warnings);
                JsonObject result = new JsonObject
                {
                    ["folder"] = folder,
                    ["files"] = files.Count,
                    ["queued"] = jobs.Count,
                    ["jobs"] = jobs
                };
                if (failed.Count > 0)
                    result["failed"] = failed;
                if (warnings.Count > 0)
                    result["warnings"] = new JsonArray(warnings.Select(x => (JsonNode)x).ToArray());
                if (jobs.Count > 0)
                    result["next_step"] = "The jobs render one after another. Follow them with list_jobs, or wait_for_job on a job_id.";
                return McpToolResult.Json(result);
            }

            #endregion
        }

        /// <summary>The .blend files in a folder (not Blender's .blend1 backups), sorted by path</summary>
        public static List<string> FindBlendFiles(string folder, bool recursive)
        {
            EnumerationOptions options = new EnumerationOptions
            {
                RecurseSubdirectories = recursive,
                IgnoreInaccessible = true,
                MatchCasing = MatchCasing.CaseInsensitive
            };
            return Directory.EnumerateFiles(folder, "*.blend", options)
                .Where(x => x.EndsWith(".blend", StringComparison.OrdinalIgnoreCase))
                .OrderBy(x => x, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        /// <summary>Finds a preset by name, or by the start of its name when that is unambiguous ("Preview", "Final")</summary>
        public static RenderPreset FindPreset(string name)
        {
            List<RenderPreset> all = RenderPreset.Combine(BlendFarmSettings.Instance?.UserPresets);
            RenderPreset exact = all.FirstOrDefault(x => string.Equals(x.Name, name.Trim(), StringComparison.OrdinalIgnoreCase));
            if (exact != null)
                return exact;
            List<RenderPreset> partial = all.Where(x => x.Name.StartsWith(name.Trim(), StringComparison.OrdinalIgnoreCase)).ToList();
            if (partial.Count == 1)
                return partial[0];
            throw new ToolArgumentException($"No preset named '{name}'. Presets: {string.Join(", ", all.Select(x => x.Name))}");
        }
    }
}
