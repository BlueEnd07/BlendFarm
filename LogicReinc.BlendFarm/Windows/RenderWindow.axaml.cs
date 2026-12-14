using Avalonia;
using Avalonia.Controls;
using Avalonia.Data;
using Avalonia.Data.Converters;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using LogicReinc.BlendFarm.Client;
using LogicReinc.BlendFarm.Client.ImageTypes;
using LogicReinc.BlendFarm.Client.Tasks;
using LogicReinc.BlendFarm.Objects;
using LogicReinc.BlendFarm.Server;
using LogicReinc.BlendFarm.Shared;
using LogicReinc.BlendFarm.Shared.Communication.RenderNode;
using SkiaSharp;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Image = Avalonia.Controls.Image;

namespace LogicReinc.BlendFarm.Windows
{
    public partial class RenderWindow : Window
    {
        private static DirectProperty<RenderWindow, bool> IsRenderingProperty =
            AvaloniaProperty.RegisterDirect<RenderWindow, bool>(nameof(IsRendering), (x) => x.IsRendering);
        private static DirectProperty<RenderWindow, bool> IsLiveChangingProperty =
            AvaloniaProperty.RegisterDirect<RenderWindow, bool>(nameof(IsLiveChanging), (x) => x.IsLiveChanging);
        private static DirectProperty<RenderWindow, bool> IsQueueingProperty =
            AvaloniaProperty.RegisterDirect<RenderWindow, bool>(nameof(IsQueueing), (x) => x.IsQueueing);

        private static DirectProperty<RenderWindow, OpenBlenderProject> CurrentProjectProperty =
            AvaloniaProperty.RegisterDirect<RenderWindow, OpenBlenderProject>(nameof(CurrentProject), (x) => x.CurrentProject, (w, v) => w.CurrentProject = v);
        private static DirectProperty<RenderWindow, string> CurrentSessionProperty =
            AvaloniaProperty.RegisterDirect<RenderWindow, string>(nameof(CurrentSessionID), (x) => x.CurrentSessionID, (w, v) => { });

        private static DirectProperty<RenderWindow, int> TabScrollIndexProperty =
            AvaloniaProperty.RegisterDirect<RenderWindow, int>(nameof(TabScrollIndex), (x) => x.TabScrollIndex, (w, v) => w.TabScrollIndex = v);
        private static DirectProperty<RenderWindow, bool> CanTabScrollRightProperty =
            AvaloniaProperty.RegisterDirect<RenderWindow, bool>(nameof(CanTabScrollRight), (x) => x.CanTabScrollRight, (w, v) => { });
        private static DirectProperty<RenderWindow, bool> CanTabScrollLeftProperty =
            AvaloniaProperty.RegisterDirect<RenderWindow, bool>(nameof(CanTabScrollLeft), (x) => x.CanTabScrollLeft, (w, v) => { });
        private static DirectProperty<RenderWindow, string> QueueNameProperty =
            AvaloniaProperty.RegisterDirect<RenderWindow, string>(nameof(QueueName), (x) => x.QueueName, (w, v) => { });
        //public string File { get; set; }
        public BlenderVersion Version { get; set; }
        public RenderWindowOptions Options { get; private set; }

        public ObservableCollection<OpenBlenderProject> Projects { get; set; } = new ObservableCollection<OpenBlenderProject>();

        public ObservableCollection<QueueItem> Queue { get; set; } = new ObservableCollection<QueueItem>();

        public ObservableCollection<RenderActivityLogEntry> ActivityLog { get; set; } = new ObservableCollection<RenderActivityLogEntry>();

        public bool IsClientConnecting { get; set; }
        public string InputClientName { get; set; }
        public string InputClientAddress { get; set; }

        public bool UseAutomaticPerformance { get; set; } = true;
        public bool UseSyncCompression { get; set; } = false;
        public RenderType NewNodeRenderType { get; set; } = RenderType.OPTIX_GPUONLY;

        public OpenBlenderProject CurrentProject { get; set; } = null;

        public string CurrentSessionID => CurrentProject?.SessionID;

        public string OS { get; set; }
        public bool IsWindows => OS == SystemInfo.OS_WINDOWS64;
        public bool IsLinux => OS == SystemInfo.OS_LINUX64;
        public bool IsMacOS => OS == SystemInfo.OS_MACOS || OS == SystemInfo.OS_MACOSARM64;


        //State
        public bool IsLiveChanging { get; set; } = false;

        public bool IsQueueing { get; set; } = false;

        private int _queueCount = 0;
        public string QueueName => $"Queue ({_queueCount})";
        private bool HasActiveQueueItems()
        {
            lock (Queue)
                return Queue.Any(x => x.Active);
        }

        private void RefreshQueueName()
        {
            int queueCount;
            lock (Queue)
                queueCount = Queue.Count(x => x.Active);

            if (queueCount != _queueCount)
            {
                _queueCount = queueCount;
                Dispatcher.UIThread.InvokeAsync(() => RaisePropertyChanged(QueueNameProperty, null, QueueName));
            }
        }

        public ObservableCollection<RenderNode> Nodes { get; private set; } = new ObservableCollection<RenderNode>();
        public BlendFarmManager Manager { get; set; } = null;

        /// <summary>
        /// True from the moment a render, animation, benchmark or queue item claims the nodes (before the
        /// pre-render sync) until it has fully unwound. Guards against a second render on the same nodes.
        /// </summary>
        public bool IsRendering => Volatile.Read(ref _renderBusy) != 0;
        private int _renderBusy = 0;
        //Project that owns the active render (may differ from the visible tab)
        private OpenBlenderProject _renderingProject = null;
        //Set by CancelRender, so a render that is still syncing doesn't start afterwards
        private volatile bool _renderCancelRequested = false;

        //Live render: a file change during a render queues a re-render instead of being dropped
        private readonly object _liveRenderLock = new object();
        private bool _liveRenderLoopRunning = false;
        private bool _liveRenderRequested = false;
        private volatile bool _liveRenderActive = false;

        private readonly object _queueLoopLock = new object();
        private Task _queueTask = null;
        private CancellationTokenSource _queueCts = null;

        private long _renderStartedTicks;
        /// <summary>How long the current manual render has been running (zero when idle).</summary>
        private TimeSpan RenderElapsed => IsRendering ? Stopwatch.GetElapsedTime(Interlocked.Read(ref _renderStartedTicks)) : TimeSpan.Zero;

        private bool TryBeginRender(OpenBlenderProject project)
        {
            if (Interlocked.CompareExchange(ref _renderBusy, 1, 0) != 0)
                return false;
            Interlocked.Exchange(ref _renderStartedTicks, Stopwatch.GetTimestamp());
            _renderingProject = project;
            _renderCancelRequested = false;
            RaiseIsRenderingChanged();
            //The previous render's "complete" toast is about something else now
            Dispatcher.UIThread.Post(HideToast);
            return true;
        }
        private void EndRender()
        {
            _renderingProject = null;
            Interlocked.Exchange(ref _renderBusy, 0);
            RaiseIsRenderingChanged();
            Dispatcher.UIThread.Post(RefreshProgressUi);
        }
        private void RaiseIsRenderingChanged()
        {
            Dispatcher.UIThread.Post(() =>
            {
                bool value = IsRendering;
                RaisePropertyChanged(IsRenderingProperty, !value, value);
                UpdatePresentationState();
            });
        }

