# Rendering from inside Blender

There are two ways to send the scene you have open in Blender to BlendFarm, without saving it or opening it in BlendFarm yourself:

- **The BlendFarm add-on for Blender.** A **BlendFarm** tab in the 3D view's sidebar with a **Render on farm** button, the nodes, the queue and the job's progress.
- **AI agents that use the Blender MCP.** An agent connected to both the Blender MCP and BlendFarm's MCP can call `render_blender_scene`, which renders whatever is open in Blender on the farm.

Both need BlendFarm running on the same computer, with **Settings → Let AI agents use BlendFarm (MCP)** on (it is on by default).

## How it works

Blender saves a **copy** of the open file, unsaved changes included, as `<name>_blendfarm.blend`. The file you have open is not touched: it keeps its name and its unsaved state.

- The copy goes **next to your file**, so textures with relative paths keep working on the render nodes.
- An untitled scene, or one whose folder can't be written to, goes to `Documents\BlendFarm Renders\From Blender\`. You can choose another folder: **Copies of the scene** in the add-on preferences, or `save_folder` for agents.
- Each render overwrites the previous copy of the same file, so BlendFarm keeps one project tab per file, and only the changed parts are sent to the nodes again.

BlendFarm takes the render settings from the Blender scene: resolution and percentage, samples, engine (Cycles or Eevee), active scene and camera, frame range, frame step and frame rate. A still renders the frame you are on. A preset, or anything you set in the panel or an agent passes, overrides those settings.

A job renders the copy as it is **when the job starts**. So if you send another render while an earlier one is still waiting in the queue, the earlier one renders your latest changes too.

## The add-on

### Install

1. Download `BlendFarm-Blender-Addon-v<version>.zip` from the release (or zip the `BlenderAddon\blendfarm` folder yourself, with the folder inside the zip).
2. In Blender (4.2 or newer): **Edit → Preferences → Get Extensions → ⌄ (top right) → Install from Disk...** and pick the zip. In Blender 3.6 to 4.1: **Preferences → Add-ons → Install...**
3. Optional, in the add-on's preferences:
   - **BlendFarm app**: the path of `LogicReinc.BlendFarm.exe`, so the panel's **Start BlendFarm** button can start it.
   - **BlendFarm port**: only if you changed `AgentApiPort` (default 15180).
   - **Copies of the scene**: a fixed folder for the saved copies.
   - **Load finished stills into Blender**: on by default.

### Use

Open the sidebar in the 3D view (**N**) and choose the **BlendFarm** tab. It works next to the MCP for Blender tab, and doesn't need it.

- The top line shows how many nodes are ready. **Connect nodes** appears when none is connected, and **Start BlendFarm** when the app isn't running.
- **Still** or **Animation**, an optional **Preset** from BlendFarm, and optional **Samples** and **Resolution %** overrides (e.g. 25% for a quick draft). Animations can take exact **Frames** (`1-50, 75`) and **Make MP4**.
- **Render on farm** saves the copy and queues it. The same button is in the **Render** menu: **Render on BlendFarm**.
- The job box shows the queue position or progress, with **Cancel** while it runs. When it is done: **Open output**, the folder, and **Load into Blender**. A finished still is loaded as the **BlendFarm Result** image and shown in any open Image Editor.

The job also shows up in BlendFarm's queue like any other job.

## For AI agents: `render_blender_scene`

Connect the agent to both MCP servers (the Blender MCP and BlendFarm, see [mcp.md](mcp.md)). Then the agent can do this:

> Make the lamp warmer, then render it on the farm at full quality.

The agent edits the scene through the Blender MCP, then calls `render_blender_scene` (with `preset: "Final"`, for example) and `wait_for_job` with `include_preview: true`.

`render_blender_scene` reaches Blender through the **MCP for Blender** add-on's server (port 9876, the one the Blender MCP uses), so that server must be running in Blender (sidebar → MCP for Blender → *Connect to MCP server*). It takes the same arguments as `render_image` and `render_animation` (`kind: "animation"` for an animation), without `blend_file`, plus:

| Argument | What it does |
| --- | --- |
| `kind` | `image` (default, Blender's current frame) or `animation` (the scene's frame range). |
| `save_folder` | Folder for the copy, instead of next to the file. |
| `blender_port` | The MCP for Blender add-on's port, if not 9876. |

The answer is the job, plus a `blender_scene` section: the saved copy, the source file, whether unsaved changes were included, the scene, camera and engine, and Blender's version next to the farm's.

## Things to know

- **Blender versions.** The farm renders with the Blender version BlendFarm was started with (shown at the top of the panel, chosen on BlendFarm's start screen). If your Blender is newer, you get a warning: features newer than the farm's version may be missing or look different.
- **Workbench** isn't a BlendFarm engine. Such a scene renders with the project's engine (Cycles) unless you pass `engine`.
- **External files.** Textures and linked libraries are sent to the nodes the same way as for any `.blend` BlendFarm renders. Relative paths work because the copy sits next to your file. For files you save elsewhere, **File → External Data → Pack Resources** first is the safest choice.
- **Large scenes.** Saving the copy takes as long as saving the file, and Blender waits for it, as it does with Ctrl+S.
