# BlendFarm add-on for Blender: render the open scene on the BlendFarm render nodes.
#
# It talks to the BlendFarm app on this computer over its MCP endpoint (http://127.0.0.1:15180/mcp, the same one AI agents
# use). "Render on farm" saves a copy of the open file (unsaved changes included) and hands it to BlendFarm's
# render_blender_scene tool, which queues it with the scene's own settings. The panel shows the nodes, the queue and the job.
#
# SPDX-License-Identifier: GPL-3.0-or-later

bl_info = {
    "name": "BlendFarm",
    "author": "BlendFarm",
    "version": (1, 0, 0),
    "blender": (3, 6, 0),
    "location": "3D View > Sidebar (N) > BlendFarm, and Render > Render on BlendFarm",
    "description": "Render the open scene on your BlendFarm render nodes",
    "doc_url": "https://github.com/BlueEnd07/BlendFarm/blob/main/docs/blender-addon.md",
    "category": "Render",
}

import json
import os
import subprocess
import sys
import threading
import time
import urllib.error
import urllib.request

import bpy
from bpy.props import BoolProperty, EnumProperty, IntProperty, PointerProperty, StringProperty

ADDON_ID = __package__ or __name__
DEFAULT_PORT = 15180
RESULT_IMAGE_NAME = "BlendFarm Result"
ACTIVE_STATES = ("queued", "rendering")


# --------------------------------------------------------------------------------------------------------------------
# Saving the open scene (keep in sync with SnapshotScript in LogicReinc.BlendFarm/Agent/BlenderLink.cs)
# --------------------------------------------------------------------------------------------------------------------

def _save_copy(path):
    kwargs = dict(filepath=path, copy=True, relative_remap=True)
    try:
        bpy.ops.wm.save_as_mainfile(**kwargs)
    except RuntimeError:
        wm = bpy.context.window_manager
        if not wm.windows or not hasattr(bpy.context, "temp_override"):
            raise
        with bpy.context.temp_override(window=wm.windows[0]):
            bpy.ops.wm.save_as_mainfile(**kwargs)


def default_copy_folder():
    documents = os.path.join(os.path.expanduser("~"), "Documents")
    return os.path.join(documents if os.path.isdir(documents) else os.path.expanduser("~"), "BlendFarm Renders", "From Blender")


def snapshot_scene(folder_override=None):
    """Saves a copy of the open file as <name>_blendfarm.blend (next to the file, so relative texture paths keep working,
    else in Documents/BlendFarm Renders/From Blender) and describes the scene for BlendFarm."""
    scene = bpy.context.scene
    source = bpy.data.filepath
    name = os.path.splitext(os.path.basename(source))[0] if source else "untitled"
    if folder_override:
        folders = [folder_override]
    else:
        folders = ([os.path.dirname(source)] if source else []) + [default_copy_folder()]
    target, errors = None, []
    for folder in folders:
        path = os.path.join(folder, name + "_blendfarm.blend")
        try:
            os.makedirs(folder, exist_ok=True)
            if os.path.exists(path):
                os.remove(path)
            _save_copy(path)
            target = path
            break
        except Exception as error:
            errors.append(folder + ": " + str(error))
    if target is None:
        raise RuntimeError("Could not save a copy of the scene. " + "; ".join(errors))
    render = scene.render
    engine = render.engine
    if engine == "CYCLES":
        samples = scene.cycles.samples
    else:
        samples = getattr(getattr(scene, "eevee", None), "taa_render_samples", None)
    return {
        "blend_file": target,
        "source_file": source or None,
        "unsaved_changes": bool(bpy.data.is_dirty),
        "blender_version": bpy.app.version_string,
        "blender_version_tuple": list(bpy.app.version),
        "scene": scene.name,
        "scenes": [s.name for s in bpy.data.scenes],
        "camera": scene.camera.name if scene.camera else None,
        "cameras": [o.name for o in scene.objects if o.type == "CAMERA"],
        "width": render.resolution_x,
        "height": render.resolution_y,
        "resolution_percent": render.resolution_percentage,
        "frame_start": scene.frame_start,
        "frame_end": scene.frame_end,
        "frame_current": scene.frame_current,
        "frame_step": scene.frame_step,
        "fps": render.fps / (render.fps_base or 1),
        "engine": engine,
        "samples": samples,
    }


