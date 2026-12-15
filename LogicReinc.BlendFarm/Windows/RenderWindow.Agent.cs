using Avalonia.Threading;
using LogicReinc.BlendFarm.Agent;
using LogicReinc.BlendFarm.Client;
using LogicReinc.BlendFarm.Objects;
using LogicReinc.BlendFarm.Shared.Communication.RenderNode;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

namespace LogicReinc.BlendFarm.Windows
{
    // Operations for AI agents (MCP). They go through the same queue, nodes and logging as the buttons,
    // so whatever an agent does shows up in the window like the user's own work.
    public partial class RenderWindow
    {
        private void InitializeAgentAccess()
        {
            if (Manager == null)
                return; //designer preview
            AgentHost.Main = this;
            Closed += (_, __) =>
            {
                if (ReferenceEquals(AgentHost.Main, this))
                    AgentHost.Main = null;
            };
            if (AgentHost.Server != null)
                AddActivityLog($"AI agents can use BlendFarm over MCP at {AgentHost.Server.Endpoint} (or start this app with --mcp)");
            else if (AgentHost.StartError != null)
                AddActivityLog(AgentHost.StartError, ActivityLogType.Warning);
        }

        /// <summary>"Let AI agents use BlendFarm (MCP)": starts or stops the endpoint right away</summary>
        public bool AgentApiEnabled
        {
            get => BlendFarmSettings.Instance.AgentApiEnabled;
            set
            {
                if (BlendFarmSettings.Instance.AgentApiEnabled == value)
                    return;
                BlendFarmSettings.Instance.AgentApiEnabled = value;
                BlendFarmSettings.Instance.TrySave();
                if (value)
                {
                    AgentHost.Start();
                    if (AgentHost.Server != null)
                        AddActivityLog($"AI agents can use BlendFarm over MCP at {AgentHost.Server.Endpoint}", ActivityLogType.Success);
                    else if (AgentHost.StartError != null)
                        AddActivityLog(AgentHost.StartError, ActivityLogType.Warning);
                }
                else
                {
                    AgentHost.Stop();
                    AddActivityLog("AI agent access (MCP) turned off");
                }
            }
        }

        public string AgentEndpoint => $"http://127.0.0.1:{(BlendFarmSettings.Instance.AgentApiPort > 0 ? BlendFarmSettings.Instance.AgentApiPort : BlendFarmSettings.DefaultAgentApiPort)}/mcp";

        internal static bool SamePath(string a, string b)
        {
            if (string.IsNullOrEmpty(a) || string.IsNullOrEmpty(b))
                return false;
            try
            {
                return string.Equals(Path.GetFullPath(a), Path.GetFullPath(b), StringComparison.OrdinalIgnoreCase);
            }
            catch
            {
                return string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
            }
        }

        internal Task<OpenBlenderProject> AgentFindProject(string blendFile) =>
            Dispatcher.UIThread.InvokeAsync(() => Projects.FirstOrDefault(x => SamePath(x.BlendFile, blendFile)));

        /// <summary>The open project for this file, opening it (as a new tab) if needed</summary>
        internal async Task<(OpenBlenderProject Project, bool Opened)> AgentOpenProject(string blendFile)
        {
            string path = Path.GetFullPath(blendFile);
            if (!File.Exists(path))
                throw new ToolArgumentException($"File not found: {path}");
            return await Dispatcher.UIThread.InvokeAsync(() =>
            {
                OpenBlenderProject existing = Projects.FirstOrDefault(x => SamePath(x.BlendFile, path));
                if (existing != null)
                    return (existing, false);
                OpenBlenderProject project = LoadProject(path);
                AddActivityLog($"Agent opened {project.Name}");
                return (project, true);
            });
        }

        internal List<RenderNode> AgentNodes() => Manager?.Nodes?.ToList() ?? Nodes.ToList();

        /// <summary>Connects (and installs Blender on) the given nodes, or all enabled ones; returns false on timeout</summary>
        internal async Task<bool> AgentConnectNodes(IReadOnlyCollection<string> names, TimeSpan timeout)
        {
            if (Manager == null)
                throw new InvalidOperationException("BlendFarm has no node manager");
            List<RenderNode> nodes = Manager.Nodes.ToList()
                .Where(node => names == null || names.Count == 0 ? node.IsEnabled : names.Any(name => string.Equals(name, node.Name, StringComparison.OrdinalIgnoreCase)))
                .ToList();
            if (names != null)
                foreach (string name in names)
                    if (!nodes.Any(node => string.Equals(name, node.Name, StringComparison.OrdinalIgnoreCase)))
                        throw new ToolArgumentException($"No node named '{name}'. Nodes: {string.Join(", ", Manager.Nodes.Select(x => x.Name))}");

            Task work = Task.WhenAll(nodes.Select(async node =>
            {
                try
                {
                    if (!node.Connected)
                        await node.ConnectAndPrepare(Version.Name);
                    else if (!node.IsPrepared)
                        await node.PrepareVersion(Version.Name);
                }
                catch (Exception ex)
                {
                    node.UpdateException(NodeConnectionPolicy.DescribeFailure(ex, node.Address));
                }
            }));
            Task finished = await Task.WhenAny(work, Task.Delay(timeout));
            return finished == work;
        }

