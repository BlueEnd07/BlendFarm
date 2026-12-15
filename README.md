# BlendFarm

BlendFarm is a network render farm for Blender. Use the spare computers on your local network to help render one image, an animation or a live viewport preview. Nothing needs to be installed in Blender, and there's no installer: unzip and run.

![BlendFarm rendering one image across several machines](.resources/example.gif)

## What it does

- **Splits renders across machines.** One image is cut into strips or tiles, and each computer (a "render node") renders its own share. Animations are shared out frame by frame.
- **Faster machines take more work.** Nodes ask for the next piece when they finish, so a fast GPU box isn't left waiting on a slow laptop. Failed pieces are retried, and idle nodes pick up leftover work near the end.
- **CPU and GPU.** Choose CPU, CUDA/OptiX, OpenCL, HIP, Metal or oneAPI for each node, or benchmark nodes to compare their speed.
- **Manages Blender for you.** Choose a Blender version and every node downloads it automatically. You can also use your own custom Blender build.
- **Finds nodes on its own.** Render nodes on the same network appear in the client automatically. If they don't, add them by IP address.
- **Live preview.** See the image come together as tiles finish, and re-render quickly while you tweak the scene.
- **Render queue.** Line up several jobs and let them run one after another. Pause, resume, schedule a start time, edit queued jobs and retry failed ones.
- **Animation tools.** Render every Nth frame or a frame list like `1-50, 75, 100-120`. See which frames failed and re-render only those. Optionally encode an MP4 with ffmpeg when the animation is done.
- **Preview and history.** Zoom and pan the result, compare before/after with a slider, and browse past renders with thumbnails.
- **Comfort features.** Drag a `.blend` onto the window, keyboard shortcuts (F1 lists them), presets, a filterable activity log, desktop notifications, and the PC stays awake while rendering.
- **Node control.** Turn a node off without removing it, act on several nodes at once, and nodes reconnect automatically after a dropout, with a plain reason when they can't connect.
- **Render nodes without admin rights.** A node can connect *out* to your main computer instead of waiting for it, so a brand-new PC needs no firewall rule and no admin password.
- **Works with AI agents (MCP).** Claude, Hermes and other MCP clients can open `.blend` files, start renders (one file, or a whole folder), estimate render time and electricity cost, use your presets, make MP4s, watch the queue with live progress and look at the results, through the same queue you see. Together with the Blender MCP, an agent can render the scene open in Blender. See [docs/mcp.md](docs/mcp.md).
- **Blender add-on.** Render the open scene on the farm from a button in Blender's sidebar, and follow its progress there. See [docs/blender-addon.md](docs/blender-addon.md).
- **Portable, updates itself.** Runs from any folder without installing, updates in place from GitHub with one click, and reuses the firewall permission an older BlendFarm on the PC already has, so you're not asked for an admin password again. Settings and Blender downloads live next to the app (or in `%LOCALAPPDATA%\BlendFarm` if that folder is read-only).

## How it works

There are two programs:

| Program | Run it on | What it does |
| --- | --- | --- |
| **BlendFarm** (desktop app) | Your main computer | Open a `.blend` file, choose settings, start renders and see the results. It also has a built-in render node, so it can render on its own. |
| **BlendFarm Server** (render node) | Every other computer that should help | Runs in a console window, waits for work from the desktop app and renders it with Blender. |

The desktop app sends the `.blend` file to each node, and every node renders its part and sends the pixels back. The app then puts the final image together.

## Install

