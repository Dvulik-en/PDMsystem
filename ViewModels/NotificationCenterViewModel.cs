using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Media;
using Avalonia.Threading;
using BKMsystem.Services;

namespace BKMsystem.ViewModels;

public sealed class NotificationCenterViewModel : ViewModelBase, IDisposable
{
    private readonly string _userLogin;
    private readonly string _userRole;
    private readonly Action<string>? _navigateRequested;
    private readonly DispatcherTimer _pollTimer;
    private readonly DispatcherTimer _overdueCheckTimer;
    private readonly Action<string> _dbUpdateHandler;

    private bool _hasInitializedBaseline;
    private long _lastSeenMaxId;
    private bool _isRefreshing;
    private bool _disposed;
    private bool _listDirty;
    private List<AppNotificationItem> _cachedItems = new();

    public ObservableCollection<AppNotificationItem> Notifications { get; } = new();
    public ObservableCollection<AppNotificationItem> FilteredNotifications { get; } = new();
    public ObservableCollection<AppNotificationItem> ActiveToasts { get; } = new();

    private bool _isOpen;
    public bool IsOpen
    {
        get => _isOpen;
        set
        {
            if (_isOpen == value) return;
            _isOpen = value;
            OnPropertyChanged();
            if (_isOpen)
            {
                if (_listDirty || Notifications.Count == 0)
                    ApplyItemsToCollections(_cachedItems);
                _ = RefreshAsync(showToastsForNew: false);
            }
        }
    }

    private static readonly IBrush ActiveTabBrush = new SolidColorBrush(Color.Parse("#2D323A"));
    private static readonly IBrush InactiveTabBrush = new SolidColorBrush(Color.Parse("#191B1F"));
    private static readonly IBrush SoundOnBrush = new SolidColorBrush(Color.Parse("#CFD6DF"));
    private static readonly IBrush SoundOffBrush = new SolidColorBrush(Color.Parse("#6B7280"));
    private static readonly Geometry SoundOnGeometry = Geometry.Parse("M14,3.23V5.29C16.89,6.15 19,8.83 19,12C19,15.17 16.89,17.84 14,18.7V20.77C18,19.86 21,16.28 21,12C21,7.72 18,4.14 14,3.23M16.5,12C16.5,10.23 15.5,8.71 14,7.97V16C15.5,15.29 16.5,13.76 16.5,12M3,9V15H7L12,20V4L7,9H3Z");
    private static readonly Geometry SoundOffGeometry = Geometry.Parse("M12,4L9.91,6.09L12,8.18M4.27,3L3,4.27L7.73,9H3V15H7L12,20V13.27L16.25,17.53C15.58,18.04 14.83,18.46 14,18.7V20.77C15.38,20.45 16.63,19.82 17.68,18.96L19.73,21L21,19.73L12,10.73M19,12C19,12.94 18.8,13.82 18.46,14.64L19.97,16.15C20.62,14.91 21,13.5 21,12C21,7.72 18,4.14 14,3.23V5.29C16.89,6.15 19,8.83 19,12M16.5,12C16.5,10.23 15.5,8.71 14,7.97V10.18L16.45,12.63C16.5,12.43 16.5,12.21 16.5,12Z");