        internal Task AgentSetNodeEnabled(RenderNode node, bool enabled) =>
            Dispatcher.UIThread.InvokeAsync(() =>
            {
                //The node list persists the change (RenderWindow.Nodes), like the "Use for rendering" switch
                node.IsEnabled = enabled;
                AddActivityLog($"Agent {(enabled ? "enabled" : "disabled")} {node.NodeTitle}");
            });

        /// <summary>
        /// Reads scenes, cameras, resolution, frame range and samples from the .blend (on a render node, so the file is
        /// synced first). With apply, the project's settings are updated like "Import settings".
        /// </summary>
        internal async Task<BlenderPeekResponse> AgentInspect(OpenBlenderProject project, bool apply)
        {
            if (Manager == null)
                throw new InvalidOperationException("BlendFarm has no node manager");
            if (!Manager.Nodes.Any(x => x.Connected && x.IsEnabled))
                throw new InvalidOperationException("No render node is connected. Call connect_nodes first (the first connection installs Blender on the node, which can take a few minutes).");

            string session = Manager.GetFileSessionID(project.BlendFile);
            RenderNode node = PeekNode(session);
            if (node == null)
            {
                if (!project.UseNetworkedPath)
                    await Manager.Sync(project.BlendFile, UseSyncCompression);
                else
                    await Manager.Sync(project.BlendFile, project.NetworkPathWindows, project.NetworkPathLinux, project.NetworkPathMacOS);
                node = PeekNode(session);
            }
            if (node == null)
                throw new InvalidOperationException("No connected node has Blender installed and the file synced yet (Blender may still be downloading). Check list_nodes and try again shortly.");

            BlenderPeekResponse peek = await node.Peek(new BlenderPeekRequest() { Version = Manager.Version, SessionID = session });
            if (peek == null || !peek.Success)
                throw new InvalidOperationException("Blender couldn't read the file: " + (peek?.Message ?? "no answer"));

            if (apply)
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    project.RenderWidth = peek.RenderWidth;
                    project.RenderHeight = peek.RenderHeight;
                    project.FrameStart = peek.FrameStart;
                    project.FrameEnd = peek.FrameEnd;
                    project.Samples = peek.Samples;
                    project.TriggerPropertyChange(
                        nameof(project.RenderWidth),
                        nameof(project.RenderHeight),
                        nameof(project.FrameStart),
                        nameof(project.FrameEnd),
                        nameof(project.Samples));
                    LoadMeta(project, peek);
                });
            return peek;
        }

        /// <summary>
        /// Sets the project's settings from a scene Blender described itself (render_blender_scene), like "Import settings"
        /// but without a render node: resolution, scale, frame range, samples, engine, frame rate, scenes and cameras.
        /// </summary>
        internal Task AgentApplyBlenderScene(OpenBlenderProject project, BlenderPeekResponse scene, int? scale, Shared.EngineType? engine, int? fps) =>
            Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (scene.RenderWidth > 0) project.RenderWidth = scene.RenderWidth;
                if (scene.RenderHeight > 0) project.RenderHeight = scene.RenderHeight;
                if (scale > 0) project.RenderScale = scale.Value;
                project.FrameStart = scene.FrameStart;
                project.FrameEnd = scene.FrameEnd;
                if (scene.Samples > 0) project.Samples = scene.Samples;
                //Keep OptiX (Cycles on RTX) when the project already uses it
                if (engine.HasValue && !(engine == Shared.EngineType.Cycles && project.Engine == Shared.EngineType.OptiX))
                    project.Engine = engine.Value;
                if (fps > 0) project.EncodingFPS = fps.Value;
                project.TriggerPropertyChange(
                    nameof(project.RenderWidth),
                    nameof(project.RenderHeight),
                    nameof(project.RenderScale),
                    nameof(project.FrameStart),
                    nameof(project.FrameEnd),
                    nameof(project.Samples),
                    nameof(project.Engine),
                    nameof(project.EncodingFPS));
                LoadMeta(project, scene);
            });

        private RenderNode PeekNode(string session) =>
            Manager.Nodes.ToList().FirstOrDefault(x => x.Connected && x.IsEnabled && x.IsPrepared && x.IsSessionSynced(session));

        /// <summary>The render settings the window would use for this project right now</summary>
        internal Task<RenderManagerSettings> AgentBaseSettings(OpenBlenderProject project) =>
            Dispatcher.UIThread.InvokeAsync(() => GetSettingsFromUI(project));

        internal Task<QueueItem> AgentCreateQueueItem(OpenBlenderProject project, RenderManagerSettings settings, string saveTo, int frames) =>
            Dispatcher.UIThread.InvokeAsync(() => new QueueItem(this, project, settings, saveTo, frames));

        internal Task AgentEnqueue(QueueItem item) =>
            Dispatcher.UIThread.InvokeAsync(() =>
            {
                lock (Queue)
                    Queue.Add(item);
                if (!string.IsNullOrEmpty(item.SaveTo))
                    RememberOutputFolder(item.Project, Directory.Exists(item.SaveTo) ? item.SaveTo : Path.GetDirectoryName(item.SaveTo));
                QueueMutated();
                RefreshQueueTools();
                StartQueueIfAllowed($"Agent: {item.RenderKind.ToLowerInvariant()} render of {item.Name}");
            });

        internal QueueItem AgentFindJob(string id)
        {
            lock (Queue)
                return Queue.FirstOrDefault(x => string.Equals(x.ID, id, StringComparison.OrdinalIgnoreCase));
        }

        internal List<QueueItem> AgentJobs()
        {
            lock (Queue)
                return Queue.ToList();
        }

        internal int AgentQueuePosition(QueueItem item)
        {
            lock (Queue)
            {
                int position = 0;
                foreach (QueueItem candidate in Queue)
                {
                    if (ReferenceEquals(candidate, item))
                        return item.IsQueued ? position + 1 : 0;
                    if (candidate.Active)
                        position++;
                }
            }
            return 0;
        }

        internal (bool Paused, bool Running, DateTimeOffset? ScheduledStart, string Status, string Eta) AgentQueueState() =>
            (_queueRunState.Paused, IsQueueing, _queueRunState.ScheduledStart, QueueStatus, QueueEta);

        internal async Task AgentCancelJob(QueueItem item)
        {
            await item.CancelQueueItem();
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                QueueMutated();
                AddActivityLog($"Agent cancelled {item.Name}", ActivityLogType.Warning);
            });
        }

        internal Task AgentRemoveJob(QueueItem item) =>
            Dispatcher.UIThread.InvokeAsync(() =>
            {
                RemoveQueueItem(item);
                AddActivityLog($"Agent removed {item.Name} from the queue");
            });

        /// <summary>Puts a stopped or failed job back in the queue; returns what was done, or null if it can't be retried</summary>
        internal Task<string> AgentRetryJob(QueueItem item, bool failedFramesOnly) =>
            Dispatcher.UIThread.InvokeAsync(() =>
            {
                string done = null;
                if (item.CanRequeue && item.ResetToQueued())
                    done = "Put back in the queue (an animation continues where it stopped)";
                else if (item.IsFailed && failedFramesOnly && item.HasFailedFrames && item.ResetForRetry(true))
                    done = "Queued again for its failed frames only";
                else if (item.IsFailed && item.ResetForRetry())
                    done = "Queued again";
                if (done == null)
                    return null;
                QueueMutated();
                StartQueueIfAllowed($"Agent: retry of {item.Name}");
                return done;
            });

        internal Task AgentPauseQueue(bool stopCurrent) =>
            Dispatcher.UIThread.InvokeAsync(async () =>
            {
                if (stopCurrent)
                    await PauseQueueNow();
                else
                    PauseQueue();
            });

        internal Task AgentResumeQueue() =>
            Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (_queueRunState.ScheduledStart.HasValue)
                {
                    //Starting now replaces the schedule
                    _queueRunState.CancelSchedule();
                }
                ResumeQueue();
                AddActivityLog("Agent resumed the queue");
            });

        /// <summary>Saves (or replaces) a user preset and refreshes the preset list, keeping the current choice</summary>
        internal Task AgentSavePreset(RenderPreset preset) =>
            Dispatcher.UIThread.InvokeAsync(() =>
            {
                BlendFarmSettings settings = BlendFarmSettings.Instance;
                settings.UserPresets ??= new List<RenderPreset>();
                if (!RenderPreset.Upsert(settings.UserPresets, preset))
                    throw new ToolArgumentException("That preset name can't be used.");
                settings.TrySave();
                if (_presetSelect != null)
                    ReloadPresets((_presetSelect.SelectedItem as RenderPreset)?.Name);
                AddActivityLog($"Agent saved preset \"{preset.Name}\"", ActivityLogType.Success);
            });

        internal Task AgentDeletePreset(string name) =>
            Dispatcher.UIThread.InvokeAsync(() =>
            {
                BlendFarmSettings settings = BlendFarmSettings.Instance;
                if (!RenderPreset.Remove(settings.UserPresets, name))
                    return;
                settings.TrySave();
                if (_presetSelect != null)
                {
                    string selected = (_presetSelect.SelectedItem as RenderPreset)?.Name;
                    ReloadPresets(string.Equals(selected, name, StringComparison.OrdinalIgnoreCase) ? null : selected);
                }
                AddActivityLog($"Agent deleted preset \"{name}\"");
            });

        internal Task<List<RenderActivityLogEntry>> AgentActivityLog() =>
            Dispatcher.UIThread.InvokeAsync(() => ActivityLog.ToList());

        internal Task AgentLog(string message, ActivityLogType type = ActivityLogType.Info) =>
            Dispatcher.UIThread.InvokeAsync(() => AddActivityLog(message, type));
    }
}
