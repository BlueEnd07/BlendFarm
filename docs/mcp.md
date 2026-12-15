# Using BlendFarm from AI agents (MCP)

BlendFarm has a built-in [Model Context Protocol](https://modelcontextprotocol.io) server, so AI agents such as Claude (Desktop, Code), Hermes and other MCP clients can open `.blend` files, start renders on your farm, watch the queue and look at the results.

Agents work through the same render queue, nodes and activity log as you do, so anything an agent starts shows up in the BlendFarm window.

## How it connects

- While BlendFarm runs, it listens at **`http://127.0.0.1:15180/mcp`**. This is on your own computer only: other machines on the network can't reach it, and it needs no firewall rule or admin rights.
- **`LogicReinc.BlendFarm.exe --mcp`** is the same server for agents that start a command (stdin/stdout). It forwards to the running BlendFarm, and **starts BlendFarm if it isn't running** the first time the agent uses a tool. Just listing the tools never opens the app.

Turn it on or off in the **Settings** tab, under *Notifications & System*: **Let AI agents use BlendFarm (MCP)**. It is on by default. The port is `AgentApiPort` in `ClientSettings`.

## Setup

Replace `C:\BlendFarm` with the folder BlendFarm is in.

### Claude Code

```bash
# Starts BlendFarm when needed
claude mcp add blendfarm -- "C:\BlendFarm\LogicReinc.BlendFarm.exe" --mcp

# Or, when BlendFarm is already running
claude mcp add --transport http blendfarm http://127.0.0.1:15180/mcp
```

### Claude Desktop

Settings → Developer → Edit Config, then add to `claude_desktop_config.json`:

```json
{
  "mcpServers": {
    "blendfarm": {
      "command": "C:\\BlendFarm\\LogicReinc.BlendFarm.exe",
      "args": ["--mcp"]
    }
  }
}
```

Restart Claude Desktop.

### Hermes Agent

In `~/.hermes/config.yaml`:

```yaml
mcp_servers:
  blendfarm:
    command: "C:\\BlendFarm\\LogicReinc.BlendFarm.exe"
    args: ["--mcp"]
```

or, with BlendFarm already running:

```yaml
mcp_servers:
  blendfarm:
    url: "http://127.0.0.1:15180/mcp"
```

### Other MCP clients

Use the command `LogicReinc.BlendFarm.exe --mcp` (stdio), or the Streamable HTTP endpoint `http://127.0.0.1:15180/mcp`. `--port <n>` makes the stdio bridge use another port. `--no-launch` stops it from starting BlendFarm.

An agent on a **different** computer can't reach the HTTP endpoint (it only listens on 127.0.0.1). Run the agent on the computer with BlendFarm, or use the `--mcp` command there through the agent's remote/SSH support.

## Tools

| Tool | What it does |
| --- | --- |
| `get_status` | Start screen or main window, Blender version, nodes, queue, the job rendering now. Call this first. |
| `list_nodes` | Every render node: connected, enabled, device, hardware, activity, last error. |
| `connect_nodes` | Connect nodes and install the project's Blender version on them. |
| `set_node_enabled` | Turn a node's "Use for rendering" on or off. |
| `open_project` | Open a `.blend` (on the start screen this opens the main window, optionally with a chosen Blender version). |
| `inspect_project` | Scenes, cameras, resolution, frame range and samples from the `.blend`. |
| `render_image` | Queue a still. Resolution, samples, frame, scene, camera, engine, denoiser, format, output file. |
| `render_animation` | Queue an animation: a range, every Nth frame or a list like `1-50, 75`; file naming; skip existing; MP4. |
| `render_blender_scene` | Render the scene open in Blender right now, unsaved changes included: Blender saves a copy and it is queued with the scene's own settings. For agents that also use the Blender MCP. See [blender-addon.md](blender-addon.md). |
| `list_jobs` / `get_job` | Queue jobs and their state, progress, output files and failed frames. `get_job` can attach the image. |
| `wait_for_job` | Wait until a job finishes (or a timeout), optionally with the image. |
| `cancel_job` / `remove_job` / `retry_job` | Stop, remove, or re-queue a job (a failed animation can retry only its failed frames). |
| `pause_queue` / `resume_queue` | Pause (optionally stopping the current job) or resume the queue. |
| `get_activity_log` | Recent activity log lines, optionally only warnings and errors. |
| `view_image` | Show any PNG/JPEG/BMP/WebP on this computer to the agent, scaled down. |
| `list_presets` / `save_preset` / `delete_preset` | The render presets (built-in Preview and Final, plus your own). Every render tool takes `preset`; arguments given next to it override it. Presets saved by an agent appear in BlendFarm's preset list. |
| `encode_video` | Encode an animation job's frames, or any folder of numbered frames, into an H.264 MP4 with ffmpeg. Returns the video's path. |
| `estimate_render` | How long a render would take on the connected nodes, and with `watts_per_node` and `price_per_kwh` the electricity used and its cost. Nothing is rendered. |
| `render_folder` | Queue a render (still or animation) of every `.blend` in a folder, optionally its subfolders, with the same settings. Each file gets its own output folder. |

Settings an agent leaves out come from the `.blend` file. Without an output path, renders are saved to `Documents\BlendFarm Renders\<project>\`.

### How estimates work

Render time grows roughly with pixels × samples × frames. `estimate_render` scales from the last renders of the **same file** when there are some (confidence "medium", range about −25% to +40%). Otherwise it uses earlier renders of other files, or the speed the nodes measured on recent renders (confidence "low", can be off by 3× either way, because scenes differ in how heavy they are). For a good estimate of a long animation, render one quick draft frame first (`preset: "Preview"`), then estimate.

The cost is `hours × nodes × watts_per_node ÷ 1000 × price_per_kwh`. BlendFarm can't measure power, so `watts_per_node` is your guess: a desktop with a GPU rendering draws about 300–600 W.

## Progress

`wait_for_job`, `connect_nodes`, `encode_video`, `render_folder`, and renders with `wait_seconds` send `notifications/progress` while they run, when the agent asks for progress (a `progressToken`). Over HTTP the reply is then a short `text/event-stream` with the progress messages followed by the result. The `--mcp` command passes them through. Clients that don't ask for progress get the plain answer as before.

## Resources

The same information is also available as read-only MCP resources, for clients that show or attach resources:

| URI | Contents |
| --- | --- |
| `blendfarm://status` | Same as `get_status` |
| `blendfarm://nodes` | Same as `list_nodes` |
| `blendfarm://queue` | Same as `list_jobs` |
| `blendfarm://presets` | Same as `list_presets` |
| `blendfarm://log` | The last 100 activity log lines (text) |
| `blendfarm://jobs/{job_id}` | Same as `get_job` |

## Example

> Render `D:\Projects\kitchen.blend` at 50% with 64 samples from the `CloseUp` camera, then show me the result.

The agent calls `render_image` with `resolution_percent: 50, samples: 64, camera: "CloseUp"`, then `wait_for_job` with `include_preview: true`, and gets the finished image back.

> How long would the whole kitchen animation take at full quality, and what would it cost at ₹8 per kWh?

The agent calls `estimate_render` with `kind: "animation", watts_per_node: 450, price_per_kwh: 8, currency: "INR"`.

> Render a preview of every file in `D:\Projects\Clients\Acme` and make an MP4 of the turntable when it's done.

The agent calls `render_folder` with `preset: "Preview"`, then `encode_video` with the animation job's `job_id`.

## Working together with the Blender MCP

An agent connected to both the [Blender MCP](https://github.com/ahujasid/blender-mcp) and BlendFarm can build or change a scene in Blender and render it on the farm in one go:

> Add a warm key light from the left, then render it on the farm at full quality and show me.

The agent edits the scene through the Blender MCP, calls `render_blender_scene` with `preset: "Final"`, then `wait_for_job` with `include_preview: true`. BlendFarm reaches Blender through the MCP for Blender add-on's server (port 9876), so nothing needs saving first. Without an agent, the BlendFarm add-on for Blender does the same from a button. Both are described in [blender-addon.md](blender-addon.md).

## Security

- Only programs on this computer can connect. Requests that come from a web page (a foreign `Origin` or `Host` header) are refused, so a website can't drive your farm.
- An agent can do what you can do in the BlendFarm window: render any `.blend` it is given (Blender files can contain scripts) and write renders to any folder. Only connect agents you trust, and turn agent access off in Settings when you don't use it.
