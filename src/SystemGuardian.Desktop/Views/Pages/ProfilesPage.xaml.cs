using System.Windows.Controls;
using SystemGuardian.Desktop.ViewModels;

namespace SystemGuardian.Desktop.Views.Pages;

public partial class ProfilesPage : Page
{
    public ProfilesPage(ProfilesViewModel viewModel)
    {
        DataContext = viewModel;
        InitializeComponent();
    }
}
