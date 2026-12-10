using System.Windows.Controls;
using SystemGuardian.Desktop.ViewModels;

namespace SystemGuardian.Desktop.Views.Pages;

public partial class DiagnosticsPage : Page
{
    public DiagnosticsPage(DiagnosticsViewModel viewModel)
    {
        DataContext = viewModel;
        InitializeComponent();
    }
}
