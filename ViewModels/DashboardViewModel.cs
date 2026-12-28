using System;
using System.Collections.ObjectModel;
using System.Linq;
using BKMsystem.Models;
using BKMsystem.Services;

namespace BKMsystem.ViewModels;

public class DashboardViewModel : ViewModelBase, IDisposable
{
    private readonly NestingRepository _repo;

    /// <summary>Сколько дней показываем на таймлайне одновременно (окно можно листать) —
    /// то же число, что и в "Плане" (PlanViewModel.TimelineDayCount), для единообразия.</summary>
    private const int TimelineDayCount = 10;
    /// <summary>На сколько дней сдвигается окно по кнопкам "Раньше"/"Позже".</summary>
    private const int TimelineShiftStep = 5;

    public ObservableCollection<DateTileModel> DateTiles { get; set; } = new();
    public ObservableCollection<DashboardCardModel> Cards { get; set; } = new();

    private DateTime _timelineStartDate = DateTime.Today.AddDays(-3);
    /// <summary>Первый день видимого окна таймлайна — НЕ привязан к "сегодня", листается в обе
    /// стороны сколько угодно (раньше окно всегда пересоздавалось от "сегодня-3", и вернуться
    /// к более старым дням было нельзя вообще).</summary>
    public DateTime TimelineStartDate
    {
        get => _timelineStartDate;
        set { _timelineStartDate = value.Date; OnPropertyChanged(); OnPropertyChanged(nameof(TimelineRangeText)); LoadDatesFromDb(); }
    }

    public string TimelineRangeText =>
        $"{TimelineStartDate:dd.MM.yyyy} – {TimelineStartDate.AddDays(TimelineDayCount - 1):dd.MM.yyyy}";

    public void TimelineShiftBack() => TimelineStartDate = TimelineStartDate.AddDays(-TimelineShiftStep);
    public void TimelineShiftForward() => TimelineStartDate = TimelineStartDate.AddDays(TimelineShiftStep);
    public void TimelineJumpToToday() => TimelineStartDate = DateTime.Today.AddDays(-3);

    private DateTileModel? _selectedDateTile;
    public DateTileModel? SelectedDateTile
    {
        get => _selectedDateTile;
        set
        {
            if (_selectedDateTile != value)
            {
                if (_selectedDateTile != null) _selectedDateTile.IsSelected = false;
                _selectedDateTile = value;
                if (_selectedDateTile != null) _selectedDateTile.IsSelected = true;
                OnPropertyChanged();
                LoadDataForSelectedDate();
            }
        }
    }

    private bool _showTodayBudgetBanner;
    public bool ShowTodayBudgetBanner
    {
        get => _showTodayBudgetBanner;
        private set { if (_showTodayBudgetBanner != value) { _showTodayBudgetBanner = value; OnPropertyChanged(); } }
    }

    private string _todayBudgetBannerText = "";
    public string TodayBudgetBannerText
    {
        get => _todayBudgetBannerText;
        private set { if (_todayBudgetBannerText != value) { _todayBudgetBannerText = value; OnPropertyChanged(); } }
    }

    private string _todayBudgetBannerColor = "#0D3A47";
    public string TodayBudgetBannerColor
    {
        get => _todayBudgetBannerColor;
        private set { if (_todayBudgetBannerColor != value) { _todayBudgetBannerColor = value; OnPropertyChanged(); } }
    }

    private string _todayBudgetBannerBorder = "#00838F";
    public string TodayBudgetBannerBorder
    {
        get => _todayBudgetBannerBorder;
        private set { if (_todayBudgetBannerBorder != value) { _todayBudgetBannerBorder = value; OnPropertyChanged(); } }
    }

    private readonly Avalonia.Threading.DispatcherTimer _clockTimer;
    private readonly Action<string> _dbUpdateHandler;
    private System.Threading.CancellationTokenSource? _refreshDebounceCts;
    private int _refreshVersion;
    private bool _disposed;
    private bool _needsRefreshOnActivate;

    public override void OnTabActivated()
    {
        if (_needsRefreshOnActivate && !_disposed)
        {
            _needsRefreshOnActivate = false;
            ScheduleDebouncedRefresh(30);
        }
    }

