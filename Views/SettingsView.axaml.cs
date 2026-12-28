using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using System.Threading.Tasks;
using BKMsystem.Services;
using BKMsystem.ViewModels;

namespace BKMsystem.Views;

public partial class SettingsView : UserControl
{
    private readonly DatabaseService _dbService = new();
    private readonly UserRepository _users = new();
    private bool _confirmClearDbPending;
    private bool _confirmClearDxfPending;

    private SettingsViewModel? Vm => DataContext as SettingsViewModel;
    private BackgroundJobsService Jobs => BackgroundJobsService.Instance;

    public SettingsView()
    {
        InitializeComponent();

        // Блок заявок на регистрацию виден только администратору
        if (UserService.CurrentUser?.Role == "Admin")
        {
            AdminPanel.IsVisible = true;
            RefreshPendingList();
        }

        AttachedToVisualTree += (_, _) =>
        {
            Jobs.RefreshDxfStatsAsync();
            Vm?.RefreshSlotsAsync();
            UpdateConnectionControls();
        };
        ServerDisconnectService.OnStateChanged += () => Dispatcher.UIThread.Post(UpdateConnectionControls);
        UpdateConnectionControls();
    }

    // ======================= Заявки на регистрацию (Admin) =======================

    private void OnRefreshPendingClicked(object? sender, RoutedEventArgs e) => RefreshPendingList();

    private void RefreshPendingList()
    {
        PendingUsersList.Children.Clear();

        var pending = _users.GetPending();
        NoPendingText.IsVisible = pending.Count == 0;

        foreach (var user in pending)
        {
            var row = new Border
            {
                Background = new SolidColorBrush(Color.Parse("#242424")),
                CornerRadius = new Avalonia.CornerRadius(6),
                Padding = new Avalonia.Thickness(10, 8)
            };

            var grid = new Grid
            {
                ColumnDefinitions = new ColumnDefinitions("*, Auto")
            };

            var info = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            info.Children.Add(new TextBlock
            {
                Text = $"{user.FullName}  ({user.Login})",
                Foreground = Brushes.White,
                FontWeight = FontWeight.SemiBold
            });
            info.Children.Add(new TextBlock
            {
                Text = $"заявка от {user.CreatedAt}",
                Foreground = new SolidColorBrush(Color.Parse("#888888")),
                FontSize = 11
            });
            Grid.SetColumn(info, 0);
            grid.Children.Add(info);

            var roles = new (string Text, string Role, string Color)[]
            {
                ("ПДО", "Pdo", "#2D5A88"),
                ("Технолог", "Technologist", "#2E7D32"),
                ("Учетник", "Accountant", "#B26A00"),
                ("Оператор", "Operator", "#6A3D9A"),
                ("Мастер", "Master", "#00838F"),
                ("Директор", "Director", "#3949AB"),
                ("Админ", "Admin", "#8B0000"),
            };

            var buttons = new WrapPanel
            {
                Orientation = Orientation.Horizontal,
                VerticalAlignment = VerticalAlignment.Center
            };

            foreach (var r in roles)
            {
                var btn = new Button
                {
                    Content = r.Text,
                    Background = new SolidColorBrush(Color.Parse(r.Color)),
                    Foreground = Brushes.White,
                    Padding = new Avalonia.Thickness(8, 5),
                    Margin = new Avalonia.Thickness(3, 2),
                    FontSize = 12,
                    Tag = (user.Id, r.Role, user.FullName)
                };
                btn.Click += OnAssignRoleClicked;
                buttons.Children.Add(btn);
            }

            Grid.SetColumn(buttons, 1);
            grid.Children.Add(buttons);
            row.Child = grid;
            PendingUsersList.Children.Add(row);
        }
    }

    private void OnAssignRoleClicked(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button btn || btn.Tag is not (int userId, string role, string fullName))
            return;

        bool ok = _users.Approve(userId, role);
        if (ok) AuditLogService.Log("Настройки", "Назначение роли", $"Пользователю {fullName} назначена роль {UserService.RoleDisplay(role)}");
        Jobs.BomParseStatusText = ok
            ? $"✔ {fullName} назначена роль «{UserService.RoleDisplay(role)}». Пользователь может входить."
            : "Не удалось назначить роль (нет связи с сервером?).";