# --------------------------------------------------------------------------------------------------------------------
# Talking to BlendFarm (background threads only: never touch bpy here)
# --------------------------------------------------------------------------------------------------------------------

class BlendFarmError(Exception):
    pass


# Localhost must not go through an HTTP proxy from the environment
_opener = urllib.request.build_opener(urllib.request.ProxyHandler({}))


def get_prefs():
    addon = bpy.context.preferences.addons.get(ADDON_ID)
    return addon.preferences if addon else None


def _port():
    prefs = get_prefs()
    return prefs.port if prefs else DEFAULT_PORT


def _base_url(port):
    return "http://127.0.0.1:%d" % port


def health(port, timeout=2.0):
    try:
        with _opener.open(_base_url(port) + "/health", timeout=timeout) as response:
            return json.loads(response.read().decode("utf-8")).get("server") == "blendfarm"
    except Exception:
        return False


def call_tool(port, name, arguments=None, timeout=30.0):
    body = json.dumps({
        "jsonrpc": "2.0", "id": 1, "method": "tools/call",
        "params": {"name": name, "arguments": arguments or {}},
    }).encode("utf-8")
    request = urllib.request.Request(_base_url(port) + "/mcp", data=body, method="POST",
                                     headers={"Content-Type": "application/json", "Accept": "application/json"})
    try:
        with _opener.open(request, timeout=timeout) as response:
            reply = json.loads(response.read().decode("utf-8"))
    except urllib.error.HTTPError as error:
        raise BlendFarmError("BlendFarm answered %d: %s" % (error.code, error.read().decode("utf-8", "replace")[:300]))
    except (urllib.error.URLError, OSError) as error:
        raise BlendFarmError("BlendFarm isn't reachable on port %d (%s). Is it running, with "
                             "\"Let AI agents use BlendFarm (MCP)\" on in its Settings?" % (port, getattr(error, "reason", error)))
    if reply.get("error"):
        raise BlendFarmError(reply["error"].get("message", "BlendFarm refused the request"))
    result = reply.get("result") or {}
    text = "\n".join(part.get("text", "") for part in result.get("content", []) if part.get("type") == "text")
    if result.get("isError"):
        raise BlendFarmError(text or "BlendFarm reported an error")
    try:
        return json.loads(text)
    except ValueError:
        return text


class FarmState:
    """What the panel shows. Written by background threads, read by the UI."""

    def __init__(self):
        self.lock = threading.Lock()
        self.reachable = None        # None = not checked yet
        self.status = None           # get_status
        self.presets = []            # preset names
        self.job = None              # the job this add-on sent last (get_job)
        self.busy = None             # what a running action is doing
        self.message = None          # last result / error, shown in the panel
        self.message_is_error = False
        self.changed = False         # the panel needs a redraw
        self.last_draw = 0.0         # the panel was drawn (poll only while someone looks)
        self.wake = threading.Event()
        self.stop = threading.Event()
        self.result_to_load = None   # image file to load into Blender on the main thread

    def update(self, **values):
        with self.lock:
            for key, value in values.items():
                setattr(self, key, value)
            self.changed = True

    def say(self, message, error=False):
        self.update(message=message, message_is_error=error)


state = FarmState()


def _job_id():
    with state.lock:
        return state.job.get("job_id") if state.job else None


def _refresh(port, with_presets=False):
    if not health(port):
        state.update(reachable=False, status=None)
        return
    try:
        status = call_tool(port, "get_status", timeout=10)
        state.update(reachable=True, status=status if isinstance(status, dict) else None)
        if with_presets or not state.presets:
            presets = call_tool(port, "list_presets", timeout=10)
            if isinstance(presets, dict):
                state.update(presets=[p.get("name") for p in presets.get("presets", []) if p.get("name")])
        job_id = _job_id()
        if job_id:
            job = call_tool(port, "get_job", {"job_id": job_id}, timeout=10)
            if isinstance(job, dict):
                _job_changed(job)
    except BlendFarmError as error:
        state.update(reachable=health(port), status=None)
        state.say(str(error), error=True)


