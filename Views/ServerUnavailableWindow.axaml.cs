using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Interactivity;
using BKMsystem.Services;

namespace BKMsystem.Views;

public enum ServerUnavailableResult
{
    Close,
    Connected,
    ContinueOffline
}

public partial class ServerUnavailableWindow : Window
{
    private static bool _isShowing;
    private ServerUnavailableResult _result = ServerUnavailableResult.Close;

    public ServerUnavailableWindow() : this(null, allowOffline: true) { }

    public ServerUnavailableWindow(string? technicalDetails, bool allowOffline)
    {
        InitializeComponent();
        MainMessageText.Text = DatabaseService.ServerUnavailableMessage;
        OfflineButton.IsVisible = allowOffline;
    }

    public static async Task<ServerUnavailableResult> ShowOnceAsync(
        Window? owner,
        string? technicalDetails = null,
        bool allowOffline = true)
    {
        // Если было плановое предупреждение или пользователь сам отключился — окно ошибки не показываем
        if (ServerDisconnectService.IsPlannedShutdownActive || ServerDisconnectService.IsManualDisconnect)
            return ServerUnavailableResult.ContinueOffline;

        if (_isShowing) return ServerUnavailableResult.ContinueOffline;
        _isShowing = true;
        try
        {
            var dlg = new ServerUnavailableWindow(technicalDetails, allowOffline);
            if (owner != null && owner.IsVisible)
            {
                await dlg.ShowDialog(owner);
            }
            else
            {
                var tcs = new TaskCompletionSource<bool>();
                dlg.Closed += (_, _) => tcs.TrySetResult(true);
                dlg.Show();
                await tcs.Task;
            }
            return dlg._result;
        }
        finally
        {
            _isShowing = false;
        }
    }

    private async void OnRetryClick(object? sender, RoutedEventArgs e)
    {
        RetryButton.IsEnabled = false;
        OfflineButton.IsEnabled = false;
        RetryProgressPanel.IsVisible = true;
        RetryStatusText.Text = "Проверка соединения...";

        var (isOnline, _) = await DatabaseService.CheckServerAvailabilityAsync(5);

        RetryProgressPanel.IsVisible = false;
        RetryButton.IsEnabled = true;
        OfflineButton.IsEnabled = true;

        if (isOnline)
        {
            _result = ServerUnavailableResult.Connected;
            Close();
        }
    }

    private void OnOfflineClick(object? sender, RoutedEventArgs e)
    {
        _result = ServerUnavailableResult.ContinueOffline;
        Close();
    }

    private void OnCloseClick(object? sender, RoutedEventArgs e)
    {
        _result = ServerUnavailableResult.Close;
        Close();
    }
}
