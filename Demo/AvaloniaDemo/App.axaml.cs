using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using AvaloniaDemo.Views;
using SettingsUI;

namespace AvaloniaDemo;

public class App : Application
{
    private AppContainer? _services;

    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            _services = new AppContainer();

            var mainView = _services.GetService<MainView>();
            var settingsView = _services.GetService<SettingsView>();
            desktop.MainWindow = new MainWindow { Content = new StackPanel { Children = { mainView, settingsView } } };
        }

        base.OnFrameworkInitializationCompleted();
    }
}