def _job_changed(job):
    with state.lock:
        before = state.job.get("state") if state.job else None
    state.update(job=job)
    now = job.get("state")
    if before in ACTIVE_STATES and now == "completed":
        state.say("Render finished: " + (job.get("output_file") or job.get("output_dir") or ""))
        if _cache["load_result"] and job.get("kind") == "image" and job.get("output_file"):
            state.update(result_to_load=job.get("output_file"))
    elif before in ACTIVE_STATES and now == "failed":
        state.say("Render failed: " + (job.get("error") or "see BlendFarm"), error=True)


def _poll_loop():
    """Refreshes the status while the panel is on screen or a job is running"""
    count = 0
    while not state.stop.is_set():
        with state.lock:
            looking = time.time() - state.last_draw < 10
            active = bool(state.job and state.job.get("state") in ACTIVE_STATES)
            busy = state.busy
        if (looking or active) and not busy:
            try:
                _refresh(_cache["port"], with_presets=count % 15 == 0)
            except Exception as error:  # never let the poller die
                state.say("Status update failed: %s" % error, error=True)
            count += 1
        state.wake.wait(2.0 if active else 4.0)
        state.wake.clear()


# Preferences the background threads need (bpy is only read on the main thread)
_cache = {"port": DEFAULT_PORT, "load_result": True}


def run_in_background(label, work):
    """Runs work() on a thread, with label shown as busy; its return value becomes the message"""
    with state.lock:
        if state.busy:
            return False
        state.busy = label
        state.changed = True

    def runner():
        try:
            message = work()
            if message:
                state.say(message)
        except BlendFarmError as error:
            state.say(str(error), error=True)
        except Exception as error:
            state.say("%s failed: %s" % (label, error), error=True)
        finally:
            state.update(busy=None)
            state.wake.set()

    threading.Thread(target=runner, name="BlendFarm " + label, daemon=True).start()
    return True


# --------------------------------------------------------------------------------------------------------------------
# Main-thread timer: redraws and loading results
# --------------------------------------------------------------------------------------------------------------------

def _main_thread_tick():
    prefs = get_prefs()
    if prefs:
        _cache["port"] = prefs.port
        _cache["load_result"] = prefs.load_result
    with state.lock:
        changed, state.changed = state.changed, False
        to_load, state.result_to_load = state.result_to_load, None
    if to_load:
        _load_image(to_load)
    if changed:
        for window in bpy.context.window_manager.windows:
            for area in window.screen.areas:
                if area.type in ("VIEW_3D", "PROPERTIES", "IMAGE_EDITOR"):
                    area.tag_redraw()
    return 0.5


def _load_image(path):
    if not path or not os.path.isfile(path):
        return None
    image = bpy.data.images.get(RESULT_IMAGE_NAME)
    if image is None:
        image = bpy.data.images.load(path)
        image.name = RESULT_IMAGE_NAME
    else:
        image.filepath = path
        image.reload()
    for window in bpy.context.window_manager.windows:
        for area in window.screen.areas:
            if area.type == "IMAGE_EDITOR":
                area.spaces.active.image = image
                area.tag_redraw()
    return image


# --------------------------------------------------------------------------------------------------------------------
# Settings
# --------------------------------------------------------------------------------------------------------------------

_preset_items = []  # Blender needs the enum items kept alive


def _presets_enum(self, context):
    global _preset_items
    with state.lock:
        names = list(state.presets)
    _preset_items = [("NONE", "From the scene", "Use the scene's own settings")] + [(n, n, "BlendFarm preset " + n) for n in names]
    return _preset_items