Download the latest release from the [Releases page](https://github.com/BlueEnd07/BlendFarm/releases):

- `BlendFarm-<version>-win-x64-portable.zip` / `-linux-x64.zip`: the desktop app
- `BlendFarm-Server-<version>-win-x64-portable.zip` / `-linux-x64.zip`: the render node

> Use the same BlendFarm version on the desktop app and on every render node.

### Windows

The Windows zips are portable: no installer, no subfolder inside the zip. Unzip into a folder and run.

**No admin password on the render node? Use "connect out" mode** (see below). Otherwise:

Pick a permanent folder (for example `C:\BlendFarm`) and keep BlendFarm there. Windows Firewall remembers permission per exe **path**, so a copy in a new folder (Downloads, a new version's folder) gets asked about again.

1. Unzip **BlendFarm** on your main computer and run `LogicReinc.BlendFarm.exe`.
2. Unzip **BlendFarm Server** on each helper computer into its permanent folder and run `LogicReinc.BlendFarm.Server.exe`.
3. Each render node needs **TCP port 15000** open for incoming connections. Once per computer, have an admin double-click **`Allow BlendFarm through Firewall.bat`** in that folder. It:
   - removes every old BlendFarm firewall rule, including the "Block" rules Windows adds when a prompt is cancelled (they override any "Allow"),
   - allows the BlendFarm exes in that folder, and TCP `15000` / UDP `16342` for any folder.

**Updating (no admin needed):**

- **Desktop app:** click **Updates** (top right of Render Control). BlendFarm checks GitHub, and if there's a newer release it downloads it, installs it in the same folder and restarts. The button turns into **Update to vX.Y.Z** when a new version is out.
- **Render node:** close the server window and double-click **`Update BlendFarm Server.bat`**. It installs the latest release in the same folder and starts the server again. The server also prints a notice at startup when an update is out. On Linux, run it once with `--update`.

Updates replace the files in place, so the exe keeps its path and the firewall keeps allowing it. Settings, nodes, history and downloaded Blender versions are kept.

**Already allowed an older BlendFarm on this PC?** If you start a new BlendFarm from a folder Windows hasn't allowed yet, it looks for another BlendFarm folder on the PC that is already allowed through the firewall (same exe, an "Allow" rule for your network type, no "Block" rule). It then installs itself into that folder and restarts from there. No admin password is needed, and Blender versions already downloaded in that folder are reused. If that folder already has the same or a newer version, it simply starts that one. Start with `--no-relocate` to skip this.

To do the same by hand, with a backup, double-click **`Install into allowed folder.bat`** in the new version's folder (no admin needed). It finds the folder Windows already allows, shows what's there and asks first. It then moves the old program files into `Backup\<old version>_<date>` in that folder and copies the new ones in. Settings, nodes, history and downloaded Blender versions stay where they are. This also works when the old BlendFarm is 1.x, which has no updater.

#### Render nodes without admin rights ("connect out" mode)

Windows asks for an admin password when a program wants to **receive** connections, but never when it **makes** one. In connect-out mode the render node connects to your main computer instead of waiting for it:

```
Normal:       main computer  ──connects to──▶  render node     (node needs a firewall rule = admin)
Connect out:  render node    ──connects to──▶  main computer   (node needs nothing)
```

1. On the **main computer**, open BlendFarm. The activity log shows this PC's address, for example *"…run "Connect to main PC.bat" and enter 192.168.1.80"*.
2. On the **render node**, unzip BlendFarm Server and double-click **`Connect to main PC.bat`**. Enter that address. The node shows up in the app's node list by itself and connects, with no admin password and no firewall pop-up on the node.
3. The address is saved. Next time, just start `LogicReinc.BlendFarm.Server.exe` (or the .bat again and press Enter).

The node reconnects by itself whenever the main computer or the network comes back. Rendering, syncing and everything else work exactly as with a normal node.

Only the **main computer** has to accept connections (TCP `15001`). If BlendFarm there was ever allowed through the firewall, that already covers it; otherwise run `Allow BlendFarm through Firewall.bat` there once. To switch a node back to normal mode, run it once with `--connect-to off`.

#### Running a render node in the background / at login

- **`Run in background.bat`** starts the server with no window and nothing in the taskbar. Its messages go to `BlendFarmServer.log` in the same folder. Run the file again to stop it.
- **`Start with Windows.bat`** makes the server start in the background every time you log in to Windows (it adds a shortcut to your Startup folder, so no admin is needed). Run it again to turn that off.

Set the node up first (for example with `Connect to main PC.bat`): the background server uses the saved settings. It starts when you **log in**, not before, because starting before login needs admin rights. Only one server runs per folder; `Update BlendFarm Server.bat` stops a background server, updates it and starts it again in the background. On any OS you can also start it with `--background`.

If Windows SmartScreen warns about an unknown app, click **More info → Run anyway**.

### Linux

```bash
unzip BlendFarm-Server-<version>-linux-x64.zip
cd BlendFarm-Server-<version>-linux-x64
chmod +x LogicReinc.BlendFarm.Server
./LogicReinc.BlendFarm.Server
```

Do the same for the desktop app (`LogicReinc.BlendFarm`). Open TCP `15000` in your firewall (for example `sudo ufw allow 15000/tcp`).

If Blender fails to start on a node, it's usually missing system libraries. Installing your distro's `blender` package once pulls them all in.

### macOS

Build from source (see below), then allow TCP `15000` if your firewall asks. The macOS build is less tested than Windows and Linux.

## Your first render

1. Start **BlendFarm Server** on every helper computer.
2. Start **BlendFarm** on your main computer.
3. Click **Select File** and choose a `.blend` file. If you just want to see it work, use the small test scene at [`LogicReinc.BlendFarm.Tests/BlendFarmDemo.blend`](LogicReinc.BlendFarm.Tests/BlendFarmDemo.blend).
4. Choose a Blender version and click **Load Project**. The first time, each node downloads that Blender version, which can take a few minutes.
5. Check the node list. Your render nodes should show up. If one is missing, open the **Add node** tab and enter its address, for example `192.168.1.50:15000`.
6. Click **Connect All**, then **Sync All**, so every node gets the file.
7. Click **Render Now** for a still image, **Render Animation** for a frame range, or **Start Live Render** for a live preview.

### Render strategies (still images)

| Strategy | Best for |
| --- | --- |
| **SplitHorizontal** / **SplitVertical** | Final images. Each node renders whole strips of the frame. Fastest overall. |
| **SplitChunked** | Watching it render. Smaller tiles come back sooner, with a little more overhead. |
| **Chunked** | Very uneven machines. Many small tiles that any free node can take, but the most overhead. |

**Render Animation** always shares whole frames between the nodes.

## AI agents (MCP)

While BlendFarm runs, AI agents on the same computer can use it over the [Model Context Protocol](https://modelcontextprotocol.io): open files, check nodes, queue stills and animations, wait for them and see the rendered image.

- **Agents that start a command** (Claude Desktop, Claude Code, Hermes, ...): `LogicReinc.BlendFarm.exe --mcp`. It starts BlendFarm when the agent first uses it.
- **Agents that connect to a URL**: `http://127.0.0.1:15180/mcp` (only reachable from this computer).

```bash
claude mcp add blendfarm -- "C:\BlendFarm\LogicReinc.BlendFarm.exe" --mcp
```

Agents that also use the [Blender MCP](https://github.com/ahujasid/blender-mcp) can render the scene open in Blender on the farm with `render_blender_scene`.

Setup for each agent, the tool list and security notes: [docs/mcp.md](docs/mcp.md). Turn it off in **Settings → Let AI agents use BlendFarm (MCP)**.

## Rendering from inside Blender

The **BlendFarm add-on for Blender** adds a **BlendFarm** tab to the 3D view's sidebar. **Render on farm** saves a copy of the open scene, unsaved changes included, and queues it with the scene's own settings. The tab also shows the nodes, the queue and the job's progress, and loads the finished image back into Blender. Install `BlendFarm-Blender-Addon-v<version>.zip` from the release in **Preferences → Get Extensions → Install from Disk**. See [docs/blender-addon.md](docs/blender-addon.md).

## Settings

These files sit next to the app:

- `ClientSettings`: desktop app settings. Set `"ShareLocalNode": true` to let other computers use the desktop app's built-in node too. This needs TCP `15000` open on that computer.
- `ServerSettings`: render node settings, such as the port.

| Port | Used for |
| --- | --- |
| TCP `15000` | Desktop app ↔ render nodes |
| UDP `16342` | Finding render nodes on the network |
| TCP `15180` | AI agents (MCP), on 127.0.0.1 only (`AgentApiPort` in `ClientSettings`) |

## Troubleshooting

**A render node doesn't show up.** Check that both computers are on the same network, then add the node by hand with `ip:15000`. Some networks (guest Wi-Fi, VPNs) block automatic discovery.

**A node shows up but won't connect.** TCP `15000` is blocked on that node. Open it in the firewall.

**Textures are missing in the render.** Pack them into the file in Blender with **File → External Data → Pack Resources**, then save and sync again.

**Rendering is slower than on one machine.** Network transfer and Blender start-up cost time. BlendFarm pays off on heavier scenes. For tiny test renders, a single machine is often faster.

**Linux node fails to render.** Install your distro's `blender` package to get the missing libraries, even though BlendFarm uses its own Blender download.

## Build from source

You need the [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0).

```bash
git clone https://github.com/BlueEnd07/BlendFarm.git
cd BlendFarm
dotnet build LogicReinc.BlendFarm.sln
dotnet test LogicReinc.BlendFarm.sln
```

Make release builds (change `-r` to `linux-x64`, `osx-x64` or `osx-arm64` as needed):

```bash
dotnet publish LogicReinc.BlendFarm        -c Release -r win-x64 -p:PublishSingleFile=true --self-contained true
dotnet publish LogicReinc.BlendFarm.Server -c Release -r win-x64 -p:PublishSingleFile=true --self-contained true
```

Or build all the release zips (portable Windows zips and Linux zips) into `Deploy\Release` on Windows:

```powershell
.\build-release.ps1 -Version 2.2.0
```

### Project layout

| Folder | Contents |
| --- | --- |
| `LogicReinc.BlendFarm` | Desktop app (Avalonia) |
| `LogicReinc.BlendFarm.Server` | Render node |
| `LogicReinc.BlendFarm.Client` | Render scheduling and node management used by the app |
| `LogicReinc.BlendFarm.Shared` | Network protocol and shared models |
| `LogicReinc.BlendFarm.Tests` | Tests and the small demo scene |

## Safety

BlendFarm doesn't run Python scripts embedded in `.blend` files. Only open and render files you trust on machines you control.

## License

GPL-3.0. See [LICENSE](LICENSE). BlendFarm began as a fork of the open-source LogicReinc BlendFarm project and has since been extensively rewritten.
