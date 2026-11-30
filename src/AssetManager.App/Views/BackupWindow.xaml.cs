using System.Windows;
using AssetManager.App.Services;
using AssetManager.App.ViewModels;

namespace AssetManager.App.Views;

public partial class BackupWindow : Window
{
    public BackupWindow(BackupViewModel viewModel)
    {
        InitializeComponent();
        ThemeService.Current?.Attach(this);
        DataContext = viewModel;
    }
}
