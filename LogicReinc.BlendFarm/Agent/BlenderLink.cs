using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace LogicReinc.BlendFarm.Agent
{
    /// <summary>
    /// Gets the scene that is open in the user's Blender into a .blend file BlendFarm can render.
    /// It asks the "MCP for Blender" add-on (its socket on 127.0.0.1:9876, the one the Blender MCP server uses) to save a copy of the
    /// open file, unsaved changes included, and to describe it. The BlendFarm Blender add-on saves the copy itself and passes the
    /// same description as render_blender_scene's blender_scene argument.
    /// </summary>
    public static class BlenderLink
    {
        public const int DefaultPort = 9876;
        public const string Marker = "BLENDFARM_SCENE:";
        public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(300);

        /// <summary>Where copies of never-saved (untitled) scenes go, and copies that can't be written next to their file</summary>
        public static string DefaultSnapshotFolder() => Path.Combine(AgentTools.DefaultOutputRoot(), "From Blender");

        /// <summary>
        /// Python run inside Blender. Saves a copy of the open file as &lt;name&gt;_blendfarm.blend (next to the file, so relative
        /// texture paths keep working, else in the fallback folder) and prints a description of it after the marker.
        /// Keep in sync with snapshot_scene() in the BlendFarm Blender add-on (BlenderAddon/blendfarm/__init__.py).
        /// </summary>
        private const string SnapshotScript = @"
import bpy, os, json

def _blendfarm_save_copy(path):
    kwargs = dict(filepath=path, copy=True, relative_remap=True)
    try:
        bpy.ops.wm.save_as_mainfile(**kwargs)
    except RuntimeError:
        wm = bpy.context.window_manager
        if not wm.windows or not hasattr(bpy.context, 'temp_override'):
            raise
        with bpy.context.temp_override(window=wm.windows[0]):
            bpy.ops.wm.save_as_mainfile(**kwargs)

def _blendfarm_snapshot(fallback_folder, folder_override):
    scene = bpy.context.scene
    source = bpy.data.filepath
    name = os.path.splitext(os.path.basename(source))[0] if source else 'untitled'
    if folder_override:
        folders = [folder_override]
    else:
        folders = ([os.path.dirname(source)] if source else []) + [fallback_folder]
    target, errors = None, []
    for folder in folders:
        path = os.path.join(folder, name + '_blendfarm.blend')
        try:
            os.makedirs(folder, exist_ok=True)
            if os.path.exists(path):
                os.remove(path)
            _blendfarm_save_copy(path)
            target = path
            break
        except Exception as error:
            errors.append(folder + ': ' + str(error))
    if target is None:
        raise RuntimeError('Could not save a copy of the scene. ' + '; '.join(errors))
    render = scene.render
    engine = render.engine
    if engine == 'CYCLES':
        samples = scene.cycles.samples
    else:
        samples = getattr(getattr(scene, 'eevee', None), 'taa_render_samples', None)
    return {
        'blend_file': target,
        'source_file': source or None,
        'unsaved_changes': bool(bpy.data.is_dirty),
        'blender_version': bpy.app.version_string,
        'blender_version_tuple': list(bpy.app.version),
        'scene': scene.name,
        'scenes': [s.name for s in bpy.data.scenes],
        'camera': scene.camera.name if scene.camera else None,
        'cameras': [o.name for o in scene.objects if o.type == 'CAMERA'],
        'width': render.resolution_x,
        'height': render.resolution_y,
        'resolution_percent': render.resolution_percentage,
        'frame_start': scene.frame_start,
        'frame_end': scene.frame_end,
        'frame_current': scene.frame_current,
        'frame_step': scene.frame_step,
        'fps': render.fps / (render.fps_base or 1),
        'engine': engine,
        'samples': samples,
    }

print('" + Marker + @"' + json.dumps(_blendfarm_snapshot(__FALLBACK__, __OVERRIDE__)))
";

        /// <summary>A string as a Python literal (a JSON string is one)</summary>
        public static string PythonString(string value) => value == null ? "None" : JsonValue.Create(value).ToJsonString();

        public static string BuildScript(string fallbackFolder, string folderOverride) =>
            SnapshotScript.Replace("__FALLBACK__", PythonString(fallbackFolder)).Replace("__OVERRIDE__", PythonString(folderOverride));

        /// <summary>Asks the Blender on this computer to save a copy of its open scene; returns the scene's description</summary>
        public static async Task<JsonObject> SaveOpenScene(int port, string folderOverride, CancellationToken token)
        {
            JsonObject command = new JsonObject
            {
                ["type"] = "execute_code",
                ["params"] = new JsonObject { ["code"] = BuildScript(DefaultSnapshotFolder(), folderOverride) }
            };

            using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(Timeout);
            using TcpClient client = new TcpClient();
            try
            {
                await client.ConnectAsync("127.0.0.1", port, timeout.Token);
            }
            catch (Exception ex) when (ex is SocketException || ex is OperationCanceledException && !token.IsCancellationRequested)
            {
                throw new ToolArgumentException(
                    $"Couldn't reach Blender on port {port}. Open Blender, and in the 3D view's sidebar (N) start the MCP for Blender server " +
                    "(\"Connect to MCP server\"). Or use the BlendFarm panel's \"Render on farm\" button in Blender, or save the file and use render_image.");
            }

            NetworkStream stream = client.GetStream();
            byte[] request = Encoding.UTF8.GetBytes(command.ToJsonString());
            await stream.WriteAsync(request, 0, request.Length, timeout.Token);

            //The add-on answers with one JSON object and no delimiter: read until it parses
            List<byte> received = new List<byte>();
            byte[] buffer = new byte[65536];
            JsonNode reply = null;
            try
            {
                while (reply == null)
                {
                    int read = await stream.ReadAsync(buffer, 0, buffer.Length, timeout.Token);
                    if (read == 0)
                        throw new InvalidOperationException("Blender closed the connection without answering.");
                    received.AddRange(buffer.Take(read));
                    reply = TryParse(received);
                }
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested)
            {
                throw new InvalidOperationException($"Blender didn't answer within {Timeout.TotalSeconds:0} seconds (it may be busy, e.g. rendering locally).");
            }
            return ParseReply(reply);
        }

        private static JsonNode TryParse(List<byte> bytes)
        {
            try
            {
                return JsonNode.Parse(bytes.ToArray());
            }
            catch (JsonException)
            {
                return null; //incomplete
            }
        }

        /// <summary>The scene description in the add-on's answer to execute_code, or the error it reported</summary>
        public static JsonObject ParseReply(JsonNode reply)
        {
            string status = (reply?["status"] as JsonValue)?.TryGetValue(out string s) == true ? s : null;
            if (status != "success")
            {
                string message = (string)reply?["message"] ?? "no answer";
                throw new InvalidOperationException("Blender couldn't save the scene: " + DescribeError(message));
            }
            JsonNode result = reply["result"];
            string output = result is JsonObject obj ? (string)obj["result"] : (string)result;
            string line = (output ?? "").Split('\n').Select(x => x.Trim()).LastOrDefault(x => x.StartsWith(Marker));
            if (line == null)
                throw new InvalidOperationException("Blender ran the save but didn't describe the scene. Output: " + Shorten(output));
            return ValidateScene((JsonObject)JsonNode.Parse(line.Substring(Marker.Length)));
        }

        /// <summary>execute_code errors are JSON with the exception's message and traceback: keep the message</summary>
        private static string DescribeError(string message)
        {
            try
            {
                if (JsonNode.Parse(message) is JsonObject error && error["message"] != null)
                    return $"{(string)error["exception_type"]}: {(string)error["message"]}";
            }
            catch (JsonException) { }
            return Shorten(message);
        }

        private static string Shorten(string text)
        {
            text = text ?? "";
            return text.Length > 600 ? text.Substring(0, 600) + "..." : text;
        }

        /// <summary>Checks a scene description (from Blender or from the add-on's blender_scene argument)</summary>
        public static JsonObject ValidateScene(JsonObject scene)
        {
            if (scene == null)
                throw new ToolArgumentException("blender_scene must be an object.");
            string file = AgentTools.GetString(scene, "blend_file", true);
            string path = Path.GetFullPath(file);
            if (!path.EndsWith(".blend", StringComparison.OrdinalIgnoreCase))
                throw new ToolArgumentException("blender_scene.blend_file isn't a .blend file: " + path);
            if (!File.Exists(path))
                throw new ToolArgumentException("The saved copy of the scene wasn't found: " + path);
            scene["blend_file"] = path;
            return scene;
        }

        /// <summary>BlendFarm's engine for a Blender engine id (CYCLES, BLENDER_EEVEE, BLENDER_EEVEE_NEXT, ...), or null if it has none</summary>
        public static Shared.EngineType? MapEngine(string blenderEngine)
        {
            if (string.IsNullOrEmpty(blenderEngine))
                return null;
            string upper = blenderEngine.ToUpperInvariant();
            if (upper == "CYCLES")
                return Shared.EngineType.Cycles;
            if (upper.Contains("EEVEE"))
                return Shared.EngineType.Eevee;
            return null;
        }

        private static readonly Regex VersionNumbers = new Regex(@"(\d+)\.(\d+)");

        /// <summary>(major, minor) of "blender-4.2.3", "4.2.3 LTS" and the like</summary>
        public static (int Major, int Minor)? ParseVersion(string text)
        {
            if (string.IsNullOrEmpty(text))
                return null;
            Match match = VersionNumbers.Match(text);
            if (!match.Success)
                return null;
            return (int.Parse(match.Groups[1].Value), int.Parse(match.Groups[2].Value));
        }

        /// <summary>A warning when the scene comes from a newer Blender than the farm renders with</summary>
        public static string VersionWarning(string sceneVersion, string farmVersion)
        {
            var scene = ParseVersion(sceneVersion);
            var farm = ParseVersion(farmVersion);
            if (scene == null || farm == null)
                return null;
            if (scene.Value.Major > farm.Value.Major || (scene.Value.Major == farm.Value.Major && scene.Value.Minor > farm.Value.Minor))
                return $"The scene was saved with Blender {scene.Value.Major}.{scene.Value.Minor}, but the farm renders with {farmVersion}. " +
                    "Features newer than that version may be missing or look different. Pick a matching Blender version on BlendFarm's start screen.";
            return null;
        }
    }
}
