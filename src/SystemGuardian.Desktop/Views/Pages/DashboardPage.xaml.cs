using System.Windows.Controls;
using SystemGuardian.Desktop.ViewModels;

namespace SystemGuardian.Desktop.Views.Pages;

public partial class DashboardPage : Page
{
    public DashboardPage(DashboardViewModel viewModel)
    {
        DataContext = viewModel;
        InitializeComponent();
    }
}