    public DashboardViewModel()
    {
        _repo = new NestingRepository();
        _repo.EnsureTables();
        InitDateTilesOnly();
        _ = RefreshAsync(reloadStatuses: true);

        // Раз в минуту автоматически пересчитываем бюджет времени на сегодняшний день
        _clockTimer = new Avalonia.Threading.DispatcherTimer { Interval = TimeSpan.FromMinutes(1) };
        _clockTimer.Tick += (_, _) =>
        {
            if (!IsActiveTab)
            {
                _needsRefreshOnActivate = true;
                return;
            }
            ScheduleDebouncedRefresh(50);
        };
        _clockTimer.Start();

        _dbUpdateHandler = tableName =>
        {
            if (_disposed) return;
            if (tableName.Equals("plannedtasks", StringComparison.OrdinalIgnoreCase) ||
                tableName.Equals("plantasksegments", StringComparison.OrdinalIgnoreCase) ||
                tableName.Equals("plandaysettings", StringComparison.OrdinalIgnoreCase) ||
                tableName.Equals("cutting_sheets", StringComparison.OrdinalIgnoreCase) ||
                tableName.Equals("details", StringComparison.OrdinalIgnoreCase) ||
                tableName.Equals("cuttingdelayreasons", StringComparison.OrdinalIgnoreCase))
            {
                if (!IsActiveTab)
                {
                    _needsRefreshOnActivate = true;
                    return;
                }
                ScheduleDebouncedRefresh(300);
            }
        };
        DatabaseService.OnDatabaseUpdated += _dbUpdateHandler;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _clockTimer.Stop();
        _refreshDebounceCts?.Cancel();
        DatabaseService.OnDatabaseUpdated -= _dbUpdateHandler;
    }

    private void ScheduleDebouncedRefresh(int delayMs)
    {
        _refreshDebounceCts?.Cancel();
        var cts = new System.Threading.CancellationTokenSource();
        _refreshDebounceCts = cts;
        _ = System.Threading.Tasks.Task.Run(async () =>
        {
            try
            {
                await System.Threading.Tasks.Task.Delay(delayMs, cts.Token);
                if (cts.IsCancellationRequested || _disposed) return;
                await RefreshAsync(reloadStatuses: true);
            }
            catch (OperationCanceledException) { }
        });
    }

    private void InitDateTilesOnly()
    {
        var keepDate = SelectedDateTile?.Date;
        DateTiles.Clear();
        for (int i = 0; i < TimelineDayCount; i++)
            DateTiles.Add(new DateTileModel { Date = TimelineStartDate.AddDays(i) });

        var target = (keepDate.HasValue ? DateTiles.FirstOrDefault(d => d.Date.Date == keepDate.Value.Date) : null)
            ?? DateTiles.FirstOrDefault(d => d.Date.Date == DateTime.Today)
            ?? DateTiles.FirstOrDefault();

        if (_selectedDateTile != null) _selectedDateTile.IsSelected = false;
        _selectedDateTile = target;
        if (_selectedDateTile != null) _selectedDateTile.IsSelected = true;
        OnPropertyChanged(nameof(SelectedDateTile));
    }

    private void LoadDatesFromDb()
    {
        InitDateTilesOnly();
        _ = RefreshAsync(reloadStatuses: true);
    }

    private void LoadDayStatuses() => _ = RefreshAsync(reloadStatuses: true);

    private void LoadDataForSelectedDate() => _ = RefreshAsync(reloadStatuses: false);

