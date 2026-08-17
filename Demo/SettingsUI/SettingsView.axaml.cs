using System;
using Avalonia.Controls;

namespace SettingsUI;

public partial class SettingsView : UserControl
{
    public SettingsView(Func<SettingsViewModel> viewModelFactory)
    {
        InitializeComponent();

        DataContext = viewModelFactory();
    }
}
