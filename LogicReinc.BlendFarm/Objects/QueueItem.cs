using Avalonia.Threading;
using LogicReinc.BlendFarm.Client;
using LogicReinc.BlendFarm.Client.ImageTypes;
using LogicReinc.BlendFarm.Client.Tasks;
using LogicReinc.BlendFarm.Shared;
using LogicReinc.BlendFarm.Windows;
using SkiaSharp;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace LogicReinc.BlendFarm.Objects
{
    public partial class QueueItem : INotifyPropertyChanged
    {
        private RenderWindow _owner = null;

        /// <summary>Short id that identifies this item (used by agents to refer to a job)</summary>
        public string ID { get; set; } = Guid.NewGuid().ToString("N").Substring(0, 8);
        public OpenBlenderProject Project { get; set; }
        /// <summary>File the last still render was saved to (null for animations or when not saved)</summary>
        public string OutputPath { get; set; }
        public RenderManagerSettings Settings { get; set; }
        public int Frames { get; set; } = 1;
        public string FrameFormat { get; set; } = "#.png";
        public string SaveTo { get; set; }

        public RenderTask Task { get; set; }

        public string State => (!string.IsNullOrEmpty(Exception)) ? Exception : (Cancelled ? "Cancelled" : (Completed ? "Completed" : (Task != null ? $"Rendering {Task.Progress * 100: 0.##}%" : "Queued")));

        public string Exception { get; set; }

        public bool Cancelled { get; set; }

        public bool IsRendering => _executing;
        public bool IsCancelable => IsRendering && !Cancelled;
        public bool IsDeletable => !IsRendering;
        public bool IsQueued => !_executing && !Cancelled && !Completed && Task == null;


        public string Name => Project?.Name;
        public bool IsAnimation => Animation || FrameNumbers != null || Frames > 1;
        public string RenderKind => IsAnimation ? "Animation" : "Image";
        public string FrameRangeDisplay => FrameNumbers != null ? string.Join(", ", FrameNumbers.Take(12)) + (FrameNumbers.Length > 12 ? " ..." : "") : (IsAnimation ? $"{Settings.Frame} - {Settings.Frame + Frames - 1}" : Settings.Frame.ToString());
        public string ResolutionDisplay => $"{Settings.OutputWidth} x {Settings.OutputHeight}";
        public string SceneDisplay => string.IsNullOrWhiteSpace(Settings.Scene) ? "Default" : Settings.Scene;
        public string CameraDisplay => string.IsNullOrWhiteSpace(Settings.Camera) ? "Default" : Settings.Camera;
        public string SaveToDisplay => CompactPath(SaveTo);
        public string SettingsSummary => $"{RenderKind} | {ResolutionDisplay} | Scene: {SceneDisplay} | Camera: {CameraDisplay} | Frame: {FrameRangeDisplay} | Output: {Settings.RenderFormat}";
        public bool Active => !Cancelled && !Completed;
        public double Progress => Task?.Progress ?? 0.0;
        public double ProgressPercentage => Task?.Progress * 100 ?? 0.0;
        public bool Completed => FinishedAllFrames;

        public bool FinishedAllFrames { get; set; }

        private readonly object _lastImageLock = new object();
        private SKBitmap _lastImage = null;
        /// <summary>
        /// Last rendered image, owned by this item; setting it disposes the previous one
        /// </summary>
        public SKBitmap LastImage
        {
            get
            {
                lock (_lastImageLock)
                    return _lastImage;
            }
            set
            {
                SKBitmap old;
                lock (_lastImageLock)
                {
                    old = _lastImage;
                    _lastImage = value;
                    if (old != null && !ReferenceEquals(old, value))
                        old.Dispose();
                }
            }
        }

        //Captured once per run so every frame shares the same {date}/{time} tokens.
        private DateTime _runTimestamp = DateTime.Now;

        public QueueItem(RenderWindow owner, OpenBlenderProject proj, RenderManagerSettings settings, string saveTo = null, int frames = 1)
        {
            _owner = owner;
            Frames = frames;
            Project = proj;
            Settings = settings;
            SaveTo = saveTo;
            ResolutionScale = proj?.RenderScale ?? 100;
            SkipExistingFrames = proj?.SkipExistingFrames;
        }

        /// <summary>
        /// The scene a render is for: the settings' scene, else the project's selected scene, else its first scene,
        /// and only as a last resort the project's name.
        /// </summary>
        public static string SceneLabel(RenderManagerSettings settings, OpenBlenderProject project)
        {
            if (!string.IsNullOrWhiteSpace(settings?.Scene)) return settings.Scene;
            if (!string.IsNullOrWhiteSpace(project?.Scene)) return project.Scene;
            string first = project?.ScenesAvailable?.FirstOrDefault(scene => !string.IsNullOrWhiteSpace(scene));
            return !string.IsNullOrWhiteSpace(first) ? first : project?.Name;
        }

        private static string CompactPath(string path)
        {
            if (string.IsNullOrWhiteSpace(path))
                return "--";

            try
            {
                string trimmed = path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                string leaf = Path.GetFileName(trimmed);
                string parent = Path.GetFileName(Path.GetDirectoryName(trimmed));

                if (!string.IsNullOrWhiteSpace(parent) && !string.IsNullOrWhiteSpace(leaf))
                    return $"{parent}\\{leaf}";
                if (!string.IsNullOrWhiteSpace(leaf))
                    return leaf;
            }
            catch
            {
            }

            return path.Length > 42 ? $"...{path.Substring(path.Length - 39)}" : path;
        }

        public QueueItemDTO ToDTO()
        {
            return new QueueItemDTO()
            {
                BlendFile = Project?.BlendFile,
                Settings = Settings,
                Frames = Frames,
                FrameFormat = FrameFormat,
                SaveTo = SaveTo,
                Animation = IsAnimation,
                FrameNumbers = FrameNumbers,
                FrameStep = FrameStep,
                FrameList = FrameList,
                ResolutionScale = ResolutionScale,
                EncodeMp4 = EncodeMp4,
                EncodingFPS = EncodingFPS,
                SkipExistingFrames = SkipExistingFrames,
                OutputTimestamp = OutputTimestamp,
                OutputFrameStart = OutputFrameStart,
                OutputFrameEnd = OutputFrameEnd,
                UseNetworkedPath = Project?.UseNetworkedPath ?? false,
                NetworkPathWindows = Project?.NetworkPathWindows,
                NetworkPathLinux = Project?.NetworkPathLinux,
                NetworkPathMacOS = Project?.NetworkPathMacOS
            };
        }

        public static QueueItem FromDTO(RenderWindow owner, OpenBlenderProject proj, QueueItemDTO dto)
        {
            //Deep-copy the settings so a loaded/duplicated item never shares an instance.
            RenderManagerSettings settings = dto.Settings;
            try
            {
                settings = JsonSerializer.Deserialize<RenderManagerSettings>(JsonSerializer.Serialize(dto.Settings));
            }
            catch
            {
                settings = dto.Settings;
            }

            return new QueueItem(owner, proj, settings, dto.SaveTo, Math.Max(1, dto.Frames))
            {
                Animation = dto.Animation,
                FrameNumbers = dto.FrameNumbers?.ToArray(),
                FrameStep = dto.FrameStep,
                FrameList = dto.FrameList,
                ResolutionScale = dto.ResolutionScale,
                EncodeMp4 = dto.EncodeMp4,
                EncodingFPS = dto.EncodingFPS,
                SkipExistingFrames = dto.SkipExistingFrames,
                OutputTimestamp = dto.OutputTimestamp,
                OutputFrameStart = dto.OutputFrameStart,
                OutputFrameEnd = dto.OutputFrameEnd,
                FrameFormat = string.IsNullOrEmpty(dto.FrameFormat) ? "#.png" : dto.FrameFormat
            };
        }

        public event PropertyChangedEventHandler PropertyChanged;

        public async Task UpdateValues(RenderWindow window, BlendFarmManager manager, RenderManagerSettings settings)
        {
            Settings = settings;

            if (Task.Consumed && !Completed)
            {
                await Task.Cancel();
                await Execute(window, manager);
            }
        }

        //Builds the token context for output-filename templates from this item's settings.
        private OutputNameContext BuildContext(int frame, int startFrame, int endFrame)
        {
            return new OutputNameContext()
            {
                Scene = SceneLabel(Settings, Project),
                Camera = Settings.Camera,
                Engine = Settings.Engine.ToString(),
                Format = Settings.RenderFormat,
                Samples = Settings.Samples,
                Width = Settings.OutputWidth,
                Height = Settings.OutputHeight,
                Frame = frame,
                StartFrame = OutputFrameStart ?? startFrame,
                EndFrame = OutputFrameEnd ?? endFrame,
                Timestamp = _runTimestamp
            };
        }

        private RenderCompletionInfo BuildCompletionInfo(bool success, TimeSpan elapsed, string error, BlendFarmManager manager)
        {
            int endFrame = IsAnimation ? GetFrameNumbers().Last() : Settings.Frame;
            //A resumed item reports the total time of all its runs, not just the last one
            elapsed += PriorRunTime;
            return new RenderCompletionInfo()
            {
                SceneName = SceneLabel(Settings, Project),
                BlendFile = Project?.BlendFile,
                Success = success,
                IsAnimation = IsAnimation,
                FrameStart = Settings?.Frame ?? 0,
                FrameEnd = endFrame,
                FrameCount = Math.Max(1, Frames),
                Elapsed = elapsed,
                NodeCount = manager?.Nodes?.Count(x => x.Connected) ?? 0,
                Width = Settings?.OutputWidth ?? 0,
                Height = Settings?.OutputHeight ?? 0,
                Samples = Settings?.Samples ?? 0,
                EngineOrError = success ? (Settings?.Engine.ToString() ?? "") : error,
                OutputDirectory = string.IsNullOrEmpty(SaveTo) ? null : (Directory.Exists(SaveTo) ? SaveTo : Path.GetDirectoryName(SaveTo))
            };
        }

        public async Task Execute(RenderWindow window, BlendFarmManager manager)
        {
            _executing = true;
            RefreshInfo();
            _runTimestamp = OutputTimestamp ?? DateTime.Now;
            OutputTimestamp = _runTimestamp;
            Stopwatch queueWatch = Stopwatch.StartNew();
            int savedFrames = 0;
            BeginRun(queueWatch);
            try
            {
                OutputFrameStart ??= Settings.Frame;
                OutputFrameEnd ??= IsAnimation ? GetFrameNumbers().Last() : Settings.Frame;
                if (!IsAnimation)
                {
                    //Normal Render
                    //Coalesced tile previews, pixels are copied off the UI thread
                    ResultPreview preview = new ResultPreview((bitmap) =>
                    {
                        //Apply image to canvas
                        Project.LastImage = bitmap;
                        window.RefreshCurrentProject();
                        RefreshInfo();
                    });
                    Task = manager.GetImageTask(Project.BlendFile, Settings, preview.OnResultUpdated);
                    Task.OnProgress += (t, p) =>
                    {
                        if (p >= 1)
                            FinishedAllFrames = true;
                        RefreshInfo();
                    };

                    Project.SetRenderTask(Task);
                    RefreshInfo();
                    window.RefreshCurrentProject();

                    Task.FileID = manager.UpdateFileVersion(Project.BlendFile, Project.UseNetworkedPath);

                    if (!Project.UseNetworkedPath)
                        await manager.Sync(Project.BlendFile, window.UseSyncCompression);
                    else
                        await manager.Sync(Project.BlendFile, Project.NetworkPathWindows, Project.NetworkPathLinux, Project.NetworkPathMacOS);
                    await System.Threading.Tasks.Task.Delay(500);

                    if (Cancelled) { await Task.Cancel(); StoppedEarly(window); return; }

                    bool rendered = await Task.Render();
                    IImageTask imageTask = Task as IImageTask;
                    SKBitmap final = imageTask?.FinalImage;
                    if (!rendered || Task.Cancelled || final == null)
                    {
                        //Cancelled or produced nothing, don't save or report it as completed
                        StoppedEarly(window);
                        return;
                    }
                    await System.Threading.Tasks.Task.Delay(500);
                    //Take over the final image, the task doesn't dispose it
                    LastImage = final;
                    FinishedAllFrames = true;

                    string savedPath = null;
                    if (!string.IsNullOrEmpty(SaveTo))
                    {
                        //If SaveTo points at a directory, expand the project's output template into a filename.
                        string target = SaveTo;
                        if (Directory.Exists(SaveTo))
                        {
                            string template = string.IsNullOrEmpty(Project?.OutputTemplate) ? "#" : Project.OutputTemplate;
                            string name = OutputNaming.FormatOutputFileName(template, BuildContext(Settings.Frame, Settings.Frame, Settings.Frame));
                            if (!OutputNaming.HasImageExtension(name))
                                name = name + "." + (ImageFormats.GetExtension(Settings.RenderFormat) ?? "png");
                            target = Path.Combine(SaveTo, name);
                        }
                        Statics.SaveImage(final, target, imageTask.FinalImageData);
                        savedPath = target;
                        OutputPath = target;
                    }

                    //Apply final to canvas, copied here off the UI thread
                    Avalonia.Media.Imaging.Bitmap finalPreview = final.ToAvaloniaBitmap(Task.ResultLock);
                    Dispatcher.UIThread.InvokeAsync(() =>
                    {
                        preview.Close();
                        Project.LastImage = finalPreview;

                        Project.SetRenderTask(null);
                        RefreshInfo();
                    });
                    window.RefreshCurrentProject();
                    queueWatch.Stop();
                    RenderCompletionInfo stillInfo = BuildCompletionInfo(true, queueWatch.Elapsed, null, manager);
                    stillInfo.OutputPath = savedPath;
                    _owner.NotifyRenderCompleted(stillInfo);
                    savedFrames = 1;
                }
                else
                {
                    //Animation
                    if (string.IsNullOrEmpty(FrameFormat))
                        throw new ArgumentException("Missing frameformat for animation");

                    //Normal Render
                    int[] selectedFrames = GetFrameNumbers();
                    int endFrame = selectedFrames.Last();
                    Directory.CreateDirectory(SaveTo);
                    //Resume: leave out frames that already have an output file
                    List<int> skipFrames = (SkipExistingFrames ?? Project?.SkipExistingFrames ?? false)
                        ? selectedFrames.Where(frame => File.Exists(Path.Combine(SaveTo, OutputNaming.FormatOutputFileName(FrameFormat, BuildContext(frame, Settings.Frame, endFrame))))).ToList()
                        : new List<int>();
                    SetRunFrames(selectedFrames, skipFrames.Count);
                    if (skipFrames.Count == selectedFrames.Length)
                    {
                        FinishedAllFrames = true;
                        queueWatch.Stop();
                        if (EncodeMp4)
                            await _owner.EncodeAnimationAsync(Project, FrameFormat, SaveTo, selectedFrames.Select(frame => Path.Combine(SaveTo,
                                OutputNaming.FormatOutputFileName(FrameFormat, BuildContext(frame, Settings.Frame, endFrame)))).ToArray(), EncodingFPS);
                        return;
                    }
                    Task = manager.GetAnimationTask(Project.BlendFile, Settings.Frame, endFrame, Settings, (task, frame) =>
                    {

                        string fileName = OutputNaming.FormatOutputFileName(FrameFormat, BuildContext(task.Frame, Settings.Frame, endFrame));
                        string filePath = Path.Combine(SaveTo, fileName);

                        try
                        {
                            File.WriteAllBytes(filePath, frame.Image);
                        }
                        catch (Exception ex)
                        {
                            //Throw so the frame is retried instead of silently lost
                            Dispatcher.UIThread.Post(() => _owner.AddActivityLog($"Queue frame {task.Frame} failed to save: {ex.Message}", ActivityLogType.Error));
                            throw;
                        }

                        Interlocked.Increment(ref savedFrames);
                        FrameDone(task.Frame);
                        try
                        {
                            SKBitmap image = ImageConverter.Convert(frame.Image, task.Parent.Settings.RenderFormat);
                            if (image != null)
                            {
                                Avalonia.Media.Imaging.Bitmap preview;
                                try
                                {
                                    preview = image.ToAvaloniaBitmap();
                                }
                                catch
                                {
                                    image.Dispose();
                                    throw;
                                }
                                Dispatcher.UIThread.Post(() => Project.LastImage = preview);
                                //Keep the decoded frame (the previous one is disposed by the setter)
                                LastImage = image;
                            }
                            else
                                Dispatcher.UIThread.Post(() => Project.LastImage = Statics.NoPreviewImage);
                        }
                        catch (Exception ex)
                        {
                            //The frame is already saved, a failed preview must not fail (and retry) it
                            Console.WriteLine($"Failed to preview queue frame {task.Frame}: {ex.Message}");
                        }

                        //Remove bytes
                        frame.Image = null;

                        RefreshInfo();
                        window.RefreshCurrentProject();
                    }, skipFrames);
                    ((AnimationTask)Task).SelectedFrames = selectedFrames;
                    Task.OnProgress += (t, p) =>
                    {
                        if (p >= 1)
                            FinishedAllFrames = true;
                        RefreshInfo();
                    };
                    Project.SetRenderTask(Task);
                    RefreshInfo();

                    Task.FileID = manager.UpdateFileVersion(Project.BlendFile, Project.UseNetworkedPath);
                    
                    if(!Project.UseNetworkedPath)
                        await manager.Sync(Project.BlendFile, window.UseSyncCompression);
                    else
                        await manager.Sync(Project.BlendFile, Project.NetworkPathWindows, Project.NetworkPathLinux, Project.NetworkPathMacOS);

                    await System.Threading.Tasks.Task.Delay(500);

                    if (Cancelled) { await Task.Cancel(); StoppedEarly(window); return; }

                    bool renderedAnim = await Task.Render();
                    //await Task.RenderAnimation(Settings.Frame, Settings.Frame + Frames);
                    if (!renderedAnim || Task.Cancelled)
                    {
                        StoppedEarly(window);
                        return;
                    }

                    FinishedAllFrames = true;
                    Project.SetRenderTask(null);
                    RefreshInfo();
                    window.RefreshCurrentProject();
                    queueWatch.Stop();
                    _owner.NotifyRenderCompleted(BuildCompletionInfo(true, queueWatch.Elapsed, null, manager));
                    if (EncodeMp4)
                        await _owner.EncodeAnimationAsync(Project, FrameFormat, SaveTo, selectedFrames.Select(frame => Path.Combine(SaveTo, OutputNaming.FormatOutputFileName(FrameFormat, BuildContext(frame, Settings.Frame, endFrame)))).ToArray(), EncodingFPS);
                }
            }
            catch (Exception ex)
            {
                FinishedAllFrames = false;
                if (Cancelled || (Task?.Cancelled ?? false)) { StoppedEarly(window); return; }
                if (Task is AnimationTask animation)
                {
                    animation.FinishFailedFrameReport(Cancelled || animation.Cancelled);
                    _owner.ShowQueueAnimationFailures(this);
                }
                if (Task != null && !Task.Consumed)
                    Task.Cancel();
                Exception = ex.Message;
                Cancelled = true;
                Project.SetRenderTask(null);
                RefreshInfo();
                window.RefreshCurrentProject();
                queueWatch.Stop();
                _owner.NotifyRenderCompleted(BuildCompletionInfo(false, queueWatch.Elapsed, ex.Message, manager));
            }
            finally
            {
                if (savedFrames > 0) _owner.RecordQueueTiming(savedFrames, queueWatch.Elapsed);
                EndRun(queueWatch.Elapsed);
                _executing = false;
                Project.SetRenderTask(null);
                ApplyPendingRequeue();
                RefreshInfo();
            }
        }

        private void StoppedEarly(RenderWindow window)
        {
            Cancelled = true;
            Project.SetRenderTask(null);
            RefreshInfo();
            window?.RefreshCurrentProject();
        }

        public void RefreshInfo()
        {
            Dispatcher.UIThread.InvokeAsync(() =>
            {
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(State)));
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Active)));
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Progress)));
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ProgressPercentage)));
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Completed)));
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsRendering)));
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsQueued)));
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Cancelled)));
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsDeletable)));
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsCancelable)));
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(SettingsSummary)));
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsFailed)));
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(CanRequeue)));
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(FailedFramesSummary)));
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(HasFailedFrames)));
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(SaveToDisplay)));
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(RenderKind)));
            });
        }


        public async Task CancelQueueItem()
        {
            Cancelled = true;
            if (Task != null)
                await Task.Cancel();

            RefreshInfo();
        }
        public async Task OpenQueueItem()
        {
            try
            {
                if (Completed)
                {
                    Avalonia.Media.Imaging.Bitmap bitmap;
                    //Convert under the lock so a new frame can't dispose the image mid-conversion
                    lock (_lastImageLock)
                    {
                        if (_lastImage == null)
                            return;
                        bitmap = _lastImage.ToAvaloniaBitmap();
                    }
                    BitmapViewer.Show(_owner, Project.BlendFile, bitmap);
                }
            }
            catch (Exception ex)
            {
                string msg = ex.Message;
            }
        }
        public async Task DeleteQueueItem()
        {
            _owner.RemoveQueueItem(this);
        }
    }
}