class BlendFarmSceneSettings(bpy.types.PropertyGroup):
    kind: EnumProperty(name="Render", items=[
        ("IMAGE", "Still", "Render the current frame"),
        ("ANIMATION", "Animation", "Render the scene's frame range"),
    ], default="IMAGE")
    preset: EnumProperty(name="Preset", description="A BlendFarm render preset; values it doesn't set come from the scene",
                         items=_presets_enum)
    use_samples: BoolProperty(name="Samples", description="Override the scene's samples")
    samples: IntProperty(name="Samples", min=1, default=128)
    use_percent: BoolProperty(name="Resolution %", description="Override the scene's resolution percentage, e.g. 25 for a quick draft")
    resolution_percent: IntProperty(name="Resolution %", min=1, max=1000, default=50, subtype="PERCENTAGE")
    frames: StringProperty(name="Frames", description="Exact frames instead of the scene's range, e.g. 1-50, 75. Empty: the scene's range")
    encode_mp4: BoolProperty(name="Make MP4", description="Encode the frames into an MP4 when the animation is done")
    output_folder: StringProperty(name="Output", subtype="DIR_PATH",
                                  description="Folder for the renders. Empty: Documents/BlendFarm Renders/<file>")


class BlendFarmPreferences(bpy.types.AddonPreferences):
    bl_idname = ADDON_ID

    port: IntProperty(name="BlendFarm port", min=1, max=65535, default=DEFAULT_PORT,
                      description="BlendFarm's MCP port (AgentApiPort in its settings)")
    app_path: StringProperty(name="BlendFarm app", subtype="FILE_PATH",
                             description="LogicReinc.BlendFarm.exe, so the panel can start BlendFarm when it isn't running")
    copy_folder: StringProperty(name="Copies of the scene", subtype="DIR_PATH",
                                description="Where to save the copy that is rendered. Empty: next to the .blend "
                                            "(untitled scenes: Documents/BlendFarm Renders/From Blender)")
    load_result: BoolProperty(name="Load finished stills into Blender", default=True,
                              description="Load a finished still as the 'BlendFarm Result' image and show it in open Image Editors")

    def draw(self, context):
        layout = self.layout
        layout.prop(self, "port")
        layout.prop(self, "app_path")
        layout.prop(self, "copy_folder")
        layout.prop(self, "load_result")
        layout.label(text="BlendFarm must be running with \"Let AI agents use BlendFarm (MCP)\" on (Settings tab).", icon="INFO")


# --------------------------------------------------------------------------------------------------------------------
# Operators
# --------------------------------------------------------------------------------------------------------------------

def _render_arguments(settings, scene_info):
    arguments = {
        "blender_scene": scene_info,
        "kind": "animation" if settings.kind == "ANIMATION" else "image",
    }
    if settings.preset and settings.preset != "NONE":
        arguments["preset"] = settings.preset
    if settings.use_samples:
        arguments["samples"] = settings.samples
    if settings.use_percent:
        arguments["resolution_percent"] = settings.resolution_percent
    output = bpy.path.abspath(settings.output_folder) if settings.output_folder else ""
    if settings.kind == "ANIMATION":
        if settings.frames.strip():
            arguments["frames"] = settings.frames.strip()
        if settings.encode_mp4:
            arguments["encode_mp4"] = True
        if output:
            arguments["output_dir"] = output
    elif output:
        arguments["output_path"] = output
    return arguments


class BLENDFARM_OT_render(bpy.types.Operator):
    bl_idname = "blendfarm.render"
    bl_label = "Render on BlendFarm"
    bl_description = "Save a copy of this scene (unsaved changes included) and render it on the BlendFarm render nodes"

    def execute(self, context):
        if state.busy:
            self.report({"WARNING"}, "BlendFarm is busy: " + state.busy)
            return {"CANCELLED"}
        if context.scene.camera is None:
            self.report({"ERROR"}, "The scene has no active camera")
            return {"CANCELLED"}
        prefs = get_prefs()
        folder = bpy.path.abspath(prefs.copy_folder) if prefs and prefs.copy_folder else None
        try:
            scene_info = snapshot_scene(folder)
        except Exception as error:
            self.report({"ERROR"}, str(error))
            return {"CANCELLED"}
        arguments = _render_arguments(context.scene.blendfarm, scene_info)
        port = _port()

        def work():
            if not health(port):
                raise BlendFarmError("BlendFarm isn't running (or its MCP access is off). Start it, then try again.")
            result = call_tool(port, "render_blender_scene", arguments, timeout=240)
            job = result.get("job") if isinstance(result, dict) else None
            if job:
                state.update(job=job)
            warnings = result.get("warnings") if isinstance(result, dict) else None
            text = "Queued on BlendFarm" + (" (job %s)" % job.get("job_id") if job else "")
            if warnings:
                text += ". " + " ".join(warnings)
            return text

        run_in_background("Sending to BlendFarm", work)
        self.report({"INFO"}, "Saved %s, sending it to BlendFarm" % os.path.basename(scene_info["blend_file"]))
        return {"FINISHED"}


