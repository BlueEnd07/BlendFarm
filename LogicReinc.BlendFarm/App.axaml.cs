using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using LogicReinc.BlendFarm.Windows;

namespace LogicReinc.BlendFarm
{
    public class App : Application
    {
        public override void Initialize()
        {
            AvaloniaXamlLoader.Load(this);
        }

        public override void OnFrameworkInitializationCompleted()
        {
            if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
            {
                desktop.MainWindow = new ProjectWindow();
                Agent.AgentHost.Start();
                desktop.Exit += (_, __) => Agent.AgentHost.Stop();
            }

            base.OnFrameworkInitializationCompleted();
        }
    }
}