        RefreshPendingList();
    }

    // ======================= Очистка тестовых данных БД =======================

    private async void OnClearDbClicked(object? sender, RoutedEventArgs e)
    {
        if (!_confirmClearDbPending)
        {
            _confirmClearDbPending = true;
            ClearDbButton.Content = "⚠ Нажмите ещё раз для подтверждения очистки";
            Jobs.BomParseStatusText = "Будут удалены ведомости, планы и раскрои (учётные записи и нормы ЧПУ сохранятся).";
            return;
        }

        _confirmClearDbPending = false;
        ClearDbButton.Content = "🗑 Очистить рабочие данные БД";
        ClearDbButton.IsEnabled = false;
        Jobs.BomParseStatusText = "Очистка рабочих таблиц базы данных...";

        bool ok = await Task.Run(() => _dbService.ClearAllOperationalData());
        if (ok) AuditLogService.Log("Настройки", "Очистка рабочих данных БД", "Очищены ведомости, планы, раскрои и склад");
        ClearDbButton.IsEnabled = true;
        Jobs.BomParseStatusText = ok
            ? "✔ Рабочие таблицы БД очищены. Теперь можно загрузить актуальные ведомости."
            : "Не удалось очистить БД (проверьте соединение с сервером).";
    }

    // ======================= Импорт ведомостей (фоново через BackgroundJobsService) =======================

    private async void OnParseFolderClicked(object? sender, RoutedEventArgs e)
    {
        _confirmClearDbPending = false;
        ClearDbButton.Content = "🗑 Очистить рабочие данные БД";

        var topLevel = TopLevel.GetTopLevel(this);
        if (topLevel == null) return;

        var folders = await topLevel.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = "Выберите папку заказа (будет обработана папка «Продукция» и её подпапки)"
        });

        if (folders.Count > 0)
        {
            Jobs.StartBomParse(folders[0].Path.LocalPath);
        }
    }

    // ======================= База DXF в PostgreSQL (фоново через BackgroundJobsService) =======================

    private async void OnPickDxfSourceFolderClicked(object? sender, RoutedEventArgs e)
    {
        var topLevel = TopLevel.GetTopLevel(this);
        if (topLevel == null) return;
        var folders = await topLevel.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = "Выберите корневую папку с DXF"
        });
        if (folders.Count > 0)
        {
            string p = folders[0].Path.LocalPath;
            if (Vm != null) Vm.DxfSourceFolder = p;
            DxfLibraryService.SetConfiguredSourceFolder(p);
        }
    }

    private void OnSyncDxfClicked(object? sender, RoutedEventArgs e)
    {
        _confirmClearDxfPending = false;
        ClearDxfDbButton.Content = "🗑 Очистить базу DXF";
        string folder = (Vm?.DxfSourceFolder ?? DxfSourcePathBox.Text ?? "").Trim();
        if (!string.IsNullOrWhiteSpace(folder))
            DxfLibraryService.SetConfiguredSourceFolder(folder);
        Jobs.StartDxfSync(folder, removeDeleted: Vm?.RemoveDeletedDxf ?? (RemoveDeletedDxfCheck.IsChecked == true));
    }

    private async void OnAddNewDxfFolderClicked(object? sender, RoutedEventArgs e)
    {
        _confirmClearDxfPending = false;
        ClearDxfDbButton.Content = "🗑 Очистить базу DXF";
        var topLevel = TopLevel.GetTopLevel(this);
        if (topLevel == null) return;
        var folders = await topLevel.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = "Выберите папку с новыми/обновлёнными DXF"
        });
        if (folders.Count > 0)
        {
            Jobs.StartDxfSync(folders[0].Path.LocalPath, removeDeleted: false);
        }
    }

    private void OnCancelDxfSyncClicked(object? sender, RoutedEventArgs e) => Jobs.CancelDxfSync();

    private void OnClearDxfDbClicked(object? sender, RoutedEventArgs e)
    {
        if (!_confirmClearDxfPending)
        {
            _confirmClearDxfPending = true;
            ClearDxfDbButton.Content = "⚠ Нажмите ещё раз для очистки DXF";
            return;
        }

        _confirmClearDxfPending = false;
        ClearDxfDbButton.Content = "🗑 Очистить базу DXF";
        Jobs.StartClearDxfLibrary();
    }

    // ======================= Слоты нумерации УП SL01..SL15 =======================

    private void OnRefreshSlotsClicked(object? sender, RoutedEventArgs e) => Vm?.RefreshSlotsAsync();

    private void OnResetSlotsClicked(object? sender, RoutedEventArgs e) => Vm?.ResetSlots();

    // ======================= Резервное копирование и обслуживание БД =======================

    private async void OnPickBackupFolderClicked(object? sender, RoutedEventArgs e)
    {
        var topLevel = TopLevel.GetTopLevel(this);
        if (topLevel == null) return;
        var folders = await topLevel.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = "Выберите папку для сохранения резервных копий PostgreSQL"
        });
        if (folders.Count > 0)
        {
            string p = folders[0].Path.LocalPath;
            if (Vm != null) Vm.BackupFolder = p;
            DatabaseMaintenanceService.SetConfiguredBackupFolder(p);
        }
    }

    private void OnRunBackupClicked(object? sender, RoutedEventArgs e)
    {
        string folder = Vm?.BackupFolder ?? DatabaseMaintenanceService.GetConfiguredBackupFolder();
        Jobs.StartBackup(folder);
    }

    private void OnRunRetentionCleanupClicked(object? sender, RoutedEventArgs e)
    {
        Jobs.StartRetentionCleanup(90);
    }

    // ======================= Подключение и плановое отключение сервера =======================

    private void UpdateConnectionControls()
    {
        bool manualOff = ServerDisconnectService.IsManualDisconnect;
        DisconnectButton.IsVisible = !manualOff;
        ReconnectButton.IsVisible = manualOff;

        if (manualOff)
            ConnectionStatusText.Text = "Отключено вручную. Автопереподключение приостановлено.";
        else if (ServerDisconnectService.IsPlannedShutdownActive)
            ConnectionStatusText.Text = "Включён режим планового отключения сервера.";
        else if (!OfflineSyncService.IsOnline)
            ConnectionStatusText.Text = DatabaseService.ServerUnavailableMessage;
        else
            ConnectionStatusText.Text = "Подключение к серверу активно.";
    }

    private void OnDisconnectClicked(object? sender, RoutedEventArgs e)
    {
        ServerDisconnectService.DisconnectManually();
        UpdateConnectionControls();
    }

    private async void OnReconnectClicked(object? sender, RoutedEventArgs e)
    {
        ReconnectButton.IsEnabled = false;
        ConnectionStatusText.Text = "Подключение к серверу...";
        var (ok, _) = await ServerDisconnectService.ReconnectManuallyAsync();
        ReconnectButton.IsEnabled = true;
        UpdateConnectionControls();
        if (!ok)
            ConnectionStatusText.Text = DatabaseService.ServerUnavailableMessage;
    }

    private async void OnAnnounceShutdownClicked(object? sender, RoutedEventArgs e)
    {
        AnnounceShutdownButton.IsEnabled = false;
        var (ok, msg) = await ServerDisconnectService.AnnouncePlannedShutdownAsync(ShutdownNoteBox.Text);
        AnnounceShutdownButton.IsEnabled = true;
        ShutdownStatusText.Text = msg;
        if (ok) UpdateConnectionControls();
    }

    private async void OnEndShutdownClicked(object? sender, RoutedEventArgs e)
    {
        EndShutdownButton.IsEnabled = false;
        var (ok, msg) = await ServerDisconnectService.EndPlannedShutdownAsync();
        EndShutdownButton.IsEnabled = true;
        ShutdownStatusText.Text = msg;
        if (ok) UpdateConnectionControls();
    }

    // ======================= Обновления программы (Admin) =======================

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
