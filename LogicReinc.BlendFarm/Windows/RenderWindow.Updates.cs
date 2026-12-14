using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Interactivity;
using Avalonia.Threading;
using LogicReinc.BlendFarm.Server;
using System;
using System.Threading.Tasks;

namespace LogicReinc.BlendFarm.Windows
{
    // "Updates" button: installs the latest GitHub release over this folder and restarts.
    // Updating in place keeps the exe path, so Windows Firewall keeps allowing it without admin rights.
    public partial class RenderWindow
    {
        private bool _updateBusy;
        private AppUpdater.UpdateInfo _availableUpdate;

        private static Version AppVersion => AppUpdater.CurrentVersion(typeof(RenderWindow).Assembly);

        private static string Short(Version v) => $"v{v.Major}.{v.Minor}.{Math.Max(0, v.Build)}";

        // Quiet check at startup: only changes the button text and logs a line when there is something new
        private void CheckForUpdatesOnStartup()
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    AppUpdater.UpdateInfo info = await AppUpdater.CheckAsync(AppUpdater.AssetPrefixApp, AppVersion);
                    if (!info.CanInstall)
                        return;
                    await Dispatcher.UIThread.InvokeAsync(() =>
                    {
                        _availableUpdate = info;
                        ShowUpdateAvailable(info);
                        AddActivityLog($"BlendFarm {info.TagName} is available (you have {Short(AppVersion)}). Click \"Update to {info.TagName}\" to install it.");
                    });
                }
                catch { } //Offline or GitHub unreachable: no need to bother anyone
            });
        }

        private void ShowUpdateAvailable(AppUpdater.UpdateInfo info)
        {
            Button button = this.FindControl<Button>("updateButton");
            if (button == null)
                return;
            button.Content = $"Update to {info.TagName}";
            button.Background = this.FindResource("BlendFarmAccentBrush") as Avalonia.Media.IBrush ?? button.Background;
            button.Foreground = this.FindResource("BlendFarmOnAccentBrush") as Avalonia.Media.IBrush ?? button.Foreground;
        }

        private async void CheckForUpdatesClicked(object sender, RoutedEventArgs e)
        {
            if (_updateBusy)
                return;
            _updateBusy = true;
            Button button = sender as Button;
            object oldContent = button?.Content;
            try
            {
                if (button != null) button.Content = "Checking...";
                AppUpdater.UpdateInfo info = await Task.Run(() => AppUpdater.CheckAsync(AppUpdater.AssetPrefixApp, AppVersion));
                if (button != null) button.Content = oldContent;

                if (!info.IsNewer)
                {
                    await MessageWindow.Show(this, "Up to date", $"You have the latest BlendFarm ({Short(AppVersion)}).");
                    return;
                }
                if (!info.CanInstall)
                {
                    await MessageWindow.Show(this, "Update available",
                        $"BlendFarm {info.TagName} is out, but it has no download for {AppUpdater.CurrentRuntimeId()}.\nGet it from {info.ReleaseUrl}");
                    return;
                }
                if (IsRendering || IsQueueing || _liveRenderLoopRunning)
                {
                    await MessageWindow.Show(this, "Rendering", "Finish or stop the current render first, then update.");
                    return;
                }
                bool yes = await YesNoWindow.Show(this, $"Update to {info.TagName}?",
                    $"You have {Short(AppVersion)}. BlendFarm will download {info.TagName}, install it in this folder and restart.\n" +
                    "Your settings, nodes and history are kept. Render nodes on other PCs update separately.");
                if (!yes)
                    return;

                if (button != null) button.Content = "Updating...";
                AddActivityLog($"Updating BlendFarm to {info.TagName}...");
                await Task.Run(() => AppUpdater.InstallAsync(info, log: msg => Dispatcher.UIThread.Post(() => AddActivityLog(msg))));

                //Settings are saved as they change; save once more before the restart to be safe
                BlendFarmSettings.Instance.TrySave();
                AppUpdater.Restart(Program.StartupArgs);
                if (Avalonia.Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime lifetime)
                    lifetime.Shutdown();
                else
                    Environment.Exit(0);
            }
            catch (Exception ex)
            {
                if (button != null) button.Content = oldContent;
                AddActivityLog($"Update failed: {ex.Message}", ActivityLogType.Error);
                await MessageWindow.Show(this, "Update failed", $"{ex.Message}\n\nThe current version is unchanged.");
            }
            finally
            {
                _updateBusy = false;
            }
        }
    }
}
