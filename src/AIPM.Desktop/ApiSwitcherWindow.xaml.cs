using System.Windows;
using AIPM.Desktop.ViewModels;

namespace AIPM.Desktop;

/// <summary>Janela independente para trocar a API ativa (VS Code / Claude Code).</summary>
public partial class ApiSwitcherWindow : Window
{
    public ApiSwitcherWindow(ApiSwitcherViewModel viewModel)
    {
        InitializeComponent();
        DataContext = viewModel;
        SourceInitialized += (_, _) => WindowChrome.ApplyDarkTitleBar(this);
        Loaded += async (_, _) => await viewModel.RefreshAsync();
    }
}