    private async System.Threading.Tasks.Task RefreshAsync(bool reloadStatuses)
    {
        if (_disposed) return;
        int version = System.Threading.Interlocked.Increment(ref _refreshVersion);

        var selectedDate = _selectedDateTile?.Date;
        var datesSnapshot = DateTiles.Select(d => d.Date).ToList();

        var data = await System.Threading.Tasks.Task.Run(() =>
        {
            var statuses = new System.Collections.Generic.Dictionary<DateTime, DayCutStatus>();
            if (reloadStatuses)
            {
                foreach (var d in datesSnapshot)
                    statuses[d.Date] = _repo.GetDayCutStatus(d);
            }

            System.Collections.Generic.Dictionary<string, string>? reasons = null;
            System.Collections.Generic.List<DashboardCardModel>? cards = null;
            NestingRepository.DayTimeBudgetInfo? budget = null;

            if (selectedDate.HasValue)
            {
                var date = selectedDate.Value;
                reasons = _repo.GetDelayReasonsForDate(date);
                cards = _repo.GetDashboardCards(date).ToList();
                if (date.Date == DateTime.Today && cards.Count > 0)
                    budget = _repo.GetDayTimeBudget(date, DateTime.Now, cards);
            }

            return (statuses, reasons, cards, budget, selectedDate);
        });

        if (_disposed || version != System.Threading.Volatile.Read(ref _refreshVersion))
            return;

        await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() =>
        {
            if (_disposed || version != System.Threading.Volatile.Read(ref _refreshVersion))
                return;

            if (reloadStatuses)
            {
                foreach (var tile in DateTiles)
                {
                    if (data.statuses.TryGetValue(tile.Date.Date, out var st))
                        tile.CutStatus = st;
                }
            }

            if (!data.selectedDate.HasValue || data.cards == null || data.reasons == null)
            {
                ShowTodayBudgetBanner = false;
                if (Cards.Count > 0) Cards.Clear();
                return;
            }

            var date = data.selectedDate.Value;
            bool isPastOrToday = date.Date <= DateTime.Today;
            bool isToday = date.Date == DateTime.Today;
            var budget = data.budget;

            if (budget != null && budget.HasTasks)
            {
                ShowTodayBudgetBanner = true;
                string shiftName = budget.IsShift2Enabled ? "конца 2-й смены (22:00)" : "конца смены (17:00)";
                string remWorkStr = PlanScheduleService.FormatHours(budget.RemainingWorkHours);
                string remShiftStr = PlanScheduleService.FormatHours(budget.RemainingShiftHours);

                if (budget.AllDone)
                {
                    TodayBudgetBannerColor = "#14351A";
                    TodayBudgetBannerBorder = "#2E7D32";
                    TodayBudgetBannerText = "✔ Весь план на сегодня выполнен!";
                }
                else if (budget.IsOverdue)
                {
                    double deficit = Math.Max(0, budget.RemainingWorkHours - budget.RemainingShiftHours);
                    TodayBudgetBannerColor = "#3A0E0E";
                    TodayBudgetBannerBorder = "#C62828";
                    TodayBudgetBannerText = budget.RemainingShiftHours <= 0.001
                        ? $"⚠ Смена завершена, осталось вырезать: {remWorkStr} (из {PlanScheduleService.FormatHours(budget.TotalPlannedHours)})"
                        : $"⚠ Не успеваем вырезать: осталось {remWorkStr} · До {shiftName}: {remShiftStr} (дефицит {PlanScheduleService.FormatHours(deficit)})";
                    _ = System.Threading.Tasks.Task.Run(() => NotificationService.TryPublishShiftOverdueAlertIfNeeded());
                }
                else
                {
                    TodayBudgetBannerColor = "#0D2F42";
                    TodayBudgetBannerBorder = "#1976D2";
                    TodayBudgetBannerText = $"⏳ По графику на сегодня: осталось резать {remWorkStr} · До {shiftName}: {remShiftStr}";
                }
            }
            else
            {
                ShowTodayBudgetBanner = false;
            }

            // Сохраняем состояние сворачивания карточек при обновлении
            var expandedState = Cards.ToDictionary(c => c.OrderName, c => c.IsExpanded, StringComparer.OrdinalIgnoreCase);

            foreach (var card in data.cards)
            {
                card.PlanDate = date;
                card.IsPastOrToday = isPastOrToday;
                card.IsFallingBehind = isToday
                    ? (budget?.IsOverdue ?? false)
                    : (date.Date < DateTime.Today && !card.AllPartsDone);
                if (data.reasons.TryGetValue(card.OrderName, out var reason))
                    card.DelayReason = reason;
                if (expandedState.TryGetValue(card.OrderName, out bool wasExp))
                    card.IsExpanded = wasExp;
            }

            Cards.Clear();
            foreach (var card in data.cards)
                Cards.Add(card);
        });
    }

    public void ToggleExpand(DashboardCardModel card)
    {
        if (card != null) card.IsExpanded = !card.IsExpanded;
    }
}