class BLENDFARM_OT_refresh(bpy.types.Operator):
    bl_idname = "blendfarm.refresh"
    bl_label = "Refresh"
    bl_description = "Read BlendFarm's status, nodes and presets again"

    def execute(self, context):
        port = _port()
        run_in_background("Refreshing", lambda: _refresh(port, with_presets=True))
        return {"FINISHED"}


class BLENDFARM_OT_connect_nodes(bpy.types.Operator):
    bl_idname = "blendfarm.connect_nodes"
    bl_label = "Connect nodes"
    bl_description = "Connect the enabled render nodes (the first time this installs Blender on them, which can take minutes)"

    def execute(self, context):
        port = _port()

        def work():
            result = call_tool(port, "connect_nodes", {"timeout_seconds": 120}, timeout=180)
            _refresh(port)
            if isinstance(result, dict) and result.get("finished") is False:
                return "Still connecting in BlendFarm (installing Blender on a node can take a while)"
            return "Nodes connected"

        run_in_background("Connecting nodes", work)
        return {"FINISHED"}


class BLENDFARM_OT_cancel_job(bpy.types.Operator):
    bl_idname = "blendfarm.cancel_job"
    bl_label = "Cancel"
    bl_description = "Cancel this render on BlendFarm"

    def execute(self, context):
        job_id = _job_id()
        if not job_id:
            return {"CANCELLED"}
        port = _port()

        def work():
            call_tool(port, "cancel_job", {"job_id": job_id})
            _refresh(port)
            return "Render cancelled"

        run_in_background("Cancelling", work)
        return {"FINISHED"}


def _job_output(job, folder):
    if not job:
        return None
    if job.get("kind") == "animation" or folder:
        path = job.get("output_dir") or (os.path.dirname(job["output_file"]) if job.get("output_file") else None)
        return path
    return job.get("output_file") or job.get("last_file")


class BLENDFARM_OT_open_output(bpy.types.Operator):
    bl_idname = "blendfarm.open_output"
    bl_label = "Open output"
    bl_description = "Open the rendered image, or the folder with the frames"

    folder: BoolProperty(default=False, options={"SKIP_SAVE"})

    def execute(self, context):
        with state.lock:
            job = dict(state.job) if state.job else None
        path = _job_output(job, self.folder)
        if not path or not os.path.exists(path):
            self.report({"WARNING"}, "Nothing saved yet")
            return {"CANCELLED"}
        bpy.ops.wm.path_open(filepath=path)
        return {"FINISHED"}


class BLENDFARM_OT_load_result(bpy.types.Operator):
    bl_idname = "blendfarm.load_result"
    bl_label = "Load into Blender"
    bl_description = "Load the rendered image as the 'BlendFarm Result' image and show it in open Image Editors"

    def execute(self, context):
        with state.lock:
            job = dict(state.job) if state.job else None
        path = (job or {}).get("output_file") if (job or {}).get("kind") == "image" else (job or {}).get("last_file")
        if not _load_image(path):
            self.report({"WARNING"}, "No rendered image yet")
            return {"CANCELLED"}
        self.report({"INFO"}, "Loaded as '%s'" % RESULT_IMAGE_NAME)
        return {"FINISHED"}