        //Clears the project's task only if it is still the given task (a newer render may own it by now)
        private static async Task ClearProjectTask(OpenBlenderProject project, RenderTask task)
        {
            if (project == null || task == null)
                return;
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (project.CurrentTask == task)
                    project.SetRenderTask(null);
            });
        }

        //Options
        protected string[] DenoiserOptions { get; } = new string[] { "Inherit", "None", "NLM", "OPTIX", "OPENIMAGEDENOISE" };
        protected EngineType[] EngineOptions { get; } = (EngineType[])Enum.GetValues(typeof(EngineType));
        public RenderType[] RenderTypes { get; } = (RenderType[])Enum.GetValues(typeof(RenderType));

        protected string[] ImageFormats { get; } = Client.ImageTypes.ImageFormats.Formats;

        //Dialogs
        private string _lastAnimationDirectory = null;

        //UI
        public int TabScrollIndex { get; set; }
        public bool CanTabScrollRight => TabScrollIndex < Projects.Count - 1;
        public bool CanTabScrollLeft => TabScrollIndex > 0;


        //Views
        private Controls.RenderPreview _image = null;
        private ProgressBar _imageProgress = null;
        private TextBlock _lastRenderTime = null;
        private TextBlock _estimatedRenderTime = null;
        private Border _animationProgressPanel = null;
        private TextBlock _animationFramesRendered = null;
        private TextBlock _animationCurrentFrame = null;
        private TextBlock _animationEstimatedRemaining = null;
        private TextBlock _animationTimeline = null;
        private ProgressBar _animationTimelineProgress = null;
        private TextBlock _statsTotalSaved = null;
        private TextBlock _statsFramesToday = null;
        private TextBlock _statsFastestNode = null;
        private TextBlock _statsAverageFrame = null;
        private TextBlock _renderProgressSummary = null;
        private ListBox _activityLogList = null;
        private Border _toastOverlay = null;
        private TextBlock _toastTitle = null;
        private TextBlock _toastBody = null;
        private TextBlock _toastIcon = null;
        private Button _toastOpenFolder = null;
        private string _toastFolder = null;
        private DispatcherTimer _toastTimer = null;
        private ComboBox _selectStrategy = null;
        private ComboBox _selectOrder = null;
        private ComboBox _selectOutputType = null;
        private TextBox _inputAnimationFileFormat = null;
        private TextBox _inputOutputTemplate = null;
        private TextBlock _outputNamePreview = null;
        private ComboBox _sceneComboBox = null;
        private ComboBox _cameraComboBox = null;
        private bool _updatingSceneCameraControls = false;
        private RenderNode _draggedInspectorNode = null;
        private Point _dragStartPoint;
        private bool _isDraggingNode = false;
        private bool _loadingMeta = false;
        private readonly HashSet<RenderNode> _activityTrackedNodes = new HashSet<RenderNode>();
        private readonly HashSet<string> _loggedDiscoveryNodes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private Action<string, string, int> _discoveredServerHandler = null;

        private DateTime _statsDate = DateTime.Today;
        private int _framesRenderedToday = 0;
        private TimeSpan _totalRenderTimeSaved = TimeSpan.Zero;
        private TimeSpan _totalFrameRenderTime = TimeSpan.Zero;
        private int _timedFrameCount = 0;


        //Debug data
        private ObservableCollection<RenderNode> _testNodes = new ObservableCollection<RenderNode>(new List<RenderNode>()
        {
            new RenderNode()
            {
                Name = "Local",
                Address = "Localhost"
            },
            new RenderNode()
            {
                Name = "WhateverPC",
                Address = "192.168.1.212"
            }
        });



        public RenderWindow()
        {
            Projects = new ObservableCollection<OpenBlenderProject>()
            {
                new OpenBlenderProject("C://some/blend/dir/Example Project.blend"){
                    UseNetworkedPath = true
                    },
                new OpenBlenderProject("C://some/blend/dir/Some other project.blend"),
                new OpenBlenderProject("C://some/blend/dir/asdf1234.blend"),
                new OpenBlenderProject("C://some/blend/dir/testing.blend"),
            };
            Queue = new ObservableCollection<QueueItem>()
            {
                new QueueItem(this, new OpenBlenderProject("C://whatever/testproject.blend"), new RenderManagerSettings()
                {

                }){
                        Task = new ChunkedTask(null, null, null, 0)
                        {
                            Progress = 0.43
                        }
                },
                new QueueItem(this, new OpenBlenderProject("C://whatever/asdfdsag.blend"), new RenderManagerSettings()
                {

                })
            };
            //File = "path/to/some/blendfile.blend";
            CurrentProject = LoadProject("path/to/some/blendfile.blend");
            Version = new Shared.BlenderVersion()
            {
                Name = "blender-2.9.2"
            };
            Init();
        }
        public RenderWindow(BlendFarmManager manager, BlenderVersion version, string blenderFile, string sessionID = null, RenderWindowOptions options = null)
        {
            options = options ?? new RenderWindowOptions();
            Manager = manager;
            //File = blenderFile;
            CurrentProject = LoadProject(blenderFile);
            Version = version;
            Options = options;

            using (Stream icoStream = Program.GetIconStream())
            {
                this.Icon = new WindowIcon(icoStream);
            }

            Init();
        }
        private bool _cardsAutoCollapsed;
        private void Init()
        {
            OS = SystemInfo.GetOSName();
            Console.WriteLine("OS: " + OS);
            if(Manager?.Nodes != null)
            {
                //With three or more nodes the cards start collapsed so several fit on screen
                bool collapseCards = Manager.Nodes.Count >= 3;
                _cardsAutoCollapsed = collapseCards;
                foreach(RenderNode node in Manager.Nodes.ToList())
                {
                    if (collapseCards) node.IsInspectorExpanded = false;
                    Nodes.Add(node);
                    AttachNodeActivity(node);
                }
                Manager.OnNodeAdded += (manager, node) => Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (Nodes.Count >= 2) node.IsInspectorExpanded = false;
                    //The third node arriving collapses the cards that are already there too (once: a card the user
                    //expands afterwards stays expanded)
                    if (!_cardsAutoCollapsed && Nodes.Count + 1 >= 3)
                    {
                        _cardsAutoCollapsed = true;
                        foreach (RenderNode existing in Nodes) existing.IsInspectorExpanded = false;
                    }
                    Nodes.Add(node);
                    AttachNodeActivity(node);
                    AddActivityLog($"{node.NodeTitle} added");
                    UpdateRenderStats();
                });
                Manager.OnNodeRemoved += (manager, node) => Dispatcher.UIThread.InvokeAsync(() =>
                {
                    DetachNodeActivity(node);
                    AddActivityLog($"{node.NodeTitle} removed", ActivityLogType.Warning);
                    Nodes.Remove(node);
                    UpdateRenderStats();
                });
            }
            else 
            {
                Nodes =  _testNodes;
                foreach (RenderNode node in Nodes)
                    AttachNodeActivity(node);
            }
            DataContext = this;

            this.Closed += (a, b) =>
            {
                lock (_queueLoopLock)
                    _queueCts?.Cancel();
                //Persist a webhook URL that was typed but never lost focus
                BlendFarmSettings.Instance.TrySave();
                if (_discoveredServerHandler != null)
                    LocalServer.OnDiscoveredServer -= _discoveredServerHandler;
                LocalServer.Stop();
                Manager?.StopFileWatch();
                Manager?.Cleanup();
            };
            Manager?.StartFileWatch();

            this.InitializeComponent();
            InitializeWindowLayout();
            InitializePreviewFeatures();
            InitializeUserInputExtras();
            StartDiscoveryTracking();
            InitializeIncomingNodes();
            _nodeSetupTask = StartAutomaticNodeSetup();
            InitializeAgentAccess();
        }

        private void StartDiscoveryTracking()
        {
            if (Manager == null || _discoveredServerHandler != null)
                return;

            _discoveredServerHandler = (name, address, port) =>
            {
                try
                {
                    RenderNode node = Manager.TryAddDiscoveryNode(name, address, port);
                    Dispatcher.UIThread.InvokeAsync(() =>
                    {
                        string discoveryKey = GetDiscoveryLogKey(node.Address);
                        if (_loggedDiscoveryNodes.Add(discoveryKey))
                            AddActivityLog($"Discovered {node.NodeTitle} at {node.Address}", ActivityLogType.Success);
                    });
                }
                catch (Exception ex)
                {
                    Dispatcher.UIThread.InvokeAsync(() => AddActivityLog($"Discovery failed for {name} at {address}:{port}: {ex.Message}", ActivityLogType.Error));
                }
            };

            LocalServer.OnDiscoveredServer += _discoveredServerHandler;
        }

        private static string GetDiscoveryLogKey(string address)
        {
            if (string.IsNullOrWhiteSpace(address))
                return "";

            address = address.Trim().ToLowerInvariant();
            if (address.StartsWith("127.0.0.1:", StringComparison.OrdinalIgnoreCase))
                return "localhost:" + address.Substring("127.0.0.1:".Length);
            if (address.StartsWith("::1:", StringComparison.OrdinalIgnoreCase))
                return "localhost:" + address.Substring("::1:".Length);
            return address;
        }

        private void InitializeComponent()
        {
            AvaloniaXamlLoader.Load(this);

            MinHeight = 600;
            MinWidth = 500;
            Width = 1400;
            Height = 975;

            System.Version version = Assembly.GetExecutingAssembly().GetName().Version;
            this.Title = $"BlendFarm by LogicReinc [{version.Major}.{version.Minor}.{version.Build}]";

            _image = this.Find<Controls.RenderPreview>("render");
            _imageProgress = this.Find<ProgressBar>("renderProgress");
            _lastRenderTime = this.Find<TextBlock>("lastRenderTime");
            _estimatedRenderTime = this.Find<TextBlock>("estimatedRenderTime");
            _animationProgressPanel = this.Find<Border>("animationProgressPanel");
            _animationFramesRendered = this.Find<TextBlock>("animationFramesRendered");
            _animationCurrentFrame = this.Find<TextBlock>("animationCurrentFrame");
            _animationEstimatedRemaining = this.Find<TextBlock>("animationEstimatedRemaining");
            _animationTimeline = this.Find<TextBlock>("animationTimeline");
            _animationTimelineProgress = this.Find<ProgressBar>("animationTimelineProgress");
            _statsTotalSaved = this.Find<TextBlock>("statsTotalSaved");
            _statsFramesToday = this.Find<TextBlock>("statsFramesToday");
            _statsFastestNode = this.Find<TextBlock>("statsFastestNode");
            _statsAverageFrame = this.Find<TextBlock>("statsAverageFrame");
            _renderProgressSummary = this.Find<TextBlock>("renderProgressSummary");
            _activityLogList = this.Find<ListBox>("activityLogList");
            _toastOverlay = this.Find<Border>("toastOverlay");
            _toastTitle = this.Find<TextBlock>("toastTitle");
            _toastBody = this.Find<TextBlock>("toastBody");
            _toastIcon = this.Find<TextBlock>("toastIcon");
            _toastOpenFolder = this.Find<Button>("toastOpenFolder");
            if (_toastOpenFolder != null)
                _toastOpenFolder.Click += (s, e) =>
                {
                    if (!string.IsNullOrEmpty(_toastFolder) && Directory.Exists(_toastFolder))
                    {
                        try { OpenUrl(_toastFolder); }
                        catch (Exception ex) { AddActivityLog($"Could not open folder: {ex.Message}", ActivityLogType.Error); }
                    }
                };
            _selectStrategy = this.Find<ComboBox>("selectStrategy");
            _selectOrder = this.Find<ComboBox>("selectOrder");
            _selectOutputType = this.Find<ComboBox>("selectOutputType");
            _inputAnimationFileFormat = this.Find<TextBox>("inputAnimationFileFormat");
            _inputOutputTemplate = this.Find<TextBox>("inputOutputTemplate");
            _outputNamePreview = this.Find<TextBlock>("outputNamePreview");
            //Live preview of the produced file names while typing
            _inputAnimationFileFormat?.GetObservable(TextBox.TextProperty).Subscribe(_ => UpdateOutputNamePreview());
            _inputOutputTemplate?.GetObservable(TextBox.TextProperty).Subscribe(_ => UpdateOutputNamePreview());
            _sceneComboBox = this.Find<ComboBox>("sceneComboBox");
            _cameraComboBox = this.Find<ComboBox>("cameraComboBox");
            UpdateRenderStats();

            _selectStrategy.Items = Enum.GetValues(typeof(RenderStrategy));
            _selectStrategy.SelectedIndex = 0;
            _selectOrder.Items = Enum.GetValues(typeof(TaskOrder));
            _selectOrder.SelectedIndex = 0;

            _image.KeyDown += async (a, b) =>
            {
                if (b.Key == Avalonia.Input.Key.Delete && CurrentProject != null)
                {
                    CurrentProject.LastImage = null;
                    RefreshCurrentProject();
                    _lastRenderTime.Text = "";
                    if (_estimatedRenderTime != null)
                        _estimatedRenderTime.Text = "";
                }
            };

            _selectOutputType.SelectionChanged += (s, e) =>
            {
                if (CurrentProject == null) return;
                string selected = _selectOutputType.SelectedItem?.ToString();
                string fileExtension = Client.ImageTypes.ImageFormats.GetExtension(selected);
                if(fileExtension != null)
                {
                    if(CurrentProject.AnimationFileFormat != null && 
                        Client.ImageTypes.ImageFormats.Extensions.Any(ext=>CurrentProject.AnimationFileFormat.ToLower().EndsWith("." + ext.ToLower())))
                    {
                        CurrentProject.AnimationFileFormat = CurrentProject.AnimationFileFormat.Substring(0,
                            CurrentProject.AnimationFileFormat.LastIndexOf(".")) + "." + fileExtension;
                        CurrentProject.TriggerPropertyChange(nameof(CurrentProject.AnimationFileFormat));
                    }
                }
            };

            _sceneComboBox.SelectionChanged += (s, e) =>
            {
                if (CurrentProject == null || _updatingSceneCameraControls)
                    return;

                string scene = _sceneComboBox.SelectedItem?.ToString();
                if (scene != null)
                    SetCurrentProjectScene(scene);
            };

            _cameraComboBox.SelectionChanged += (s, e) =>
            {
                if (CurrentProject == null || _updatingSceneCameraControls)
                    return;

                string camera = _cameraComboBox.SelectedItem?.ToString();
                if (camera != null)
                    SetCurrentProjectCamera(camera);
            };

            AddHandler(DragDrop.DragOverEvent, NodeInspectorDragOver);
            AddHandler(DragDrop.DropEvent, NodeInspectorDrop);

            AddActivityLog("Ready");
            UpdateCenterRenderProgress(0);
        }

        private void NodeInspectorPointerPressed(object sender, PointerPressedEventArgs e)
        {
            if (sender is Control control && control.DataContext is RenderNode node)
            {
                _draggedInspectorNode = node;
                _dragStartPoint = e.GetPosition(this);
                _isDraggingNode = false;
            }
        }

        private async void NodeInspectorPointerMoved(object sender, PointerEventArgs e)
        {
            if (_draggedInspectorNode == null || _isDraggingNode)
                return;

            PointerPoint point = e.GetCurrentPoint(this);
            if (!point.Properties.IsLeftButtonPressed)
                return;

            Point current = e.GetPosition(this);
            if (Math.Abs(current.X - _dragStartPoint.X) < 8 && Math.Abs(current.Y - _dragStartPoint.Y) < 8)
                return;

            _isDraggingNode = true;
            _draggedInspectorNode.IsBeingDragged = true;

            try
            {
                DataObject data = new DataObject();
                data.Set(DataFormats.Text, _draggedInspectorNode.Name);
                await DragDrop.DoDragDrop(e, data, DragDropEffects.Move);
            }
            finally
            {
                _draggedInspectorNode.IsBeingDragged = false;
                _draggedInspectorNode = null;
                _isDraggingNode = false;
            }
        }

        private void NodeInspectorDragOver(object sender, DragEventArgs e)
        {
            if (e.Data.Contains(DataFormats.Text) && GetNodeFromEventSource(e.Source) != null)
            {
                e.DragEffects = DragDropEffects.Move;
                e.Handled = true;
            }
        }

        private void NodeInspectorDrop(object sender, DragEventArgs e)
        {
            string sourceNodeName = e.Data.GetText();
            if (string.IsNullOrWhiteSpace(sourceNodeName))
                return;

            RenderNode sourceNode = Nodes.FirstOrDefault(x => x.Name == sourceNodeName);
            RenderNode targetNode = GetNodeFromEventSource(e.Source);
            if (targetNode != null)
            {
                MoveNodeInInspector(sourceNode, targetNode);
                e.Handled = true;
            }
        }

        private RenderNode GetNodeFromEventSource(object source)
        {
            if (source is Control control)
            {
                if (control.DataContext is RenderNode directNode)
                    return directNode;

                foreach (StyledElement ancestor in control.GetVisualAncestors().OfType<StyledElement>())
                {
                    if (ancestor.DataContext is RenderNode node)
                        return node;
                }
            }

            return null;
        }

        private void MoveNodeInInspector(RenderNode sourceNode, RenderNode targetNode)
        {
            if (sourceNode == null || targetNode == null || sourceNode == targetNode)
                return;

            int oldIndex = Nodes.IndexOf(sourceNode);
            int newIndex = Nodes.IndexOf(targetNode);
            if (oldIndex < 0 || newIndex < 0 || oldIndex == newIndex)
                return;

            Nodes.Move(oldIndex, newIndex);

            if (Manager?.Nodes != null)
            {
                Manager.Nodes.Remove(sourceNode);
                int managerIndex = Manager.Nodes.IndexOf(targetNode);
                if (managerIndex < 0 || managerIndex > Manager.Nodes.Count)
                    Manager.Nodes.Add(sourceNode);
                else
                    Manager.Nodes.Insert(managerIndex, sourceNode);
            }
        }


        public async Task OpenProjectDialog()
        {
            OpenFileDialog dialog = new OpenFileDialog()
            {
                Title = "Select a Blendfile",
                Filters = new List<FileDialogFilter>()
                {
                    new FileDialogFilter()
                    {
                        Name = "Blender File (.blend)",
                        Extensions = new List<string>()
                        {
                            "blend"
                        }
                    }
                }
            };

            string[] paths = await dialog.ShowAsync(this);
            paths = paths?.Select(x => Statics.SanitizePath(x)).ToArray();

            if (paths != null)
                foreach (string path in paths)
                {
                    if (!File.Exists(path))
                        await MessageWindow.Show(this, "Invalid Path", $"Path {path} does not exist, and is ignored.");
                    else
                        LoadProject(path);
                }
        }

        public OpenBlenderProject LoadProject(string blendFile)
        {
            string sessionID = Manager?.GetFileSessionID(blendFile) ?? Guid.NewGuid().ToString();
            OpenBlenderProject proj = new OpenBlenderProject(blendFile, sessionID);

            var projSettings = BlendFarmSettings.Instance.GetProjectSettings(blendFile);
            if(projSettings != null)
                proj.ApplyProjectSettings(projSettings);

            proj.OnBitmapChanged += async (proj, bitmap) =>
            {

                //Read the latest image when the job runs: an older one may already be queued for disposal
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (proj == CurrentProject)
                    {
                        if (_image != null) _image.Source = proj.LastImage;
                        UpdatePresentationState();
                    }
                });
            };
            proj.OnNetworkedChanged += async (proj, networked) =>
            {
                if (Manager != null) Manager.IsNetworked = networked;
                foreach (var node in Nodes.Where(x => x.Connected))
                    node.UpdateSyncedStatus(proj.SessionID, false);
            };
            Projects.Add(proj);

            SwitchProject(proj);

            return proj;   
        }

        public async Task SwitchProject(OpenBlenderProject proj)
        {
            OpenBlenderProject oldProj = CurrentProject;
            CurrentProject = proj;
            Manager?.SetSelectedSessionID(proj?.SessionID);
            TabScrollIndex = Projects.IndexOf(proj);
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                RaisePropertyChanged(CurrentProjectProperty, oldProj, proj);
                RaisePropertyChanged(CurrentSessionProperty, null, CurrentSessionID);
                RaisePropertyChanged(TabScrollIndexProperty, -1, TabScrollIndex);
                RaisePropertyChanged(CanTabScrollLeftProperty, !CanTabScrollLeft, CanTabScrollLeft);
                RaisePropertyChanged(CanTabScrollRightProperty, !CanTabScrollRight, CanTabScrollRight);

                if (_image != null) _image.Source = proj?.LastImage;
                RefreshSceneCameraControls();
                UpdateOutputNamePreview();
                UpdatePresentationState();
            });
        }

        public async void ConnectAll()
        {
            try
            {
                await ConnectAndPrepareNodes();
            }
            catch { }
        }

        private async Task StartAutomaticNodeSetup()
        {
            await Dispatcher.UIThread.InvokeAsync(() => { });

            if (Manager?.Nodes == null || !Manager.Nodes.Any())
                return;

            try
            {
                //"Connect Local" unchecked: leave the local node alone on startup (it can still be connected manually)
                bool connectLocal = Options?.ConnectLocal ?? true;
                await ConnectAndPrepareNodes(connectLocal);

                if (!Manager.Nodes.Any(x => x.Connected))
                    return;

                await SyncAll();

                if (CurrentProject != null && (Options?.ImportSettings ?? true) && Manager.Nodes.Any(x => x.Connected && x.IsSessionSynced(CurrentProject.SessionID)))
                    await ImportSettings();
            }
            catch (Exception ex)
            {
                await Dispatcher.UIThread.InvokeAsync(() => AddActivityLog($"Automatic node setup failed: {ex.Message}", ActivityLogType.Error));
            }
        }

        private async Task ConnectAndPrepareNodes(bool includeLocal = true)
        {
            if (Manager?.Nodes == null)
                return;

            await Task.WhenAll(Manager.Nodes.ToList()
                .Where(node => includeLocal || !string.Equals(node.Name, BlendFarmManager.LocalNodeName, StringComparison.OrdinalIgnoreCase))
                .Select(async node =>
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
        }
        public async Task SyncAll()
        {
            if (CurrentProject == null || Manager == null) return;
            if (!CurrentProject.UseNetworkedPath)
                await Manager?.Sync(CurrentProject.BlendFile, UseSyncCompression);
            else
                await Manager?.Sync(CurrentProject.BlendFile, CurrentProject.NetworkPathWindows, CurrentProject.NetworkPathLinux, CurrentProject.NetworkPathMacOS);
        }

        public async void AddNewNode()
        {
            if (!string.IsNullOrEmpty(InputClientAddress) && !string.IsNullOrEmpty(InputClientName))
            {
                if (BlendFarmSettings.Instance.PastClients.Any(x => x.Key == InputClientName || x.Value.Address == InputClientAddress))
                {
                    MessageWindow.Show(this, "Node already exists", "Node already exists, use a different name and address");
                    return;
                }
                if(!Regex.IsMatch(InputClientAddress, "^([a-zA-Z0-9\\.]*?):[0-9][0-9]?[0-9]?[0-9]?[0-9]?$"))
                {
                    MessageWindow.Show(this, "Invalid Address", "The address provided seems to be invalid, expected format is {hostname}:{port} or {ip}{port}, eg. 192.168.1.123:15000");
                    return;
                }

                //A discovered (unsaved) node isn't in PastClients but would make AddNode throw
                if (Manager.GetNodeByName(InputClientName) != null)
                {
                    MessageWindow.Show(this, "Node already exists", $"A node named \"{InputClientName}\" already exists, use a different name");
                    return;
                }

                RenderNode node;
                try
                {
                    node = Manager.AddNode(InputClientName, InputClientAddress, NewNodeRenderType);
                }
                catch (Exception ex)
                {
                    MessageWindow.Show(this, "Failed to add node", ex.Message);
                    return;
                }

                BlendFarmSettings.Instance.PastClients.Add(InputClientName, new BlendFarmSettings.HistoryClient()
                {
                    Address = InputClientAddress,
                    Name = InputClientName,
                    RenderType = NewNodeRenderType
                });
                BlendFarmSettings.Instance.TrySave();

                try
                {
                    await node.ConnectAndPrepare(Version.Name);
                    if (node.Connected)
                    {
                        await SyncAll();
                        if (CurrentProject != null && node.IsSessionSynced(CurrentProject.SessionID))
                            await ImportSettings();
                    }
                }
                catch (Exception ex)
                {
                    node.UpdateException(NodeConnectionPolicy.DescribeFailure(ex, node.Address));
                }
            }
            else
                MessageWindow.Show(this, "No name or address", "A node requires both a name and an address");
        }

        public void DeleteNode(RenderNode node)
        {
            Manager.RemoveNode(node.Name);

            var nodeEntry = BlendFarmSettings.Instance.PastClients.FirstOrDefault(x => x.Key == node.Name).Key;
            bool wasDisabled = BlendFarmSettings.Instance.DisabledNodes?.Remove(node.Name) == true;
            if (nodeEntry != null)
                BlendFarmSettings.Instance.PastClients.Remove(nodeEntry);
            if (nodeEntry != null || wasDisabled)
                BlendFarmSettings.Instance.Save();
        }

        public void TerminalNode(RenderNode node)
        {
            DeviceLogWindow.Show(this, node);
        }

        public void ClearActivityLog()
        {
            ActivityLog.Clear();
            AddActivityLog("Log cleared");
        }

        private void AttachNodeActivity(RenderNode node)
        {
            if (node == null || _activityTrackedNodes.Contains(node))
                return;

            _activityTrackedNodes.Add(node);
            node.OnConnected += HandleNodeConnected;
            node.OnDisconnected += HandleNodeDisconnected;
            node.OnActivityChanged += HandleNodeActivityChanged;
            node.OnLog += HandleNodeLog;
            AttachNodeManagement(node);
        }

        private void DetachNodeActivity(RenderNode node)
        {
            if (node == null || !_activityTrackedNodes.Remove(node))
                return;

            node.OnConnected -= HandleNodeConnected;
            node.OnDisconnected -= HandleNodeDisconnected;
            node.OnActivityChanged -= HandleNodeActivityChanged;
            node.OnLog -= HandleNodeLog;
            DetachNodeManagement(node);
        }

        private void HandleNodeConnected(RenderNode node)
        {
            Dispatcher.UIThread.InvokeAsync(() =>
            {
                AddActivityLog($"{node.NodeTitle} connected", ActivityLogType.Success);
                UpdateCenterRenderProgress(CurrentProject?.CurrentTask?.Progress ?? 0);
            });
        }

        private void HandleNodeDisconnected(RenderNode node)
        {
            Dispatcher.UIThread.InvokeAsync(() =>
            {
                AddActivityLog($"{node.NodeTitle} disconnected", ActivityLogType.Warning);
                UpdateCenterRenderProgress(CurrentProject?.CurrentTask?.Progress ?? 0);
            });
        }

        private void HandleNodeActivityChanged(RenderNode node, string activity)
        {
            if (string.IsNullOrWhiteSpace(activity))
                return;

            Dispatcher.UIThread.InvokeAsync(() =>
            {
                AddActivityLog($"{node.NodeTitle}: {activity}");
                UpdateCenterRenderProgress(CurrentProject?.CurrentTask?.Progress ?? 0);
            });
        }

        private void HandleNodeLog(RenderNode node, string log)
        {
            if (string.IsNullOrWhiteSpace(log))
                return;

            string message = log.Trim();
            if (message.Length > 180)
                message = message.Substring(0, 177) + "...";

            Dispatcher.UIThread.InvokeAsync(() => AddActivityLog($"{node.NodeTitle}: {message}"));
        }

        internal void AddActivityLog(string message, ActivityLogType logType = ActivityLogType.Info)
        {
            if (string.IsNullOrWhiteSpace(message))
                return;

            ActivityLog.Add(new RenderActivityLogEntry(message, logType));
            while (ActivityLog.Count > ActivityLogFilter.MaxEntries)
                ActivityLog.RemoveAt(0);

            _activityLogList?.ScrollIntoView(ActivityLog.LastOrDefault());
        }

        private void UpdateCenterRenderProgress(double progress)
        {
            if (_renderProgressSummary == null)
                return;

            progress = Math.Max(0, Math.Min(1, progress));
            int activeNodes = Nodes.Count(x => x.Connected && !string.IsNullOrWhiteSpace(x.Activity));
            //A percentage only while something is actually rendering; afterwards it would be a stale number
            if (IsRendering)
                _renderProgressSummary.Text = $"{progress * 100:0}% complete";
            else if (activeNodes > 0)
                _renderProgressSummary.Text = $"{activeNodes} active node{(activeNodes == 1 ? "" : "s")}";
            else if (_queueRunState.Paused)
                _renderProgressSummary.Text = "Paused";
            else
                _renderProgressSummary.Text = "Idle";
        }

        public async void ConfigureNode(RenderNode node)
        {
            DeviceSettingsWindow.Show(this, node);
        }

        public void StartingRender(RenderTask task)
        {
            if (CurrentProject == null) return;
            string scene = task.Settings.Scene;
            
            if(!CurrentProject.ScenesAvailable.Contains(scene))
            {
                CurrentProject.ScenesAvailable.Add(scene);
                RefreshSceneCameraControls();
            }

            BlendFarmSettings.Instance.ApplyProjectSettings(CurrentProject.BlendFile, CurrentProject.GetProjectSettings());
            AddActivityLog($"Render started for {CurrentProject.BlendFileDisplay}");
            AddActivityLog($"Settings: {task.Settings.OutputWidth}x{task.Settings.OutputHeight}, {task.Settings.Samples} samples, {task.Settings.Strategy}");
            UpdateCenterRenderProgress(0);
        }

        private void AttachRenderTaskActivityLogging(RenderTask task)
        {
            if (task == null)
                return;

            task.OnSubTaskStarted += RenderTaskSubTaskStarted;
            task.OnSubTaskFinished += RenderTaskSubTaskFinished;
        }

        private void DetachRenderTaskActivityLogging(RenderTask task)
        {
            if (task == null)
                return;

            task.OnSubTaskStarted -= RenderTaskSubTaskStarted;
            task.OnSubTaskFinished -= RenderTaskSubTaskFinished;
        }

        private void RenderTaskSubTaskStarted(RenderNode node, RenderSubTask task)
        {
            AddRenderSubTaskActivity(node, task, "started");
        }

        private void RenderTaskSubTaskFinished(RenderNode node, RenderSubTask task)
        {
            AddRenderSubTaskActivity(node, task, "finished");
        }

        private void AddRenderSubTaskActivity(RenderNode node, RenderSubTask task, string action)
        {
            if (node == null || task == null)
                return;

            Dispatcher.UIThread.InvokeAsync(() =>
            {
                AddActivityLog($"{node.NodeTitle} {action} {FormatRenderSubTask(task)}");
            });
        }

        private static string FormatRenderSubTask(RenderSubTask task)
        {
            if (task == null)
                return "render task";

            return task.Crop
                ? $"tile for frame {task.Frame}"
                : $"frame {task.Frame}";
        }

        public async Task<BlenderPeekResponse> RequestPeek(OpenBlenderProject currentProject)
        {
            if (currentProject == null || Manager == null) return null;

            //Check if any unsynced nodes
            if (!Manager.Nodes.Any(x => x.Connected && x.IsSessionSynced(currentProject.SessionID)))//!x.IsSynced))
            {
                if (!Manager.Nodes.Any(x => x.Connected))
                {
                    MessageWindow.Show(this, "No Nodes", "Need at least one connected node to import");
                    return null;
                }

                if (await YesNoWindow.Show(this, "No Synced Node", "Require atleast one synced node to import settings, would you like to sync?"))
                {
                    if (!currentProject.UseNetworkedPath)
                        await Manager.Sync(currentProject.BlendFile, UseSyncCompression);
                    else
                        await Manager.Sync(currentProject.BlendFile, currentProject.NetworkPathWindows, currentProject.NetworkPathLinux, currentProject.NetworkPathMacOS);
                }
                else return null;
            }

            //Start rendering thread
            return await Task.Run<BlenderPeekResponse>(async () =>
            {
                try
                {
                    BlenderPeekResponse peekInfo = await Manager.Peek(currentProject.BlendFile);

                    if (!peekInfo.Success)
                        throw new Exception(peekInfo.Message);

                    return peekInfo;

                }
                catch (Exception ex)
                {
                    await Dispatcher.UIThread.InvokeAsync(async () =>
                    {
                        MessageWindow.Show(this, "Failed Peek", "Failed peek due to:" + ex.Message);
                    });
                    return null;
                }
            });
        }
        public async Task ImportSettings()
        {
            OpenBlenderProject currentProject = CurrentProject;
            BlenderPeekResponse peekInfo = await RequestPeek(currentProject);
            if(peekInfo != null)
            {
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    currentProject.RenderWidth = peekInfo.RenderWidth;
                    currentProject.RenderHeight = peekInfo.RenderHeight;
                    currentProject.FrameStart = peekInfo.FrameStart;
                    currentProject.FrameEnd = peekInfo.FrameEnd;
                    currentProject.Samples = peekInfo.Samples;
                    currentProject.TriggerPropertyChange(
                        nameof(currentProject.RenderWidth),
                        nameof(currentProject.RenderHeight),
                        nameof(currentProject.FrameStart),
                        nameof(currentProject.FrameEnd),
                        nameof(currentProject.Samples));
                    LoadMeta(currentProject, peekInfo);
                });
            }
        }
        public async Task ImportMeta()
        {
            OpenBlenderProject currentProject = CurrentProject;
            BlenderPeekResponse peekInfo = await RequestPeek(currentProject);
            if (peekInfo != null)
            {
                LoadMeta(currentProject, peekInfo);
            }
        }

        public void LoadMeta(OpenBlenderProject project, BlenderPeekResponse peekInfo)
        {
            _loadingMeta = true;
            project.CamerasAvailable.Clear();
            project.CamerasAvailable.AddRange(peekInfo.Cameras);
            project.Camera = peekInfo.SelectedCamera;
            project.ScenesAvailable.Clear();
            project.ScenesAvailable.AddRange(peekInfo.Scenes);
            project.Scene = peekInfo.SelectedScene;
            RefreshSceneCameraControls();
            project.TriggerPropertyChange(
                nameof(project.CamerasAvailable),
                nameof(project.Camera),
                nameof(project.ScenesAvailable),
                nameof(project.Scene));
            _loadingMeta = false;
        }

        private void RefreshSceneCameraControls()
        {
            if (_sceneComboBox == null || _cameraComboBox == null || CurrentProject == null)
                return;

            _updatingSceneCameraControls = true;
            try
            {
                _sceneComboBox.Items = null;
                _sceneComboBox.Items = CurrentProject.ScenesAvailable;
                _sceneComboBox.SelectedItem = CurrentProject.ScenesAvailable.Contains(CurrentProject.Scene)
                    ? CurrentProject.Scene
                    : null;

                _cameraComboBox.Items = null;
                _cameraComboBox.Items = CurrentProject.CamerasAvailable;
                _cameraComboBox.SelectedItem = CurrentProject.CamerasAvailable.Contains(CurrentProject.Camera)
                    ? CurrentProject.Camera
                    : null;
            }
            finally
            {
                _updatingSceneCameraControls = false;
            }
        }

        private void SetCurrentProjectScene(string scene)
        {
            bool changed = CurrentProject.Scene != scene;
            CurrentProject.Scene = scene;
            if (_sceneComboBox != null && !_updatingSceneCameraControls && !Equals(_sceneComboBox.SelectedItem?.ToString(), scene))
                _sceneComboBox.SelectedItem = scene;
            Console.WriteLine($"UI scene selected: '{CurrentProject.Scene}'");

            if (changed && !_loadingMeta)
                ClearCurrentProjectCameraOverride();

            CurrentProject.TriggerPropertyChange(nameof(CurrentProject.Scene));
        }

        public void SelectSceneFromList(string scene)
        {
            if (CurrentProject == null)
                return;

            SetCurrentProjectScene(scene ?? "");
        }

        private void SetCurrentProjectCamera(string camera)
        {
            CurrentProject.Camera = camera;
            if (_cameraComboBox != null && !_updatingSceneCameraControls && !Equals(_cameraComboBox.SelectedItem?.ToString(), camera))
                _cameraComboBox.SelectedItem = camera;
            Console.WriteLine($"UI camera selected: '{CurrentProject.Camera}'");
            CurrentProject.TriggerPropertyChange(nameof(CurrentProject.Camera));
        }

        public void SelectCameraFromList(string camera)
        {
            if (CurrentProject == null)
                return;

            SetCurrentProjectCamera(camera ?? "");
        }

        private void ClearCurrentProjectCameraOverride()
        {
            CurrentProject.Camera = "";
            if (_cameraComboBox != null && !_updatingSceneCameraControls)
                _cameraComboBox.SelectedItem = null;
            Console.WriteLine("UI camera override cleared after scene change");
            CurrentProject.TriggerPropertyChange(nameof(CurrentProject.Camera));
        }

        public async Task Test()
        {
            OpenBlenderProject currentProject = CurrentProject;
            try
            {
                LocalServer.Manager.ExtractDependencies(Version.Name, currentProject.BlendFile, Manager.GetOrCreateSession(currentProject.BlendFile).FileID);
            }
            catch(Exception ex)
            {
                MessageWindow.Show(this, "Test failed", ex.Message);
            }
        }

        private void ResetRenderTiming()
        {
            if (_lastRenderTime != null)
                _lastRenderTime.Text = "0:00";
            if (_estimatedRenderTime != null)
                _estimatedRenderTime.Text = "Calculating...";
            UpdateCenterRenderProgress(0);
        }

        private void UpdateRenderTiming(Stopwatch watch, double progress)
        {
            if (_lastRenderTime != null)
                _lastRenderTime.Text = FormatDuration(watch.Elapsed);
            if (_estimatedRenderTime != null)
                _estimatedRenderTime.Text = GetEstimatedRemainingText(watch.Elapsed, progress);
            UpdateCenterRenderProgress(progress);
        }

        private static string GetEstimatedRemainingText(TimeSpan elapsed, double progress)
        {
            if (progress >= 1)
                return "Done";
            if (progress <= 0.001 || elapsed.TotalSeconds < 1)
                return "Calculating...";

            double remainingSeconds = elapsed.TotalSeconds * ((1 - progress) / progress);
            if (double.IsNaN(remainingSeconds) || double.IsInfinity(remainingSeconds) || remainingSeconds < 0)
                return "Calculating...";

            return "~ " + FormatDuration(TimeSpan.FromSeconds(remainingSeconds));
        }

        private static string FormatDuration(TimeSpan value)
        {
            if (value.TotalDays >= 1)
                return $"{(int)value.TotalDays}d {value.ToString(@"hh\:mm\:ss", CultureInfo.InvariantCulture)}";
            if (value.TotalHours >= 1)
                return value.ToString(@"h\:mm\:ss", CultureInfo.InvariantCulture);
            return value.ToString(@"m\:ss", CultureInfo.InvariantCulture);
        }

        private void ResetAnimationProgress(int startFrame, int endFrame)
        {
            if (_failedFramesPanel != null)
                _failedFramesPanel.IsVisible = false;
            SetAnimationRowsVisible(true);
            if (_animationProgressPanel != null)
                _animationProgressPanel.IsVisible = true;
            UpdateAnimationProgress(TimeSpan.Zero, startFrame, endFrame, 0, startFrame);
        }

        private void UpdateAnimationProgress(TimeSpan elapsed, int startFrame, int endFrame, int completedFrames, int currentFrame)
        {
            int totalFrames = Math.Max(1, endFrame - startFrame + 1);
            completedFrames = Math.Max(0, Math.Min(completedFrames, totalFrames));
            currentFrame = Math.Max(startFrame, Math.Min(currentFrame, endFrame));
            double progress = (double)completedFrames / totalFrames;

            if (_animationFramesRendered != null)
                _animationFramesRendered.Text = $"{completedFrames} / {totalFrames}";
            if (_animationCurrentFrame != null)
                _animationCurrentFrame.Text = completedFrames >= totalFrames ? "Done" : currentFrame.ToString(CultureInfo.InvariantCulture);
            if (_animationEstimatedRemaining != null)
                _animationEstimatedRemaining.Text = GetEstimatedRemainingText(elapsed, progress);
            if (_animationTimelineProgress != null)
                _animationTimelineProgress.Value = progress * 100;
            if (_animationTimeline != null)
                _animationTimeline.Text = BuildFrameTimeline(startFrame, endFrame, currentFrame, progress);
            UpdateCenterRenderProgress(progress);
        }

        private static string BuildFrameTimeline(int startFrame, int endFrame, int currentFrame, double progress)
        {
            int slots = 22;
            int marker = Math.Max(0, Math.Min(slots - 1, (int)Math.Round(progress * (slots - 1))));
            char[] line = Enumerable.Repeat('-', slots).ToArray();
            line[marker] = 'o';
            return $"{startFrame:000} {new string(line)} {endFrame:000}";
        }

        private void RecordRenderedFrames(int frames, TimeSpan elapsed)
        {
            if (DateTime.Today != _statsDate)
            {
                _statsDate = DateTime.Today;
                _framesRenderedToday = 0;
            }

            if (frames <= 0)
                return;

            _framesRenderedToday += frames;
            _totalFrameRenderTime += elapsed;
            _timedFrameCount += frames;
            RecordEstimatedTimeSaved(elapsed);
            UpdateRenderStats();
        }

        private void RecordEstimatedTimeSaved(TimeSpan elapsed)
        {
            int activeNodes = Manager?.Nodes?.Count(x => x.Connected) ?? 1;
            if (activeNodes > 1)
                _totalRenderTimeSaved += TimeSpan.FromSeconds(elapsed.TotalSeconds * (activeNodes - 1));
        }

        private void UpdateRenderStats()
        {
            if (DateTime.Today != _statsDate)
            {
                _statsDate = DateTime.Today;
                _framesRenderedToday = 0;
            }

            if (_statsTotalSaved != null)
                _statsTotalSaved.Text = FormatDuration(_totalRenderTimeSaved);
            if (_statsFramesToday != null)
                _statsFramesToday.Text = _framesRenderedToday.ToString(CultureInfo.InvariantCulture);
            if (_statsFastestNode != null)
            {
                RenderNode fastest = Manager?.Nodes?
                    .Where(x => x.PerformanceScorePP > 0)
                    .OrderByDescending(x => x.PerformanceScorePP)
                    .FirstOrDefault();
                _statsFastestNode.Text = fastest?.Name ?? "--";
            }
            if (_statsAverageFrame != null)
                _statsAverageFrame.Text = _timedFrameCount > 0
                    ? FormatDuration(TimeSpan.FromSeconds(_totalFrameRenderTime.TotalSeconds / _timedFrameCount))
                    : "--";
        }

        //Singular
        public async Task Render() => await Render(false, false);
        private async Task SyncProjectBeforeRender(OpenBlenderProject project)
        {
            if (project == null || Manager == null)
                return;

            Manager.GetRenderNodes();

            Console.WriteLine($"Syncing project before render: '{project.Name}' scene='{project.Scene}' camera='{project.Camera}'");

            if (!project.UseNetworkedPath)
                await Manager.Sync(project.BlendFile, UseSyncCompression);
            else
                await Manager.Sync(project.BlendFile, project.NetworkPathWindows, project.NetworkPathLinux, project.NetworkPathMacOS);
        }

        public async Task Render(bool noSync, bool noExcep = false)
        {
            if (!await TryRender(noSync, noExcep) && !noSync)
                AddActivityLog("Render Now ignored: another render is already running", ActivityLogType.Warning);
        }

        /// <summary>
        /// Returns false if nothing was started because another render already owns the nodes
        /// </summary>
        private async Task<bool> TryRender(bool noSync, bool noExcep)
        {
            //Render Now always renders what the Render tab currently says, right away. Queued items are started
            //with Start / Resume only, so a paused or scheduled queue stays exactly as it was. Two renders can't
            //overlap: TryBeginRender below refuses while a queue item (or anything else) owns the nodes, and the
            //queue loop in turn waits for this render to release them.
            if (!noSync && HasActiveQueueItems() && (_queueRunState.Paused || _queueRunState.ScheduledStart.HasValue))
                AddActivityLog("Render Now: rendering the current settings; the queue stays " + (_queueRunState.Paused ? "paused" : "scheduled"), ActivityLogType.Info);

            OpenBlenderProject currentProject = CurrentProject;
            if (currentProject == null)
                return true;

            //Claim the nodes before syncing, so a second click during the sync can't start another render
            if (!TryBeginRender(currentProject))
                return false;
            try
            {
                await RenderImage(currentProject, noSync, noExcep);
            }
            finally
            {
                EndRender();
            }
            return true;
        }

        private async Task RenderImage(OpenBlenderProject currentProject, bool noSync, bool noExcep)
        {
            //Show Progressbar
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                this._imageProgress.IsVisible = true;
                this._imageProgress.IsIndeterminate = true;
                ResetRenderTiming();
            });

            RenderManagerSettings settings = null;
            Stopwatch watch = new Stopwatch();
            RenderTask task = null;
            try
            {
                if (!noSync)
                    await SyncProjectBeforeRender(currentProject);

                //Reads UI controls, so it has to run on the UI thread (live render calls this from a worker)
                settings = await Dispatcher.UIThread.InvokeAsync(() => GetSettingsFromUI(currentProject));

                if (_renderCancelRequested)
                {
                    await Dispatcher.UIThread.InvokeAsync(() => this._imageProgress.IsVisible = false);
                    return;
                }

                //Render on a worker thread
                await Task.Run(async () =>
                {
                    watch.Start();

                    //Coalesce tile previews: skip a conversion while the previous one hasn't been shown yet,
                    //pixels are copied off the UI thread
                    ResultPreview preview = new ResultPreview((bitmap) =>
                    {
                        //Apply image to canvas
                        currentProject.LastImage = bitmap;
                        if (CurrentProject == currentProject)
                            RaisePropertyChanged(CurrentProjectProperty, null, CurrentProject);

                        UpdateRenderTiming(watch, task?.Progress ?? 0);
                    });

                    //Create Task
                    task = Manager.GetImageTask(currentProject.BlendFile, settings, preview.OnResultUpdated);
                    RenderTask localTask = task;
                    await Dispatcher.UIThread.InvokeAsync(() => currentProject.SetRenderTask(localTask));
                    AttachRenderTaskActivityLogging(task);

                    //Progress Updating
                    task.OnProgress += async (t, progress) =>
                    {
                        await Dispatcher.UIThread.InvokeAsync(() =>
                        {
                            this._imageProgress.IsIndeterminate = false;
                            this._imageProgress.Value = progress * 100;
                            UpdateRenderTiming(watch, progress);
                            if (progress >= 1)
                                AddActivityLog("Render processing complete", ActivityLogType.Success);
                        });
                    };
                    _ = Dispatcher.UIThread.InvokeAsync(() => StartingRender(localTask));

                    //Cancelled while the task was being set up
                    if (_renderCancelRequested)
                        await task.Cancel();

                    //Render
                    bool rendered = !task.Cancelled && await task.Render();
                    var finalImage = (task as IImageTask)?.FinalImage;
                    //A cancelled render still returns, don't report it as completed
                    bool cancelled = task.Cancelled || _renderCancelRequested;
                    bool completed = rendered && !cancelled && finalImage != null;

                    //Copy the final image off the UI thread, the UI only keeps its own copy
                    Bitmap finalBitmap = null;
                    if (finalImage != null)
                    {
                        RenderTask finishedTask = task;
                        try
                        {
                            finalBitmap = finalImage.ToAvaloniaBitmap(finishedTask.ResultLock);
                        }
                        finally
                        {
                            lock (finishedTask.ResultLock)
                                finalImage.Dispose();
                        }
                    }

                    //Finalize
                    await Dispatcher.UIThread.InvokeAsync(() =>
                    {
                        preview.Close();
                        if (finalBitmap != null)
                        {
                            currentProject.LastImage = finalBitmap;
                            if (currentProject == CurrentProject)
                                RaisePropertyChanged(CurrentProjectProperty, null, CurrentProject);
                        }
                        this._imageProgress.IsVisible = false;
                        if (completed)
                        {
                            UpdateRenderTiming(watch, 1);
                            RecordRenderedFrames(1, watch.Elapsed);
                            AddActivityLog($"Render completed in {FormatDuration(watch.Elapsed)}", ActivityLogType.Success);
                            NotifyRenderCompleted(BuildCompletionInfo(currentProject, settings, true, false, watch.Elapsed, null));
                        }
                        else if (!cancelled)
                            AddActivityLog("Render stopped before completion", ActivityLogType.Warning);
                    });
                    watch.Stop();
                });
            }
            catch (Exception ex)
            {
                //Cancelling tears down the render, the resulting exception is not a failure
                bool cancelled = (task?.Cancelled ?? false) || _renderCancelRequested;
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    this._imageProgress.IsVisible = false;
                    if (cancelled)
                        return;
                    if (_estimatedRenderTime != null)
                        _estimatedRenderTime.Text = "Failed";
                    AddActivityLog($"Render failed: {ex.Message}", ActivityLogType.Error);
                    if (_animationEstimatedRemaining != null && _animationProgressPanel?.IsVisible == true)
                        _animationEstimatedRemaining.Text = "Failed";
                    NotifyRenderCompleted(BuildCompletionInfo(currentProject, settings, false, false, watch.Elapsed, ex.Message));
                });

                if (!noExcep && !cancelled)
                    await MessageWindow.ShowOnUIThread(this, "Failed Render", "Failed render due to:" + ex.Message);
            }
            finally
            {
                Manager.ClearLastTask();
                DetachRenderTaskActivityLogging(task);
                await ClearProjectTask(currentProject, task);
            }
        }

        public async void RenderAnimation()
        {
            OpenBlenderProject currentProject = CurrentProject;
            if (currentProject == null || IsRendering)
                return;

            try { currentProject.GetAnimationFrames(); }
            catch (FormatException ex)
            {
                await MessageWindow.Show(this, "Invalid frames", ex.Message);
                return;
            }

            //Validate provided fileformat
            if(string.IsNullOrEmpty(currentProject.AnimationFileFormat) || !currentProject.AnimationFileFormat.Contains("#"))
            {
                await MessageWindow.Show(this, "Invalid file format", "File format should contain a '#' for frame number");
                return;
            }
            if (!OutputNaming.TryValidateTemplate(currentProject.AnimationFileFormat, out string animationFormatError))
            {
                await MessageWindow.Show(this, "Invalid file format", animationFormatError);
                return;
            }
            string animationFileFormat = currentProject.AnimationFileFormat;

            string outputDir = await OpenFolderDialog("Select a directory to save frames to");
            if (string.IsNullOrEmpty(outputDir))
                return;

            _lastAnimationDirectory = outputDir;
            RememberOutputFolder(currentProject, outputDir);

            //Claim the nodes before syncing, so a second click during the sync can't start another render
            if (!TryBeginRender(currentProject))
                return;
            try
            {
                await RenderAnimationInternal(currentProject, animationFileFormat, outputDir);
            }
            catch (Exception ex)
            {
                //async void: never let an exception escape and crash the app
                Console.WriteLine("Animation render failed: " + ex.Message);
            }
            finally
            {
                EndRender();
            }
        }

        private async Task RenderAnimationInternal(OpenBlenderProject currentProject, string animationFileFormat, string outputDir)
        {
            int[] selectedFrames = currentProject.GetAnimationFrames().ToArray();
            int firstFrame = selectedFrames.First();
            int lastFrame = selectedFrames.Last();
            bool encodeMp4 = currentProject.EncodeMp4;
            int encodingFPS = currentProject.EncodingFPS;
            bool skipExisting = currentProject.SkipExistingFrames;
            DateTime renderStartTime = DateTime.Now;
            PersistAnimationSettings(currentProject);
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                this._imageProgress.IsVisible = true;
                this._imageProgress.IsIndeterminate = true;
                ResetRenderTiming();
                ResetAnimationProgress(firstFrame, lastFrame);
            });

            RenderManagerSettings settings = null;
            Stopwatch watch = new Stopwatch();
            RenderTask rtask = null;
            try
            {
                await SyncProjectBeforeRender(currentProject);

                settings = await Dispatcher.UIThread.InvokeAsync(() => GetSettingsFromUI(currentProject));
                settings.Frame = firstFrame;

                if (_renderCancelRequested)
                {
                    await Dispatcher.UIThread.InvokeAsync(() => this._imageProgress.IsVisible = false);
                    return;
                }

                await Task.Run(async () =>
                {
                    watch.Start();
                    int completedFrames = 0;
                    int totalFrames = selectedFrames.Length;
                    DateTime lastFrameFinishedAt = DateTime.UtcNow;
                    //Captured once so every frame of a run shares the same {date}/{time} tokens.

                    //Resume: leave out frames that already have an output file
                    List<int> skipFrames = new List<int>();
                    if (skipExisting)
                    {
                        skipFrames = selectedFrames.Where(frame => File.Exists(Path.Combine(outputDir,
                            OutputNaming.FormatOutputFileName(animationFileFormat, BuildAnimationOutputContext(currentProject, settings, frame, firstFrame, lastFrame, renderStartTime))))).ToList();
                        completedFrames = skipFrames.Count;
                        if (skipFrames.Count > 0)
                            Dispatcher.UIThread.Post(() => AddActivityLog($"Skipping {skipFrames.Count} frame(s) already in the output folder"));
                        if (skipFrames.Count >= totalFrames)
                        {
                            await Dispatcher.UIThread.InvokeAsync(() => this._imageProgress.IsVisible = false);
                            if (encodeMp4)
                            {
                                await EncodeAnimationAsync(currentProject, animationFileFormat, outputDir, selectedFrames.Select(frame => Path.Combine(outputDir,
                                    OutputNaming.FormatOutputFileName(animationFileFormat, BuildAnimationOutputContext(currentProject, settings, frame, firstFrame, lastFrame, renderStartTime)))).ToArray(), encodingFPS);
                                return;
                            }
                            await MessageWindow.ShowOnUIThread(this, "Nothing to render", "All frames already exist in the output folder.\nDisable 'Skip existing frames' to render them again.");
                            return;
                        }
                    }

                    //Create Task
                    rtask = Manager.GetAnimationTask(currentProject.BlendFile, firstFrame, lastFrame, settings, (task, frame) =>
                    {
                        int renderedFrame = task.Frame;
                        string fileName = OutputNaming.FormatOutputFileName(animationFileFormat, BuildAnimationOutputContext(currentProject, settings, task.Frame, firstFrame, lastFrame, renderStartTime));
                        string filePath = Path.Combine(outputDir, fileName);

                        //Save synchronously and let failures throw, so the frame is retried instead of silently lost
                        try
                        {
                            File.WriteAllBytes(filePath, frame.Image);
                        }
                        catch (Exception ex)
                        {
                            Dispatcher.UIThread.Post(() => AddActivityLog($"Frame {task.Frame} failed to save: {ex.Message}", ActivityLogType.Error));
                            throw;
                        }

                        int renderedCount = Interlocked.Increment(ref completedFrames);
                        DateTime now = DateTime.UtcNow;
                        TimeSpan frameDuration = now - lastFrameFinishedAt;
                        lastFrameFinishedAt = now;
                        byte[] frameBytes = frame.Image;
                        string renderFormat = task.Parent.Settings.RenderFormat;

                        //Decode and copy the preview here, off the UI thread
                        Bitmap framePreview = null;
                        Exception previewException = null;
                        try
                        {
                            using (SKBitmap img = ImageConverter.Convert(frameBytes, renderFormat))
                                framePreview = img?.ToAvaloniaBitmap();
                        }
                        catch (Exception ex)
                        {
                            previewException = ex;
                        }

                        //Apply image to canvas
                        _ = Dispatcher.UIThread.InvokeAsync(() =>
                        {
                            try
                            {
                                if (previewException != null)
                                    throw previewException;
                                currentProject.LastImage = framePreview ?? Statics.NoPreviewImage;
                                if (currentProject == CurrentProject)
                                    RaisePropertyChanged(CurrentProjectProperty, null, CurrentProject);
                            }
                            catch (Exception ex)
                            {
                                _ = MessageWindow.Show(this, "GUI Exception", "An error occured trying to load animation Bitmap in GUI.\n(Animation frame should still be saved)");
                            }
                            double progress = rtask?.Progress ?? ((double)renderedCount / totalFrames);
                            UpdateRenderTiming(watch, progress);
                            UpdateSelectedAnimationProgress(watch.Elapsed, selectedFrames, renderedCount, renderedFrame);
                            RecordRenderedFrames(1, frameDuration);
                            AddActivityLog($"Saved frame {task.Frame} as {fileName} ({renderedCount}/{totalFrames})");
                        });
                    }, skipFrames);
                    ((AnimationTask)rtask).SelectedFrames = selectedFrames;
                    RenderTask localTask = rtask;
                    await Dispatcher.UIThread.InvokeAsync(() => currentProject.SetRenderTask(localTask));
                    AttachRenderTaskActivityLogging(rtask);

                    //Progress Updating
                    rtask.OnProgress += async (task, progress) =>
                    {
                        await Dispatcher.UIThread.InvokeAsync(() =>
                        {
                            this._imageProgress.IsIndeterminate = false;
                            this._imageProgress.Value = progress * 100;
                            UpdateRenderTiming(watch, progress);
                            UpdateSelectedAnimationProgress(watch.Elapsed, selectedFrames, completedFrames, selectedFrames[Math.Min(completedFrames, selectedFrames.Length - 1)]);
                        });
                    };
                    _ = Dispatcher.UIThread.InvokeAsync(() => StartingRender(localTask));

                    //Cancelled while the task was being set up
                    if (_renderCancelRequested)
                        await rtask.Cancel();

                    //Render
                    bool success = !rtask.Cancelled && await rtask.Render();
                    bool cancelled = rtask.Cancelled || _renderCancelRequested;
                    success = success && !cancelled;
                    double finalProgress = rtask.Progress;
                    await Dispatcher.UIThread.InvokeAsync(() =>
                    {
                        UpdateRenderTiming(watch, success ? 1 : finalProgress);
                        UpdateSelectedAnimationProgress(watch.Elapsed, selectedFrames, completedFrames, selectedFrames[Math.Min(completedFrames, selectedFrames.Length - 1)]);
                        this._imageProgress.IsVisible = false;
                        if (success)
                        {
                            AddActivityLog($"Animation render completed in {FormatDuration(watch.Elapsed)}", ActivityLogType.Success);
                            RenderCompletionInfo info = BuildCompletionInfo(currentProject, settings, true, true, watch.Elapsed, null);
                            info.FrameStart = firstFrame;
                            info.FrameEnd = lastFrame;
                            info.FrameCount = selectedFrames.Length;
                            info.OutputDirectory = outputDir;
                            NotifyRenderCompleted(info);
                        }
                        else if (!cancelled)
                            AddActivityLog("Animation render stopped before completion", ActivityLogType.Warning);
                    });
                    if (success)
                        _ = MessageWindow.ShowOnUIThread(this, "Animation Rendered", $"{selectedFrames.Length} selected frames rendered.\nLocated at {outputDir}.");

                    watch.Stop();
                    if (success && encodeMp4)
                        await EncodeAnimationAsync(currentProject, animationFileFormat, outputDir, selectedFrames.Select(frame => Path.Combine(outputDir,
                            OutputNaming.FormatOutputFileName(animationFileFormat, BuildAnimationOutputContext(currentProject, settings, frame, firstFrame, lastFrame, renderStartTime)))).ToArray(), encodingFPS);
                });
            }
            catch (Exception ex)
            {
                //Cancelling tears down the render, the resulting exception is not a failure
                bool cancelled = (rtask?.Cancelled ?? false) || _renderCancelRequested;
                if (rtask is AnimationTask animation && !cancelled)
                    ShowManualAnimationFailures(animation, currentProject, settings, animationFileFormat, outputDir, renderStartTime);
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    this._imageProgress.IsVisible = false;
                    if (cancelled)
                        return;
                    if (_estimatedRenderTime != null)
                        _estimatedRenderTime.Text = "Failed";
                    AddActivityLog($"Animation render failed: {ex.Message}", ActivityLogType.Error);
                    if (_animationEstimatedRemaining != null && _animationProgressPanel?.IsVisible == true)
                        _animationEstimatedRemaining.Text = "Failed";
                    NotifyRenderCompleted(BuildCompletionInfo(currentProject, settings, false, true, watch.Elapsed, ex.Message));
                });

                if (!cancelled)
                    await MessageWindow.ShowOnUIThread(this, "Failed Render", "Failed render due to:" + ex.Message);
            }
            finally
            {
                Manager.ClearLastTask();
                DetachRenderTaskActivityLogging(rtask);
                await ClearProjectTask(currentProject, rtask);
                //Posted after any failure report, which keeps the panel up for the retry button
                HideAnimationProgressAsync();
            }
        }

        public async Task CancelRender()
        {
            //Target the project that is actually rendering, not just the visible tab
            OpenBlenderProject project = _renderingProject ?? CurrentProject;
            RenderTask task = project?.CurrentTask;
            if (IsRendering)
                _renderCancelRequested = true;
            if (task != null)
            {
                try
                {
                    await task.Cancel();
                }
                catch (Exception ex)
                {
                    Console.WriteLine("Failed to cancel render: " + ex.Message);
                }
            }
            //The render unwinds on its own and clears the project's task when it's done
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                this._imageProgress.IsVisible = false;
                if (_estimatedRenderTime != null)
                    _estimatedRenderTime.Text = "Cancelled";
                if (_animationEstimatedRemaining != null && _animationProgressPanel?.IsVisible == true)
                    _animationEstimatedRemaining.Text = "Cancelled";
                AddActivityLog("Render cancelled", ActivityLogType.Warning);
                UpdateCenterRenderProgress(task?.Progress ?? 0);
            });
        }

        public void SaveAsDefault()
        {
            OpenBlenderProject project = CurrentProject;
            if (project == null)
                return;
            bool saved = false;
            try { saved = project.SaveAsDefault(); }
            catch (Exception ex) { Console.WriteLine($"Failed to save default settings: {ex.Message}"); }
            if (saved)
                AddActivityLog($"Saved the settings of {project.BlendFileDisplay} as the default for new projects", ActivityLogType.Success);
            else
                AddActivityLog("Could not save the default settings (the settings file could not be written)", ActivityLogType.Error);
        }

        //Queue
        private int _queueLoopId = 0;

        public void StartQueueingProcess()
        {
            lock (_queueLoopLock)
            {
                if (_queueTask != null)
                    return;
                //A paused queue (or one waiting for its schedule) has no loop; Resume / the schedule timer start it.
                if (!_queueRunState.CanStart(DateTimeOffset.Now))
                    return;

                SetQueueing(true);
                _queueCts = new CancellationTokenSource();
                CancellationToken token = _queueCts.Token;
                int id = ++_queueLoopId;
                _queueTask = Task.Run(() => RunQueueLoop(token, id));
            }
        }

        private void SetQueueing(bool value)
        {
            bool old = IsQueueing;
            IsQueueing = value;
            if (old != value)
                Dispatcher.UIThread.Post(() =>
                {
                    RaisePropertyChanged(IsQueueingProperty, old, value);
                    UpdatePresentationState();
                    RefreshQueueTools();
                });
        }

        //Must hold _queueLoopLock. Idempotent per loop, and never touches a newer loop's state.
        private void ReleaseQueueLoopLocked(int id)
        {
            if (id != _queueLoopId || _queueTask == null)
                return;
            _queueTask = null;
            _queueCts?.Dispose();
            _queueCts = null;
            //The loop is gone, so the queue is no longer processing
            SetQueueing(false);
        }

        //Decides under the loop lock whether the loop ends, so a concurrent Resume/Start can't be lost
        //between "nothing to do" and the loop being released.
        private bool TryEndQueueLoop(int id, out bool paused)
        {
            lock (_queueLoopLock)
            {
                paused = _queueRunState.Paused;
                if (!_queueRunState.CanStart(DateTimeOffset.Now) || GetNextQueueItem() == null)
                {
                    ReleaseQueueLoopLocked(id);
                    return true;
                }
                return false;
            }
        }

        private volatile bool _queueWaitingForNodes;

        private enum QueueNodeStatus { Ready, Stop }

        //Waits (bounded) for nodes that are connecting or auto-reconnecting; pauses the queue with a clear message
        //instead of failing every item when no node becomes usable.
        private async Task<QueueNodeStatus> WaitForQueueNodes(CancellationToken token)
        {
            DateTime started = DateTime.UtcNow;
            bool logged = false;
            try
            {
                while (true)
                {
                    token.ThrowIfCancellationRequested();
                    if (Manager == null)
                        return QueueNodeStatus.Ready;
                    var (usable, pending) = Manager.CountRenderNodes();
                    switch (QueueNodeWait.Decide(usable, pending, DateTime.UtcNow - started))
                    {
                        case NodeWaitDecision.Ready:
                            if (logged)
                                Dispatcher.UIThread.Post(() => AddActivityLog("Render nodes connected; continuing the queue", ActivityLogType.Success));
                            return QueueNodeStatus.Ready;
                        case NodeWaitDecision.GiveUp:
                            _queueRunState.Pause();
                            Dispatcher.UIThread.Post(() =>
                            {
                                PersistQueueRunState();
                                RefreshQueueTools();
                                AddActivityLog("Queue paused: no enabled render node is connected. Connect a node (or enable one) and press Start / Resume.", ActivityLogType.Warning);
                            });
                            return QueueNodeStatus.Stop;
                    }
                    if (!logged)
                    {
                        logged = true;
                        _queueWaitingForNodes = true;
                        Dispatcher.UIThread.Post(() =>
                        {
                            AddActivityLog("Waiting for render nodes to connect (up to 2 minutes) before starting the queue", ActivityLogType.Warning);
                            RefreshQueueTools();
                        });
                    }
                    await Task.Delay(1000, token);
                    if (!_queueRunState.CanStart(DateTimeOffset.Now))
                        return QueueNodeStatus.Stop;
                }
            }
            finally
            {
                if (_queueWaitingForNodes)
                {
                    _queueWaitingForNodes = false;
                    Dispatcher.UIThread.Post(RefreshQueueTools);
                }
            }
        }

        private async Task RunQueueLoop(CancellationToken token, int id)
        {
            try
            {
                while (!token.IsCancellationRequested)
                {
                    //Exceptions are handled per iteration, so "continue" really continues the queue
                    try
                    {
                        await Task.Delay(500, token);

                        //Paused, scheduled for later or empty: leave the loop so IsQueueing is released
                        if (TryEndQueueLoop(id, out _))
                        {
                            return;
                        }

                        if (await WaitForQueueNodes(token) == QueueNodeStatus.Stop)
                            continue;

                        QueueItem item;
                        lock (Queue)
                        {
                            item = GetNextQueueItem();
                            if (item == null)
                                continue;
                            if (!TryBeginRender(item.Project))
                                continue;
                            item.ReserveForExecution();
                        }
                        try
                        {
                            await item.Execute(this, Manager);
                        }
                        finally
                        {
                            EndRender();
                        }

                        //Don't pick the same item again while it is still settling
                        while (item.Active && !item.IsQueued && !_queueRunState.Paused && IsQueueing && !token.IsCancellationRequested)
                            await Task.Delay(500, token);

                        RefreshQueueName();
                        await Task.Delay(1500, token);
                    }
                    catch (OperationCanceledException) when (token.IsCancellationRequested)
                    {
                        break;
                    }
                    catch (Exception ex)
                    {
                        if (!await YesNoWindow.ShowOnUIThread(this, "Exception in Queue", $"Exception \"{ex.Message}\" occured in queue. Continue queue process?"))
                            break;
                    }
                    finally
                    {
                        RefreshQueueName();
                    }
                }
            }
            finally
            {
                lock (_queueLoopLock)
                    ReleaseQueueLoopLocked(id);
                RefreshQueueName();
            }
        }

        public async Task AddToQueueReplace()
        {
            if (CurrentProject == null) return;
            OpenBlenderProject proj = CurrentProject;

            QueueItem existing = GetProjectQueueItem(proj);

            if(existing != null)
            {
                if (existing.Active)
                    await existing.UpdateValues(this, Manager, GetSettingsFromUI(proj));
            }
            else
                await AddToQueueNew();
        }
        public async Task AddToQueueNew()
        {
            if (CurrentProject == null) return;
            OpenBlenderProject proj = CurrentProject;

            RenderManagerSettings settings = GetSettingsFromUI(proj);

            string saveTo = null;
            if(await YesNoNeverWindow.Show(this, "Queue Save", "Would you like to save this render to a specific path when it finishes?", "saveQueue"))
            {
                saveTo = await OpenSaveFileDialog("Save BlendFarm queue result", "render.png");
                if (!string.IsNullOrEmpty(saveTo)) RememberOutputFolder(proj, Path.GetDirectoryName(Path.GetFullPath(saveTo)));
            }

            QueueItem item = new QueueItem(this, proj, settings, saveTo);

            lock(Queue)
                Queue.Add(item);

            QueueMutated();

        }
        public async Task AddAnimationToQueueNew()
        {
            if (CurrentProject == null) return;
            OpenBlenderProject proj = CurrentProject;

            RenderManagerSettings settings = GetSettingsFromUI(proj);

            int[] selectedFrames;
            try
            {
                selectedFrames = proj.GetAnimationFrames().ToArray();
                if (string.IsNullOrWhiteSpace(proj.AnimationFileFormat) || !proj.AnimationFileFormat.Contains("#"))
                    throw new FormatException("Frame filenames must include #.");
                if (!OutputNaming.TryValidateTemplate(proj.AnimationFileFormat, out string formatError)) throw new FormatException(formatError);
            }
            catch (FormatException ex)
            {
                await MessageWindow.Show(this, "Invalid animation settings", ex.Message);
                return;
            }
            settings.Frame = selectedFrames.First();

            string saveTo = await OpenFolderDialog("Directory to save frames to");
            if (string.IsNullOrEmpty(saveTo)) return;
            RememberOutputFolder(proj, saveTo);

            QueueItem item = new QueueItem(this, proj, settings, saveTo, selectedFrames.Length)
            {
                Animation = true,
                FrameNumbers = selectedFrames,
                FrameStep = proj.FrameStep,
                FrameList = proj.FrameList,
                EncodeMp4 = proj.EncodeMp4,
                EncodingFPS = proj.EncodingFPS,
                FrameFormat = proj.AnimationFileFormat
            };

            lock (Queue)
                Queue.Add(item);
            QueueMutated();
        }
        public QueueItem GetNextQueueItem()
        {
            lock (Queue)
                return Queue.FirstOrDefault(x => x.Active);
        }
        public void RemoveQueueItem(QueueItem item)
        {
            lock(Queue)
                Queue.Remove(item);
            if (item.Task != null && !item.Completed && item.Active)
                item.CancelQueueItem();
            QueueMutated();
        }

        //Persists the still-queued items to disk.
        public void SaveQueue()
        {
            List<QueueItemDTO> dtos;
            lock (Queue)
                dtos = Queue.Where(x => x.IsQueued).Select(x => x.ToDTO()).ToList();
            BlendFarmSettings.Instance.RenderQueue = dtos;
            BlendFarmSettings.Instance.Save();
            AddActivityLog($"Saved {dtos.Count} queued item(s)", ActivityLogType.Success);
        }

        //Rebuilds queued items from disk, re-opening projects as needed.
        public void LoadQueue()
        {
            List<QueueItemDTO> dtos = BlendFarmSettings.Instance.RenderQueue ?? new List<QueueItemDTO>();
            int loaded = 0;
            int skipped = 0;
            foreach (QueueItemDTO dto in dtos)
            {
                if (string.IsNullOrEmpty(dto.BlendFile))
                {
                    skipped++;
                    continue;
                }

                OpenBlenderProject proj = Projects.FirstOrDefault(x => string.Equals(x.BlendFile, dto.BlendFile, StringComparison.OrdinalIgnoreCase));
                if (proj == null)
                {
                    if (!File.Exists(dto.BlendFile))
                    {
                        AddActivityLog($"Queue item skipped, blend file not found: {dto.BlendFile}", ActivityLogType.Warning);
                        skipped++;
                        continue;
                    }
                    proj = LoadProject(dto.BlendFile);
                    if (dto.UseNetworkedPath)
                    {
                        proj.UseNetworkedPath = true;
                        proj.NetworkPathWindows = dto.NetworkPathWindows;
                        proj.NetworkPathLinux = dto.NetworkPathLinux;
                        proj.NetworkPathMacOS = dto.NetworkPathMacOS;
                    }
                }

                QueueItem item = QueueItem.FromDTO(this, proj, dto);
                lock (Queue)
                    Queue.Add(item);
                loaded++;
            }
            RefreshQueueName();
            AddActivityLog($"Loaded {loaded} queued item(s)" + (skipped > 0 ? $", {skipped} skipped" : ""),
                loaded > 0 ? ActivityLogType.Success : ActivityLogType.Info);
        }

        //Removes all items that aren't currently rendering.
        public void ClearQueue()
        {
            lock (Queue)
            {
                for (int i = Queue.Count - 1; i >= 0; i--)
                    if (Queue[i].IsDeletable)
                        Queue.RemoveAt(i);
            }
            QueueMutated();
            AddActivityLog("Cleared queue", ActivityLogType.Info);
        }

        public void MoveQueueItemUp(QueueItem item) => MoveQueueItem(item, -1);
        public void MoveQueueItemDown(QueueItem item) => MoveQueueItem(item, 1);
        private void MoveQueueItem(QueueItem item, int direction)
        {
            lock (Queue)
            {
                int i = Queue.IndexOf(item);
                if (i < 0)
                    return;
                int j = i + direction;
                if (j < 0 || j >= Queue.Count)
                    return;
                //Only reorder among queued (not running/completed) items.
                if (!Queue[i].IsQueued || !Queue[j].IsQueued)
                    return;
                Queue.Move(i, j);
            }
            QueueMutated();
        }

        public void DuplicateQueueItem(QueueItem item)
        {
            if (item == null)
                return;
            QueueItem copy = QueueItem.FromDTO(this, item.Project, item.ToDTO());
            lock (Queue)
            {
                int i = Queue.IndexOf(item);
                if (i < 0)
                    Queue.Add(copy);
                else
                    Queue.Insert(i + 1, copy);
            }
            QueueMutated();
        }

        public async void BenchmarkNode(RenderNode node)
        {
            if (node == null)
                return;
            await BenchmarkNodesInternal(new List<RenderNode> { node });
        }

        public async void BenchmarkAll()
        {
            List<RenderNode> connected;
            lock (Nodes)
                connected = Nodes.Where(x => x.Connected && x.IsEnabled).ToList();
            await BenchmarkNodesInternal(connected);
        }

        //Renders a small fixed workload on each node to score it (pixels/ms). Runs nodes
        //sequentially so they don't contend and skew each other's timing.
        private async Task BenchmarkNodesInternal(List<RenderNode> nodes)
        {
            if (IsRendering || HasActiveQueueItems())
            {
                await MessageWindow.Show(this, "Benchmark", "Cannot benchmark while a render or queue is active.");
                return;
            }

            OpenBlenderProject project = CurrentProject;
            if (project == null || string.IsNullOrEmpty(project.BlendFile) || !File.Exists(project.BlendFile))
            {
                await MessageWindow.Show(this, "Benchmark", "Open a valid .blend project before benchmarking.");
                return;
            }

            List<RenderNode> targets = nodes?.Where(x => x != null && x.Connected && x.IsEnabled).ToList() ?? new List<RenderNode>();
            if (targets.Count == 0)
            {
                AddActivityLog("No connected nodes to benchmark", ActivityLogType.Warning);
                return;
            }

            if (!TryBeginRender(project))
                return;
            try
            {
                AddActivityLog($"Benchmark started for {targets.Count} node(s)", ActivityLogType.Info);
                await SyncManagedNodes(project, targets);

                RenderManagerSettings baseSettings = GetSettingsFromUI(project);
                List<(RenderNode node, decimal score)> results = new List<(RenderNode, decimal)>();

                foreach (RenderNode node in targets)
                {
                    if (!node.Connected || !node.IsEnabled)
                        continue;
                    try
                    {
                        AddActivityLog($"Benchmarking {node.NodeTitle}...", ActivityLogType.Info);
                        RenderManagerSettings bench = new RenderManagerSettings()
                        {
                            Frame = baseSettings.Frame,
                            Scene = baseSettings.Scene,
                            Camera = baseSettings.Camera,
                            Engine = baseSettings.Engine,
                            RenderFormat = "PNG",
                            Strategy = RenderStrategy.SplitHorizontal,
                            Order = baseSettings.Order,
                            OutputWidth = 256,
                            OutputHeight = 256,
                            ChunkWidth = 1m,
                            ChunkHeight = 1m,
                            Samples = 16,
                            Denoiser = "",
                            UseAutoPerformance = false //don't let a cold score skew a single-node split
                        };

                        BlendFarmFileSession session = Manager.GetOrCreateSession(project.BlendFile);
                        RenderTask task = RenderTask.GetImageRenderTask(new List<RenderNode> { node }, session.SessionID, Manager.Version, session.FileID, bench);
                        task.FileID = Manager.UpdateFileVersion(project.BlendFile, project.UseNetworkedPath);

                        await task.Render();

                        decimal score = node.PerformanceScorePP;
                        results.Add((node, score));
                        AddActivityLog($"{node.NodeTitle} scored {score:0.####} px/ms", ActivityLogType.Success);
                        PersistNodePerformance(node);
                    }
                    catch (Exception ex)
                    {
                        AddActivityLog($"Benchmark failed for {node.NodeTitle}: {ex.Message}", ActivityLogType.Error);
                    }
                }

                List<(RenderNode node, decimal score)> ranked = results.OrderByDescending(r => r.score).ToList();
                for (int i = 0; i < ranked.Count; i++)
                    AddActivityLog($"#{i + 1}: {ranked[i].node.NodeTitle} ({ranked[i].score:0.####} px/ms)", ActivityLogType.Info);

                await Dispatcher.UIThread.InvokeAsync(() => UpdateRenderStats());
            }
            catch (Exception ex)
            {
                AddActivityLog($"Benchmark failed: {ex.Message}", ActivityLogType.Error);
            }
            finally
            {
                EndRender();
            }
        }

        private void PersistNodePerformance(RenderNode node)
        {
            if (node == null || string.IsNullOrEmpty(node.Name))
                return;

            BlendFarmSettings settings = BlendFarmSettings.Instance;
            if (!settings.PastClients.ContainsKey(node.Name))
            {
                settings.PastClients[node.Name] = new BlendFarmSettings.HistoryClient()
                {
                    Name = node.Name,
                    Address = node.Address
                };
            }
            settings.PastClients[node.Name].PerformanceScorePP = node.PerformanceScorePP;
            settings.TrySave();
        }


        public async Task SaveImage()
        {
            OpenBlenderProject project = CurrentProject;
            if (project?.LastImage == null) return;
            string result = await OpenSaveFileDialog("Save current BlendFarm render", GetDefaultSaveFileName(project));
            Bitmap image = project.LastImage;
            if (result != null && image != null)
            {
                try
                {
                    Statics.SaveImage(image, result);
                    RememberOutputFolder(project, Path.GetDirectoryName(Path.GetFullPath(result)));
                    RecordSavedImageForHistory(project, result);
                }
                catch (Exception ex)
                {
                    await MessageWindow.Show(this, "Failed to save", $"Failed to save image: {ex.Message}");
                }
            }
        }

        //Expands the project's output template into a default filename for the save dialog.
        private string GetDefaultSaveFileName(OpenBlenderProject proj)
        {
            if (proj == null)
                return "render.png";

            RenderManagerSettings settings = GetSettingsFromUI(proj);
            string name = OutputNaming.FormatOutputFileName(proj.OutputTemplate, BuildOutputContext(proj, settings, proj.FrameStart, DateTime.Now));

            if (string.IsNullOrWhiteSpace(name))
                name = "render";
            if (!OutputNaming.HasImageExtension(name))
            {
                string ext = Client.ImageTypes.ImageFormats.GetExtension(settings.RenderFormat) ?? "png";
                name = name + "." + ext;
            }
            return name;
        }


        public void StartLiveRender()
        {
            if (!IsLiveChanging && Manager != null && CurrentProject != null && Projects.Count == 1 && !IsQueueing)
            {
                IsLiveChanging = true;
                Manager.OnFileChanged += RenderOnFileChange;
                Manager.AlwaysUpdateFile = true;
                RaisePropertyChanged(IsLiveChangingProperty, false, true);
                UpdatePresentationState();
            }
        }
        public void StopLiveRender()
        {
            Manager.AlwaysUpdateFile = false;
            Manager.OnFileChanged -= RenderOnFileChange;
            IsLiveChanging = false;
            RaisePropertyChanged(IsLiveChangingProperty, true, false);
            UpdatePresentationState();
        }

        public async Task SelectNetworkWindowsPath()
        {
            string path = await OpenFileDialog("Select Network Path for Windows nodes", "Blend file (.blend)", "blend");
            if (path == null)
                return;

            CurrentProject?.SetWindowsNetworkPath(path);
        }
        public async Task SelectNetworkLinuxPath()
        {
            string path = await OpenFileDialog("Select Network Path for Linux nodes", "Blend file (.blend)", "blend");
            if (path == null)
                return;

            CurrentProject?.SetLinuxNetworkPath(path);
        }
        public async Task SelectNetworkMacOSPath()
        {
            string path = await OpenFileDialog("Select Network Path for MacOS nodes", "Blend file (.blend)", "blend");
            if (path == null)
                return;

            CurrentProject?.SetMacOSNetworkPath(path);
        }


        //Buttons Top
        public void Github()
        {
            OpenUrl("https://github.com/BlueEnd07/BlendFarm");
        }
        public void Help()
        {
            OpenUrl("https://github.com/BlueEnd07/BlendFarm#readme");
        }
        private static void OpenUrl(string url)
        {
            Process.Start(new ProcessStartInfo(url)
            {
                UseShellExecute = true
            });
        }

        //Dialogs
        public async Task<string> OpenSaveFileDialog(string title, string initialName)
        {
            SaveFileDialog dialog = new SaveFileDialog()
            {
                Title = title
            };
            dialog.InitialFileName = initialName;

            string result = await dialog.ShowAsync(this);
            return Statics.SanitizePath(result);
        }
        public async Task<string> OpenFolderDialog(string title)
        {
            string outputDir = null;

            //Request output directory and UI
            await Dispatcher.UIThread.InvokeAsync(async () =>
            {
                outputDir = null;

                OpenFolderDialog dialog = new OpenFolderDialog()
                {
                    Title = title
                };

                if (!string.IsNullOrEmpty(_lastAnimationDirectory))
                    dialog.Directory = _lastAnimationDirectory;

                outputDir = await dialog.ShowAsync(this);
                outputDir = Statics.SanitizePath(outputDir);
            });

            if (string.IsNullOrEmpty(outputDir))
                return outputDir;
            else
                return Path.GetFullPath(outputDir);
        }

        public async Task<string> OpenFileDialog(string title, string fileName, string fileExtension)
        {
            OpenFileDialog dialog = new OpenFileDialog()
            {
                Title = title,
                AllowMultiple = false,
                Filters = new List<FileDialogFilter>()
                {
                    new FileDialogFilter()
                    {
                        Name = fileName,
                        Extensions = new List<string>()
                        {
                            fileExtension
                        }
                    }
                }
            };
            string[] results = await dialog.ShowAsync(this);

            if (results.Length == 0)
                return null;
            return Statics.SanitizePath(results[0]);
        }


        //Buttons Tabs
        public void ScrollRight()
        {
            TabScrollIndex = Math.Min(Projects.Count - 1, TabScrollIndex + 1);
            RaisePropertyChanged(TabScrollIndexProperty, -1, TabScrollIndex);
            RaisePropertyChanged(CanTabScrollLeftProperty, !CanTabScrollLeft, CanTabScrollLeft);
            RaisePropertyChanged(CanTabScrollRightProperty, !CanTabScrollLeft, CanTabScrollRight);

            if(TabScrollIndex < Projects.Count && TabScrollIndex >= 0)
                SwitchProject(Projects[TabScrollIndex]);
        }
        public void ScrollLeft()
        {
            TabScrollIndex = Math.Max(0, TabScrollIndex - 1);
            RaisePropertyChanged(TabScrollIndexProperty, -1, TabScrollIndex);
            RaisePropertyChanged(CanTabScrollLeftProperty, !CanTabScrollLeft, CanTabScrollLeft);
            RaisePropertyChanged(CanTabScrollRightProperty, !CanTabScrollLeft, CanTabScrollRight);

            if (TabScrollIndex < Projects.Count && TabScrollIndex >= 0)
                SwitchProject(Projects[TabScrollIndex]);
        }

        //UI Properties
        public void RefreshCurrentProject()
        {
            Dispatcher.UIThread.InvokeAsync(() =>
            {
                RaisePropertyChanged(CurrentProjectProperty, null, CurrentProject);
                UpdateOutputNamePreview();
                UpdatePresentationState();
            });
        }

        /// <summary>
        /// Shows example file names for the animation format and still output template, with problems flagged
        /// </summary>
        private void UpdateOutputNamePreview()
        {
            if (_outputNamePreview == null)
                return;
            OpenBlenderProject proj = CurrentProject;
            if (proj == null)
            {
                _outputNamePreview.Text = "";
                return;
            }
            try
            {
                RenderManagerSettings settings = GetSettingsFromUI(proj);
                DateTime now = DateTime.Now;
                string animFormat = _inputAnimationFileFormat?.Text ?? proj.AnimationFileFormat;
                string animation;
                if (string.IsNullOrEmpty(animFormat) || !animFormat.Contains("#"))
                    animation = "Animation: add # for the frame number";
                else if (!OutputNaming.TryValidateTemplate(animFormat, out string animError))
                    animation = "Animation: " + animError;
                else
                    animation = $"Frame {proj.FrameStart} → {OutputNaming.FormatOutputFileName(animFormat, BuildOutputContext(proj, settings, proj.FrameStart, now))}";

                string still;
                string template = _inputOutputTemplate?.Text ?? proj.OutputTemplate;
                if (!string.IsNullOrWhiteSpace(template) && !OutputNaming.TryValidateTemplate(template, out string stillError))
                    still = "Still: " + stillError;
                else
                    still = "Still → " + GetDefaultSaveFileName(proj);

                _outputNamePreview.Text = animation + Environment.NewLine + still;
            }
            catch
            {
                _outputNamePreview.Text = "";
            }
        }

        //Util
        private QueueItem GetProjectQueueItem(OpenBlenderProject proj)
        {
            lock (Queue)
            {
                return Queue.FirstOrDefault(x => x.Project == proj);
            }
        }
        private RenderManagerSettings GetSettingsFromUI(OpenBlenderProject proj = null)
        {
            proj = proj ?? CurrentProject;
            SyncSceneCameraFromInputs(proj);

            int outputWidth = GetScaledRenderDimension(proj.RenderWidth, proj.RenderScale);
            int outputHeight = GetScaledRenderDimension(proj.RenderHeight, proj.RenderScale);
            RenderManagerSettings settings = new RenderManagerSettings()
            {
                Frame = proj.FrameStart,
                Scene = proj.Scene,
                Camera = proj.Camera,
                Strategy = (RenderStrategy)_selectStrategy.SelectedItem,
                Order = (TaskOrder)_selectOrder?.SelectedItem,
                OutputHeight = outputHeight,
                OutputWidth = outputWidth,
                ChunkHeight = ((decimal)proj.ChunkSize / outputHeight),
                ChunkWidth = ((decimal)proj.ChunkSize / outputWidth),
                Samples = proj.Samples,
                Engine = proj.Engine,
                RenderFormat = proj.RenderFormat,
                FPS = (proj.UseFPS) ? proj.FPS : 0,
                Denoiser = (proj.Denoiser == "Inherit") ? "" : proj.Denoiser ?? "",
                BlenderUpdateBugWorkaround = proj.UseWorkaround,
                UseAutoPerformance = UseAutomaticPerformance
            };
            Console.WriteLine($"Render settings payload scene='{settings.Scene}', camera='{settings.Camera}'");
            return settings;
        }

        //Notification preferences (persisted immediately to BlendFarmSettings).
        public bool NotificationsEnabled
        {
            get => BlendFarmSettings.Instance.NotificationsEnabled;
            set { BlendFarmSettings.Instance.NotificationsEnabled = value; BlendFarmSettings.Instance.TrySave(); }
        }
        public bool WebhookEnabled
        {
            get => BlendFarmSettings.Instance.WebhookEnabled;
            set { BlendFarmSettings.Instance.WebhookEnabled = value; BlendFarmSettings.Instance.TrySave(); }
        }
        //Updated on every keystroke; persisted when the box loses focus (and on close), not per keystroke
        public string WebhookUrl
        {
            get => BlendFarmSettings.Instance.WebhookUrl;
            set { BlendFarmSettings.Instance.WebhookUrl = value ?? ""; }
        }
        public void WebhookUrlLostFocus(object sender, RoutedEventArgs args)
        {
            BlendFarmSettings.Instance.TrySave();
        }

        //Single funnel for render-completion notifications (toast + optional webhook).
        public void NotifyRenderCompleted(RenderCompletionInfo info)
        {
            if (info == null)
                return;

            RecordRenderForPreviewFeatures(info);
            if (info.Success && !string.IsNullOrEmpty(info.OutputDirectory))
                Dispatcher.UIThread.Post(() => RememberOutputFolder(Projects.FirstOrDefault(p => p.BlendFile == info.BlendFile), info.OutputDirectory));
            BlendFarmSettings settings = BlendFarmSettings.Instance;
            if (settings.NotificationsEnabled)
                ShowToast(info);
            DesktopNotifyRenderCompleted(info);
            if (settings.WebhookEnabled && !string.IsNullOrWhiteSpace(settings.WebhookUrl))
                _ = WebhookNotifier.PostAsync(settings.WebhookUrl, info); //fire-and-forget; never throws
        }

        private RenderCompletionInfo BuildCompletionInfo(OpenBlenderProject proj, RenderManagerSettings settings, bool success, bool isAnimation, TimeSpan elapsed, string error)
        {
            int connectedNodes = Manager?.Nodes?.Count(x => x.Connected) ?? 0;
            return new RenderCompletionInfo()
            {
                SceneName = QueueItem.SceneLabel(settings, proj),
                BlendFile = proj?.BlendFile,
                Success = success,
                IsAnimation = isAnimation,
                //A still is a single frame: the one that was rendered, not the project's animation range
                FrameStart = isAnimation ? proj?.FrameStart ?? 0 : settings?.Frame ?? proj?.FrameStart ?? 0,
                FrameEnd = isAnimation ? proj?.FrameEnd ?? 0 : settings?.Frame ?? proj?.FrameStart ?? 0,
                FrameCount = isAnimation ? Math.Max(1, (proj?.FrameEnd ?? 0) - (proj?.FrameStart ?? 0) + 1) : 1,
                Elapsed = elapsed,
                NodeCount = connectedNodes,
                Width = settings?.OutputWidth ?? 0,
                Height = settings?.OutputHeight ?? 0,
                Samples = settings?.Samples ?? 0,
                EngineOrError = success ? (settings?.Engine.ToString() ?? "") : error
            };
        }

        private void HideToast()
        {
            _toastTimer?.Stop();
            if (_toastOverlay != null)
                _toastOverlay.IsVisible = false;
        }

        private void ShowToast(RenderCompletionInfo info)
        {
            Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (_toastOverlay == null)
                    return;

                _toastIcon.Text = info.Success ? "✓" : "✗";
                _toastIcon.Foreground = info.Success
                    ? Statics.ThemeBrush("BlendFarmSuccessBrush", "#12C979")
                    : Statics.ThemeBrush("BlendFarmDangerBorderBrush", "#EF4444");
                _toastTitle.Text = info.Success ? "Render complete" : "Render failed";
                _toastBody.Text = info.Success
                    ? $"{info.SceneName} · {FormatDuration(info.Elapsed)} · {info.NodeCount} node(s)"
                    : $"{info.SceneName} · {info.EngineOrError}";
                _toastFolder = info.OutputDirectory;
                if (_toastOpenFolder != null)
                    _toastOpenFolder.IsVisible = info.Success && !string.IsNullOrEmpty(_toastFolder) && Directory.Exists(_toastFolder);
                _toastOverlay.IsVisible = true;

                //Restart the dismiss timer so rapid completions don't overlap.
                _toastTimer?.Stop();
                _toastTimer = new DispatcherTimer() { Interval = TimeSpan.FromSeconds(6) };
                _toastTimer.Tick += (s, e) =>
                {
                    _toastOverlay.IsVisible = false;
                    _toastTimer.Stop();
                };
                _toastTimer.Start();
            });
        }

        //Builds the token context used by output-filename templates.
        private OutputNameContext BuildOutputContext(OpenBlenderProject proj, RenderManagerSettings settings, int frame, DateTime timestamp)
        {
            return new OutputNameContext()
            {
                Scene = string.IsNullOrEmpty(settings.Scene) ? proj.Name : settings.Scene,
                Camera = settings.Camera,
                Engine = settings.Engine.ToString(),
                Format = settings.RenderFormat,
                Samples = settings.Samples,
                Width = settings.OutputWidth,
                Height = settings.OutputHeight,
                Frame = frame,
                StartFrame = proj.FrameStart,
                EndFrame = proj.FrameEnd,
                Timestamp = timestamp
            };
        }

        private void SyncSceneCameraFromInputs(OpenBlenderProject proj)
        {
            if (proj == null || proj != CurrentProject)
                return;
            if (!Dispatcher.UIThread.CheckAccess())
                return;

            string scene = _sceneComboBox?.SelectedItem?.ToString();
            string camera = _cameraComboBox?.SelectedItem?.ToString();

            if (scene != null)
                proj.Scene = scene;
            if (camera != null)
                proj.Camera = camera;
        }

        private static int GetScaledRenderDimension(int dimension, int scale)
        {
            if (dimension <= 0)
                dimension = 1;
            if (scale <= 0)
                scale = 100;

            return Math.Max(1, (int)Math.Round(dimension * (scale / 100.0)));
        }

        private void RenderOnFileChange(BlendFarmManager manager)
        {
            bool cancelActive;
            lock (_liveRenderLock)
            {
                _liveRenderRequested = true;
                if (!_liveRenderLoopRunning)
                {
                    _liveRenderLoopRunning = true;
                    _ = Task.Run(LiveRenderLoop);
                    return;
                }
                //A live render is running on the old file: cancel it, the loop restarts with the new one
                cancelActive = _liveRenderActive;
            }
            if (cancelActive)
                _ = CancelRender();
        }

        //Renders until no file change is pending. Changes arriving mid-render are queued, not dropped.
        private async Task LiveRenderLoop()
        {
            while (true)
            {
                lock (_liveRenderLock)
                {
                    if (!_liveRenderRequested || !IsLiveChanging)
                    {
                        _liveRenderRequested = false;
                        _liveRenderLoopRunning = false;
                        return;
                    }
                    _liveRenderRequested = false;
                }

                try
                {
                    //Let a running (manual or cancelled) render unwind first
                    while (IsRendering)
                        await Task.Delay(250);

                    await SyncAll();
                    _liveRenderActive = true;
                    bool started;
                    try
                    {
                        started = await TryRender(true, true);
                    }
                    finally
                    {
                        _liveRenderActive = false;
                    }
                    //Something else claimed the nodes in the meantime, try again once it's done
                    if (!started)
                        lock (_liveRenderLock)
                            _liveRenderRequested = true;
                }
                catch (Exception ex)
                {
                    await Dispatcher.UIThread.InvokeAsync(() => AddActivityLog($"Live render failed: {ex.Message}", ActivityLogType.Error));
                }
            }
        }



        //Events
        public void ProjectTabChanged(object sender, SelectionChangedEventArgs args)
        {
            if(!_closingProject && args.AddedItems.Count == 1 && Projects.Contains(args.AddedItems[0]))
            {
                SwitchProject(args.AddedItems[0] as OpenBlenderProject);
            }
        }


    }

    public class RenderWindowOptions
    {
        public bool WithAssetSync { get; set; }
        public bool ConnectLocal { get; set; } = true;
        public bool ImportSettings { get; set; } = true;
    }

    public enum ActivityLogType
    {
        Info,
        Success,
        Warning,
        Error
    }

    public class RenderActivityLogEntry
    {
        public string Time { get; }
        public string Message { get; }
        public ActivityLogType LogType { get; }
        public string Icon { get; }

        public RenderActivityLogEntry(string message, ActivityLogType logType = ActivityLogType.Info)
        {
            Time = DateTime.Now.ToString("HH:mm:ss", CultureInfo.InvariantCulture);
            Message = message;
            LogType = logType;
            Icon = logType switch
            {
                ActivityLogType.Success => "\u2713",
                ActivityLogType.Warning => "\u26A0",
                ActivityLogType.Error => "\u2717",
                _ => "\u2139"
            };
        }
    }
}
