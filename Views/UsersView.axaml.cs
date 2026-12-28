using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using BKMsystem.ViewModels;

namespace BKMsystem.Views;

public partial class UsersView : UserControl
{
    private UsersViewModel? Vm => DataContext as UsersViewModel;

    public UsersView()
    {
        InitializeComponent();
    }

    private async void OnCheckUpdatesClick(object? sender, RoutedEventArgs e)
    {
        if (Vm != null)
            await Vm.RefreshUpdateInfoAsync();
    }

    private async void OnPublishCurrentPatchClick(object? sender, RoutedEventArgs e)
    {
        if (Vm != null)
            await Vm.PublishCurrentPatchAsync();
    }

    private async void OnPublishZipClick(object? sender, RoutedEventArgs e)
    {
        if (Vm == null) return;
        var topLevel = TopLevel.GetTopLevel(this);
        if (topLevel == null) return;

        var files = await topLevel.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Выберите .zip архив обновления CutFlow MES",
            AllowMultiple = false,
            FileTypeFilter = new[]
            {
                new FilePickerFileType("ZIP архив") { Patterns = new[] { "*.zip" } }
            }
        });

        if (files.Count > 0)
            await Vm.PublishZipAsync(files[0].Path.LocalPath);
    }
}