    private bool _showUnreadOnly;
    public bool ShowUnreadOnly
    {
        get => _showUnreadOnly;
        set
        {
            if (_showUnreadOnly == value) return;
            _showUnreadOnly = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(AllTabBackground));
            OnPropertyChanged(nameof(UnreadTabBackground));
            OnPropertyChanged(nameof(AllTabBrush));
            OnPropertyChanged(nameof(UnreadTabBrush));
            OnPropertyChanged(nameof(EmptyStateText));
            RebuildFilteredList();
        }
    }

    public string AllTabBackground => !_showUnreadOnly ? "#2D323A" : "#191B1F";
    public string UnreadTabBackground => _showUnreadOnly ? "#2D323A" : "#191B1F";
    public IBrush AllTabBrush => !_showUnreadOnly ? ActiveTabBrush : InactiveTabBrush;
    public IBrush UnreadTabBrush => _showUnreadOnly ? ActiveTabBrush : InactiveTabBrush;
    public string EmptyStateText => _showUnreadOnly ? "Непрочитанных уведомлений нет." : "Уведомлений пока нет.";

    public bool SoundEnabled
    {
        get => WindowsNativeNotifier.SoundEnabled;
        set
        {
            if (WindowsNativeNotifier.SoundEnabled == value) return;
            WindowsNativeNotifier.SoundEnabled = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(SoundButtonIcon));
            OnPropertyChanged(nameof(SoundIconGeometry));
            OnPropertyChanged(nameof(SoundIconBrush));
            OnPropertyChanged(nameof(SoundButtonTooltip));
        }
    }
    public string SoundButtonIcon => WindowsNativeNotifier.SoundEnabled ? "Зв+" : "Без";
    public Geometry SoundIconGeometry => WindowsNativeNotifier.SoundEnabled ? SoundOnGeometry : SoundOffGeometry;
    public IBrush SoundIconBrush => WindowsNativeNotifier.SoundEnabled ? SoundOnBrush : SoundOffBrush;
    public string SoundButtonTooltip => WindowsNativeNotifier.SoundEnabled
        ? "Звук критичных уведомлений включён (нажмите, чтобы выключить)"
        : "Звук уведомлений выключен (нажмите, чтобы включить)";

    private int _unreadCount;
    public int UnreadCount
    {
        get => _unreadCount;
        private set
        {
            if (_unreadCount == value) return;
            _unreadCount = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(HasUnread));
            OnPropertyChanged(nameof(UnreadBadgeText));
        }
    }

    public bool HasUnread => UnreadCount > 0;
    public string UnreadBadgeText => UnreadCount > 99 ? "99+" : UnreadCount.ToString();
    public bool HasFilteredNotifications => FilteredNotifications.Count > 0;
    public bool HasNoFilteredNotifications => FilteredNotifications.Count == 0;
    public bool HasActiveToasts => ActiveToasts.Count > 0;

    public NotificationCenterViewModel(string userLogin, string userRole, Action<string>? navigateRequested)
    {
        _userLogin = (userLogin ?? "").Trim();
        _userRole = (userRole ?? "").Trim();
        _navigateRequested = navigateRequested;

        _dbUpdateHandler = tableName =>
        {
            if (_disposed) return;
            if (tableName.Equals("app_notifications", StringComparison.OrdinalIgnoreCase))
            {
                Dispatcher.UIThread.Post(() => _ = RefreshAsync(showToastsForNew: true));
            }
            else if (tableName.Equals("app_notification_comments", StringComparison.OrdinalIgnoreCase))
            {
                Dispatcher.UIThread.Post(() => _ = RefreshAsync(showToastsForNew: false));
            }
        };
        DatabaseService.OnDatabaseUpdated += _dbUpdateHandler;

        _pollTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(30) };
        _pollTimer.Tick += (_, _) => _ = RefreshAsync(showToastsForNew: true);
        _pollTimer.Start();

        _overdueCheckTimer = new DispatcherTimer { Interval = TimeSpan.FromMinutes(5) };
        _overdueCheckTimer.Tick += (_, _) => _ = Task.Run(() => NotificationService.TryPublishShiftOverdueAlertIfNeeded());
        _overdueCheckTimer.Start();

        _ = RefreshAsync(showToastsForNew: false);
        _ = Task.Run(() => NotificationService.TryPublishShiftOverdueAlertIfNeeded());
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        DatabaseService.OnDatabaseUpdated -= _dbUpdateHandler;
        _pollTimer.Stop();
        _overdueCheckTimer.Stop();
    }

    public async Task RefreshAsync(bool showToastsForNew)
    {
        if (_disposed || _isRefreshing || string.IsNullOrWhiteSpace(_userRole)) return;
        _isRefreshing = true;

        try
        {
            var items = await Task.Run(() => NotificationService.GetForUser(_userLogin, _userRole, 50));

            if (_disposed) return;
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (_disposed) return;

                // Сохраняем состояние при фоновом обновлении
                long currentMaxId = items.Count > 0 ? items.Max(x => x.Id) : 0;

                if (showToastsForNew && _hasInitializedBaseline)
                {
                    var brandNew = items
                        .Where(x => x.Id > _lastSeenMaxId && x.IsUnread)
                        .OrderBy(x => x.Id)
                        .Take(3)
                        .ToList();

                    foreach (var n in brandNew)
                    {
                        // Если пришло предупреждение о плановом отключении сервера — запоминаем локально,
                        // чтобы после остановки сервера не показывать лишний баннер «Сервер недоступен».
                        if (string.Equals(n.Category, "Сервер", StringComparison.OrdinalIgnoreCase)
                            && n.Title.Contains("отключение", StringComparison.OrdinalIgnoreCase))
                        {
                            ServerDisconnectService.MarkPlannedShutdownNoticed(n.Message);
                        }
                        else if (string.Equals(n.Category, "Сервер", StringComparison.OrdinalIgnoreCase)
                                 && n.Title.Contains("снова в работе", StringComparison.OrdinalIgnoreCase))
                        {
                            ServerDisconnectService.ClearLocalPlannedShutdown();
                        }
                        ShowToast(n);
                    }
                }

                if (currentMaxId > _lastSeenMaxId)
                    _lastSeenMaxId = currentMaxId;
                _hasInitializedBaseline = true;

                _cachedItems = items;
                UnreadCount = items.Count(x => x.IsUnread);

                // Не пересобираем скрытые списки при каждом обновлении БД — это исключает лишние
                // перерисовки UI, пока окно уведомлений закрыто.
                if (_isOpen)
                {
                    ApplyItemsToCollections(items);
                }
                else
                {
                    _listDirty = true;
                }
            });
        }
        finally
        {
            _isRefreshing = false;
        }
    }

    private void ApplyItemsToCollections(List<AppNotificationItem> items)
    {
        var openBoxes = new HashSet<long>(Notifications.Where(n => n.IsCommentBoxOpen).Select(n => n.Id));
        var drafts = Notifications
            .Where(n => !string.IsNullOrEmpty(n.CommentDraft))
            .ToDictionary(n => n.Id, n => n.CommentDraft);

        Notifications.Clear();
        foreach (var item in items)
        {
            if (openBoxes.Contains(item.Id)) item.IsCommentBoxOpen = true;
            if (drafts.TryGetValue(item.Id, out var draft)) item.CommentDraft = draft;
            Notifications.Add(item);
        }

        _listDirty = false;
        RebuildFilteredList();
    }

    private void RebuildFilteredList()
    {
        FilteredNotifications.Clear();
        var src = _showUnreadOnly ? Notifications.Where(n => n.IsUnread) : Notifications;
        foreach (var item in src)
            FilteredNotifications.Add(item);

        OnPropertyChanged(nameof(HasFilteredNotifications));
        OnPropertyChanged(nameof(HasNoFilteredNotifications));
    }

    private void ShowToast(AppNotificationItem item)
    {
        if (ActiveToasts.Any(t => t.Id == item.Id)) return;

        while (ActiveToasts.Count >= 3)
            ActiveToasts.RemoveAt(0);

        ActiveToasts.Add(item);
        OnPropertyChanged(nameof(HasActiveToasts));

        // Нативное уведомление Windows + звук для критичных событий или когда окно свёрнуто/неактивно
        bool isCritical = item.Severity is "Warning" or "Action";
        if (isCritical || WindowsNativeNotifier.IsWindowMinimizedOrInactive())
        {
            WindowsNativeNotifier.ShowNativeToast(item.Title, item.Message, item.Severity, playSound: isCritical);
        }

        _ = Task.Run(async () =>
        {
            await Task.Delay(7000);
            Dispatcher.UIThread.Post(() =>
            {
                if (!_disposed) DismissToast(item);
            });
        });
    }

    public void ToggleOpen() => IsOpen = !IsOpen;
    public void Close() => IsOpen = false;
    public void SetFilterUnreadOnly(bool unreadOnly) => ShowUnreadOnly = unreadOnly;
    public void ToggleSound() => SoundEnabled = !SoundEnabled;

    public void DismissToast(AppNotificationItem item)
    {
        if (ActiveToasts.Remove(item))
            OnPropertyChanged(nameof(HasActiveToasts));
    }

    public void DismissNotification(AppNotificationItem item)
    {
        if (item == null) return;
        if (item.IsUnread)
            UnreadCount = Math.Max(0, UnreadCount - 1);

        Notifications.Remove(item);
        FilteredNotifications.Remove(item);
        DismissToast(item);
        OnPropertyChanged(nameof(HasFilteredNotifications));
        OnPropertyChanged(nameof(HasNoFilteredNotifications));

        _ = Task.Run(() => NotificationService.DismissForUser(item.Id, _userLogin));
    }

    public void ToggleCommentBox(AppNotificationItem item)
    {
        if (item == null) return;
        item.IsCommentBoxOpen = !item.IsCommentBoxOpen;
    }

    public void SubmitComment(AppNotificationItem item)
    {
        if (item == null) return;
        string text = (item.CommentDraft ?? "").Trim();
        if (text.Length == 0) return;

        item.CommentDraft = "";
        _ = Task.Run(() =>
        {
            var created = NotificationService.AddComment(item.Id, text);
            if (created == null) return;
            Dispatcher.UIThread.Post(() =>
            {
                if (_disposed) return;
                if (item.Comments.All(c => c.Id != created.Id))
                {
                    item.Comments.Add(created);
                    item.RefreshCommentMeta();
                }
            });
        });
    }

    public void OpenNotification(AppNotificationItem item)
    {
        if (item == null) return;

        if (item.IsUnread)
        {
            item.IsRead = true;
            UnreadCount = Math.Max(0, UnreadCount - 1);
            var existing = Notifications.FirstOrDefault(n => n.Id == item.Id);
            if (existing != null) existing.IsRead = true;
            if (_showUnreadOnly) RebuildFilteredList();
            _ = Task.Run(() => NotificationService.MarkAsRead(item.Id, _userLogin));
        }

        DismissToast(item);
        IsOpen = false;

        if (!string.IsNullOrWhiteSpace(item.NavigatePage))
            _navigateRequested?.Invoke(item.NavigatePage);
    }

    public void MarkAllAsRead()
    {
        foreach (var n in Notifications)
            n.IsRead = true;
        UnreadCount = 0;
        ActiveToasts.Clear();
        OnPropertyChanged(nameof(HasActiveToasts));
        RebuildFilteredList();
        _ = Task.Run(() => NotificationService.MarkAllAsRead(_userLogin, _userRole));
    }
}
