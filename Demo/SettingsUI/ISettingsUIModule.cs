using System;
using Jab;

namespace SettingsUI;

[ServiceProviderModule]
[Transient<SettingsView>]
[Transient<Func<SettingsViewModel>>(Factory = nameof(CreateSettingsViewModel))]
public partial interface ISettingsUIModule
{
    public static partial Func<SettingsViewModel> CreateSettingsViewModel();
}
