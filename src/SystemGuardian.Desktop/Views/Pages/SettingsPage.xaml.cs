using System.Windows.Controls;
using SystemGuardian.Desktop.ViewModels;

namespace SystemGuardian.Desktop.Views.Pages;

public partial class SettingsPage : Page
{
    public SettingsPage(SettingsViewModel viewModel)
    {
        DataContext = viewModel;
        InitializeComponent();
    }
}
