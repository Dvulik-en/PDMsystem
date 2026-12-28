using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Interactivity;
using Avalonia.Media;
using BKMsystem.Services;

namespace BKMsystem.Views;

public partial class LoginWindow : Window
{
    private static readonly string RememberMePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "BKMsystem", "remember_me.dat");

    private sealed class RememberedCreds
    {
        public string Login { get; set; } = "";
        public string Password { get; set; } = "";
    }

    private readonly UserRepository _users = new();
    private bool _isRegisterMode;

    public LoginWindow()
    {
        InitializeComponent();
        LoadRememberedCredentials();
        Opened += async (_, _) => await CheckServerBannerAsync();
    }

    private void LoadRememberedCredentials()
    {
        try
        {
            if (!File.Exists(RememberMePath)) return;
            byte[] encrypted = File.ReadAllBytes(RememberMePath);
            byte[] plain = ProtectedData.Unprotect(encrypted, null, DataProtectionScope.CurrentUser);
            var creds = JsonSerializer.Deserialize<RememberedCreds>(Encoding.UTF8.GetString(plain));
            if (creds != null && !string.IsNullOrWhiteSpace(creds.Login))
            {
                LoginBox.Text = creds.Login;
                PasswordBox.Text = creds.Password;
                RememberMeCheck.IsChecked = true;
            }
        }
        catch { }
    }

    private void SaveOrClearRememberedCredentials(string login, string password)
    {
        try
        {
            if (RememberMeCheck.IsChecked == true)
            {
                var creds = new RememberedCreds { Login = login.Trim(), Password = password };
                byte[] plain = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(creds));
                byte[] encrypted = ProtectedData.Protect(plain, null, DataProtectionScope.CurrentUser);
                Directory.CreateDirectory(Path.GetDirectoryName(RememberMePath)!);
                File.WriteAllBytes(RememberMePath, encrypted);
            }
            else if (File.Exists(RememberMePath))
            {
                File.Delete(RememberMePath);
            }
        }
        catch { }
    }

    private async Task CheckServerBannerAsync()
    {
        RetryServerButton.IsEnabled = false;
        var (isOnline, _) = await DatabaseService.CheckServerAvailabilityAsync(5);
        if (isOnline)
            await Task.Run(ServerDisconnectService.SyncMaintenanceFlagFromServer);

        ServerOfflineBanner.IsVisible = !isOnline && !ServerDisconnectService.IsPlannedShutdownActive;
        RetryServerButton.IsEnabled = true;
    }

    private async void OnRetryServerClick(object? sender, RoutedEventArgs e)
    {
        await CheckServerBannerAsync();
    }

    private void OnToggleModeClick(object? sender, RoutedEventArgs e)
    {
        _isRegisterMode = !_isRegisterMode;
        FullNamePanel.IsVisible = _isRegisterMode;
        RememberMeCheck.IsVisible = !_isRegisterMode;
        ModeTitle.Text = _isRegisterMode ? "Регистрация (роль назначит администратор)" : "Вход в систему";
        ActionButton.Content = _isRegisterMode ? "Отправить заявку" : "Войти";
        ToggleModeButton.Content = _isRegisterMode ? "Уже есть аккаунт? Войти" : "Нет аккаунта? Регистрация";
        MessageText.Text = "";
    }

    private async void OnActionClick(object? sender, RoutedEventArgs e)
    {
        ActionButton.IsEnabled = false;
        MessageText.Text = _isRegisterMode ? "Отправка заявки..." : "Проверка данных...";
        MessageText.Foreground = new SolidColorBrush(Color.Parse("#80DEEA"));

        string login = LoginBox.Text ?? "";
        string fullName = FullNameBox.Text ?? "";
        string password = PasswordBox.Text ?? "";

        try
        {
            if (_isRegisterMode)
            {
                var (ok, message) = await Task.Run(() => _users.Register(login, fullName, password));
                MessageText.Text = message;
                MessageText.Foreground = ok
                    ? new SolidColorBrush(Color.Parse("#A5D6A7"))
                    : new SolidColorBrush(Color.Parse("#EF9A9A"));

                if (!ok && message.Contains("недоступен", StringComparison.OrdinalIgnoreCase))
                {
                    ServerOfflineBanner.IsVisible = true;
                    var res = await ServerUnavailableWindow.ShowOnceAsync(this, message, allowOffline: false);
                    if (res == ServerUnavailableResult.Connected)
                    {
                        ServerOfflineBanner.IsVisible = false;
                        ActionButton.IsEnabled = true;
                        OnActionClick(sender, e);
                        return;
                    }
                }
                else if (ok && message.Contains("Администратор"))
                {
                    await TryEnterAsync(login, password);
                }
                else if (ok)
                {
                    OnToggleModeClick(sender, e);
                    MessageText.Text = message;
                    MessageText.Foreground = new SolidColorBrush(Color.Parse("#A5D6A7"));
                }
            }
            else
            {
                await TryEnterAsync(login, password);
            }
        }
        finally
        {
            ActionButton.IsEnabled = true;
        }
    }

    private async Task TryEnterAsync(string login, string password)
    {
        var (user, message, isServerOffline) = await Task.Run(() => _users.TryLoginDetailed(login, password));
        ServerOfflineBanner.IsVisible = isServerOffline;

        if (user == null)
        {
            MessageText.Text = message;
            MessageText.Foreground = new SolidColorBrush(Color.Parse("#EF9A9A"));

            if (isServerOffline)
            {
                var res = await ServerUnavailableWindow.ShowOnceAsync(this, message, allowOffline: false);
                if (res == ServerUnavailableResult.Connected)
                {
                    ServerOfflineBanner.IsVisible = false;
                    await TryEnterAsync(login, password);
                }
            }
            return;
        }

        SaveOrClearRememberedCredentials(login, password);

        // Открываем красивую заставку, инициализация БД и главного окна идёт под ней
        var splash = new SplashWindow(user);
        if (Avalonia.Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            desktop.MainWindow = splash;
        }
        splash.Show();
        Close();

        _ = splash.RunStartupAsync(user);
    }
}
