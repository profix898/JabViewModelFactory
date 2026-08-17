using System;
using AvaloniaDemo.Services;
using AvaloniaDemo.ViewModels;
using AvaloniaDemo.Views;
using Jab;
using SettingsUI;

namespace AvaloniaDemo;

[ServiceProvider]
[Singleton<ApiClient>]
[Singleton<ILogger, ConsoleLogger>]
[Transient<MainView>]
[Transient<Func<MainViewModel>>(Factory = nameof(CreateMainViewModel))]
[Transient<DetailView>]
[Transient<Func<Guid, DetailViewModel>>(Factory = nameof(CreateDetailViewModel))]
[Import(typeof(ISettingsUIModule))]
public partial class AppContainer
{
    public static partial Func<MainViewModel> CreateMainViewModel(ApiClient d0, ILogger d1);

    public static partial Func<Guid, DetailViewModel> CreateDetailViewModel(ApiClient d0, ILogger d1);
}
