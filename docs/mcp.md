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
| `list_jobs` / `get_job` | Queue jobs and their state, progress, output files and failed frames. `get_job` can attach the image. |
| `wait_for_job` | Wait until a job finishes (or a timeout), optionally with the image. |
| `cancel_job` / `remove_job` / `retry_job` | Stop, remove, or re-queue a job (a failed animation can retry only its failed frames). |
| `pause_queue` / `resume_queue` | Pause (optionally stopping the current job) or resume the queue. |
| `get_activity_log` | Recent activity log lines, optionally only warnings and errors. |
| `view_image` | Show any PNG/JPEG/BMP/WebP on this computer to the agent, scaled down. |

Settings an agent leaves out come from the `.blend` file. Without an output path, renders are saved to `Documents\BlendFarm Renders\<project>\`.

## Example

> Render `D:\Projects\kitchen.blend` at 50% with 64 samples from the `CloseUp` camera, then show me the result.

The agent calls `render_image` with `resolution_percent: 50, samples: 64, camera: "CloseUp"`, then `wait_for_job` with `include_preview: true`, and gets the finished image back.

## Security

- Only programs on this computer can connect. Requests that come from a web page (a foreign `Origin` or `Host` header) are refused, so a website can't drive your farm.
- An agent can do what you can do in the BlendFarm window: render any `.blend` it is given (Blender files can contain scripts) and write renders to any folder. Only connect agents you trust, and turn agent access off in Settings when you don't use it.