class BLENDFARM_OT_start_app(bpy.types.Operator):
    bl_idname = "blendfarm.start_app"
    bl_label = "Start BlendFarm"
    bl_description = "Start the BlendFarm app (set its location in the add-on preferences)"

    def execute(self, context):
        prefs = get_prefs()
        path = bpy.path.abspath(prefs.app_path) if prefs and prefs.app_path else ""
        if not path or not os.path.isfile(path):
            self.report({"ERROR"}, "Set the BlendFarm app's location in Preferences > Add-ons > BlendFarm")
            return {"CANCELLED"}
        flags = 0
        if sys.platform == "win32":
            flags = subprocess.DETACHED_PROCESS | subprocess.CREATE_NEW_PROCESS_GROUP
        subprocess.Popen([path], cwd=os.path.dirname(path), creationflags=flags, close_fds=True)
        state.say("Starting BlendFarm...")
        state.wake.set()
        return {"FINISHED"}


# --------------------------------------------------------------------------------------------------------------------
# UI
# --------------------------------------------------------------------------------------------------------------------

def _draw_status(layout):
    with state.lock:
        reachable, status, busy = state.reachable, state.status, state.busy
    row = layout.row(align=True)
    if reachable is None:
        row.label(text="Checking BlendFarm...", icon="TIME")
    elif not reachable:
        row.label(text="BlendFarm isn't running", icon="ERROR")
    elif status and status.get("screen") != "main":
        row.label(text="BlendFarm is on its start screen", icon="INFO")
    else:
        nodes = (status or {}).get("nodes") or {}
        usable, total = nodes.get("usable", 0), nodes.get("total", 0)
        row.label(text="%d of %d nodes ready" % (usable, total), icon="CHECKMARK" if usable else "ERROR")
    row.operator(BLENDFARM_OT_refresh.bl_idname, text="", icon="FILE_REFRESH")

    if reachable is False:
        layout.operator(BLENDFARM_OT_start_app.bl_idname, icon="PLAY")
    elif status and status.get("screen") == "main":
        nodes = status.get("nodes") or {}
        if not nodes.get("usable"):
            layout.operator(BLENDFARM_OT_connect_nodes.bl_idname, icon="LINKED")
        farm_version = status.get("blender_version") or ""
        digits = [int(x) for x in farm_version.replace("blender-", "").split(".")[:2] if x.isdigit()]
        newer = len(digits) == 2 and tuple(bpy.app.version[:2]) > tuple(digits)
        layout.label(text="Farm renders with " + (farm_version or "?"), icon="ERROR" if newer else "BLENDER")
        if newer:
            layout.label(text="This Blender (%d.%d) is newer: some features may differ" % bpy.app.version[:2], icon="BLANK1")
        queue = status.get("queue") or {}
        text = "Queue: %s" % (queue.get("status") or "idle")
        if queue.get("queued"):
            text += ", %d waiting" % queue["queued"]
        layout.label(text=text, icon="PAUSE" if queue.get("paused") else "SORTTIME")
    if busy:
        layout.label(text=busy + "...", icon="TIME")


def _draw_job(layout):
    with state.lock:
        job = dict(state.job) if state.job else None
        message, is_error = state.message, state.message_is_error
    if job:
        box = layout.box()
        job_state = job.get("state", "?")
        box.label(text="%s: %s" % (job.get("project") or "Job", job_state),
                  icon={"completed": "CHECKMARK", "failed": "ERROR", "cancelled": "X"}.get(job_state, "RENDER_STILL"))
        progress = float(job.get("progress") or 0)
        detail = "%d%%" % round(progress * 100)
        if job.get("frames_total"):
            detail += "  (%s/%s frames)" % (job.get("frames_done", 0), job["frames_total"])
        if job.get("queue_position"):
            detail = "Waiting, position %s" % job["queue_position"]
        if hasattr(box, "progress") and job_state == "rendering":
            box.progress(factor=progress, type="BAR", text=detail)
        else:
            box.label(text=detail)
        if job.get("error"):
            box.label(text=str(job["error"])[:120], icon="ERROR")
        row = box.row(align=True)
        if job_state in ACTIVE_STATES:
            row.operator(BLENDFARM_OT_cancel_job.bl_idname, icon="CANCEL")
        else:
            row.operator(BLENDFARM_OT_open_output.bl_idname, icon="FILE_IMAGE")
            row.operator(BLENDFARM_OT_open_output.bl_idname, text="", icon="FILE_FOLDER").folder = True
            if job.get("kind") == "image":
                row.operator(BLENDFARM_OT_load_result.bl_idname, text="", icon="IMAGE_DATA")
    if message:
        col = layout.column(align=True)
        # Long messages wrap over a few lines
        words, line, lines = message.split(), "", []
        for word in words:
            if len(line) + len(word) > 42 and line:
                lines.append(line)
                line = ""
            line += (" " if line else "") + word
        if line:
            lines.append(line)
        for i, text in enumerate(lines[:6]):
            col.label(text=text, icon=("ERROR" if is_error else "INFO") if i == 0 else "BLANK1")


