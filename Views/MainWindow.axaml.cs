using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Input;
using Avalonia.Interactivity;
using BKMsystem.Services;
using BKMsystem.ViewModels;

namespace BKMsystem.Views;

public partial class MainWindow : Window
{
    private MainWindowViewModel? Vm => DataContext as MainWindowViewModel;
    private bool _cleanedUp;

    public MainWindow()
    {
        InitializeComponent();
        Opened += (_, _) => WindowsNativeNotifier.AttachWindow(this);
        Closed += (_, _) => CleanupOnce();
    }

    private void CleanupOnce()
    {
        if (_cleanedUp) return;
        _cleanedUp = true;
        WindowsNativeNotifier.DetachWindow();
        Vm?.Dispose();
    }

    private async void OnRetryServerClick(object? sender, RoutedEventArgs e)
    {
        if (Vm != null)
            await Vm.RetryConnectionAsync();
    }

    private async void OnInstallUpdateClick(object? sender, RoutedEventArgs e)
    {
        if (Vm == null) return;
        var (ok, _) = await Vm.InstallAvailableUpdateAsync();
        if (ok)
        {
            CleanupOnce();
            Close();
        }
    }

    private void OnSwitchUserClick(object? sender, RoutedEventArgs e)
    {
        CleanupOnce();
        UserService.CurrentUser = null;

        var login = new LoginWindow();
        if (Avalonia.Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            desktop.MainWindow = login;
        }
        login.Show();
        Close();
    }

    private void OnBellClick(object? sender, RoutedEventArgs e) => Vm?.Notifications.ToggleOpen();

    private void OnNotificationBackdropClick(object? sender, PointerPressedEventArgs e) => Vm?.Notifications.Close();

    private void OnCloseNotificationsClick(object? sender, RoutedEventArgs e) => Vm?.Notifications.Close();

    private void OnMarkAllReadClick(object? sender, RoutedEventArgs e) => Vm?.Notifications.MarkAllAsRead();

    private void OnFilterAllClick(object? sender, RoutedEventArgs e) => Vm?.Notifications.SetFilterUnreadOnly(false);

    private void OnFilterUnreadClick(object? sender, RoutedEventArgs e) => Vm?.Notifications.SetFilterUnreadOnly(true);

    private void OnToggleSoundClick(object? sender, RoutedEventArgs e) => Vm?.Notifications.ToggleSound();

    private void OnToggleCommentClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Control { Tag: AppNotificationItem item })
            Vm?.Notifications.ToggleCommentBox(item);
        e.Handled = true;
    }

    private void OnSendCommentClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Control { Tag: AppNotificationItem item })
            Vm?.Notifications.SubmitComment(item);
        e.Handled = true;
    }

    private void OnDismissNotificationClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Control { Tag: AppNotificationItem item })
            Vm?.Notifications.DismissNotification(item);
        e.Handled = true;
    }

    private void OnNotificationItemClick(object? sender, PointerPressedEventArgs e)
    {
        if (sender is Control { Tag: AppNotificationItem item })
            Vm?.Notifications.OpenNotification(item);
    }

    private void OnToastClick(object? sender, PointerPressedEventArgs e)
    {
        if (sender is Control { Tag: AppNotificationItem item })
            Vm?.Notifications.OpenNotification(item);
    }

    private void OnDismissToastClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Control { Tag: AppNotificationItem item })
            Vm?.Notifications.DismissToast(item);
        e.Handled = true;
    }
}