class BLENDFARM_PT_panel(bpy.types.Panel):
    bl_label = "BlendFarm"
    bl_idname = "BLENDFARM_PT_panel"
    bl_space_type = "VIEW_3D"
    bl_region_type = "UI"
    bl_category = "BlendFarm"

    def draw(self, context):
        with state.lock:
            state.last_draw = time.time()
            first = state.reachable is None
        if first:
            state.wake.set()
        layout = self.layout
        settings = context.scene.blendfarm

        _draw_status(layout)

        col = layout.column()
        col.row().prop(settings, "kind", expand=True)
        col.prop(settings, "preset")
        row = col.row(align=True)
        row.prop(settings, "use_samples", text="")
        sub = row.row(align=True)
        sub.active = settings.use_samples
        sub.prop(settings, "samples")
        row = col.row(align=True)
        row.prop(settings, "use_percent", text="")
        sub = row.row(align=True)
        sub.active = settings.use_percent
        sub.prop(settings, "resolution_percent")
        if settings.kind == "ANIMATION":
            col.prop(settings, "frames")
            col.prop(settings, "encode_mp4")
        col.prop(settings, "output_folder")

        row = layout.row()
        row.scale_y = 1.5
        row.enabled = not state.busy
        row.operator(BLENDFARM_OT_render.bl_idname, text="Render on farm", icon="RENDER_ANIMATION" if settings.kind == "ANIMATION" else "RENDER_STILL")

        _draw_job(layout)


def _render_menu(self, context):
    self.layout.separator()
    self.layout.operator(BLENDFARM_OT_render.bl_idname, icon="NETWORK_DRIVE")


# --------------------------------------------------------------------------------------------------------------------
# Registration
# --------------------------------------------------------------------------------------------------------------------

classes = (
    BlendFarmSceneSettings,
    BlendFarmPreferences,
    BLENDFARM_OT_render,
    BLENDFARM_OT_refresh,
    BLENDFARM_OT_connect_nodes,
    BLENDFARM_OT_cancel_job,
    BLENDFARM_OT_open_output,
    BLENDFARM_OT_load_result,
    BLENDFARM_OT_start_app,
    BLENDFARM_PT_panel,
)

_poller = [None]


def register():
    for cls in classes:
        bpy.utils.register_class(cls)
    bpy.types.Scene.blendfarm = PointerProperty(type=BlendFarmSceneSettings)
    bpy.types.TOPBAR_MT_render.append(_render_menu)
    state.stop.clear()
    if not bpy.app.background:
        bpy.app.timers.register(_main_thread_tick, first_interval=0.5, persistent=True)
        thread = threading.Thread(target=_poll_loop, name="BlendFarm status", daemon=True)
        thread.start()
        _poller[0] = thread


def unregister():
    state.stop.set()
    state.wake.set()
    if bpy.app.timers.is_registered(_main_thread_tick):
        bpy.app.timers.unregister(_main_thread_tick)
    bpy.types.TOPBAR_MT_render.remove(_render_menu)
    del bpy.types.Scene.blendfarm
    for cls in reversed(classes):
        bpy.utils.unregister_class(cls)
