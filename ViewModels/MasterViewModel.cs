using System;
using System.Collections.ObjectModel;
using System.Linq;
using BKMsystem.Models;
using BKMsystem.Services;

namespace BKMsystem.ViewModels;

/// <summary>
/// Вкладка "Мастер" — тот же таймлайн и те же карточки заказов, что и в "Панели"
/// (DashboardViewModel/GetDashboardCards), но для мастера участка: он не просто смотрит на
/// статус "вырезано/не вырезано", а вписывает ПРИЧИНУ, почему конкретный заказ на конкретный
/// день не успели дорезать (таблица CuttingDelayReasons, см. NestingRepository). Технологи потом
/// видят эту причину на вкладке "Панель" как баннер над карточкой — без лишнего похода к мастеру
/// узнавать, что случилось.
/// </summary>
public class MasterViewModel : ViewModelBase, IDisposable
{
    private readonly NestingRepository _repo;
    private readonly DatabaseService _dbService = new();

    private const int TimelineDayCount = 10;
    private const int TimelineShiftStep = 5;

    public ObservableCollection<DateTileModel> DateTiles { get; set; } = new();
    public ObservableCollection<DashboardCardModel> Cards { get; set; } = new();
    public ObservableCollection<ManualCutApprovalModel> PendingManualCuts { get; set; } = new();

    public bool HasPendingManualCuts => PendingManualCuts.Count > 0;

    private DateTime _timelineStartDate = DateTime.Today.AddDays(-3);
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

    private string _saveMessage = "";
    /// <summary>Короткое подтверждение/ошибка после сохранения причины — показывается под
    /// карточкой, чтобы мастер видел, что запись реально ушла (или не ушла, если офлайн).</summary>
    public string SaveMessage
    {
        get => _saveMessage;
        set { _saveMessage = value; OnPropertyChanged(); OnPropertyChanged(nameof(HasSaveMessage)); }
    }

    /// <summary>Вместо биндинга на StringConverters (лишний xmlns в axaml) — простой bool,
    /// который просто и надёжно скрывает TextBlock, пока сообщения ещё не было.</summary>
    public bool HasSaveMessage => !string.IsNullOrEmpty(_saveMessage);

    private readonly Action<string> _dbUpdateHandler;
    private System.Threading.CancellationTokenSource? _refreshDebounceCts;
    private int _refreshVersion;
    private bool _disposed;

    public MasterViewModel()
    {
        _repo = new NestingRepository();
        _repo.EnsureTables();
        _dbService.InitializeDatabase();
        InitDateTilesOnly();
        _ = RefreshAsync(reloadStatuses: true, reloadPending: true);

        _dbUpdateHandler = tableName =>
        {
            if (_disposed) return;
            if (tableName.Equals("plannedtasks", StringComparison.OrdinalIgnoreCase) ||
                tableName.Equals("plantasksegments", StringComparison.OrdinalIgnoreCase) ||
                tableName.Equals("cutting_sheets", StringComparison.OrdinalIgnoreCase) ||
                tableName.Equals("details", StringComparison.OrdinalIgnoreCase) ||
                tableName.Equals("cuttingdelayreasons", StringComparison.OrdinalIgnoreCase) ||
                tableName.Equals("manual_cut_approvals", StringComparison.OrdinalIgnoreCase))
            {
                ScheduleDebouncedRefresh(300);
            }
        };
        DatabaseService.OnDatabaseUpdated += _dbUpdateHandler;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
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
                await RefreshAsync(reloadStatuses: true, reloadPending: true);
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
        _ = RefreshAsync(reloadStatuses: true, reloadPending: true);
    }

    private void LoadDayStatuses() => _ = RefreshAsync(reloadStatuses: true, reloadPending: false);

    private void LoadDataForSelectedDate() => _ = RefreshAsync(reloadStatuses: false, reloadPending: false);

    private void LoadPendingManualCuts() => _ = RefreshAsync(reloadStatuses: false, reloadPending: true);

    private async System.Threading.Tasks.Task RefreshAsync(bool reloadStatuses, bool reloadPending)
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

            var pending = reloadPending ? _dbService.GetManualCutApprovals("Pending") : null;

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

            return (statuses, pending, reasons, cards, budget, selectedDate);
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

            if (data.pending != null)
            {
                var draftById = PendingManualCuts.ToDictionary(p => p.Id, p => p.ReviewDraft);
                foreach (var p in data.pending)
                {
                    if (draftById.TryGetValue(p.Id, out var d)) p.ReviewDraft = d;
                }
                PendingManualCuts.Clear();
                foreach (var req in data.pending)
                    PendingManualCuts.Add(req);
                OnPropertyChanged(nameof(HasPendingManualCuts));
            }

            if (data.selectedDate.HasValue && data.cards != null && data.reasons != null)
            {
                var date = data.selectedDate.Value;
                bool isPastOrToday = date.Date <= DateTime.Today;
                bool isToday = date.Date == DateTime.Today;
                var reasonDrafts = Cards.ToDictionary(c => c.OrderName, c => c.ReasonDraft, StringComparer.OrdinalIgnoreCase);
                var expandedState = Cards.ToDictionary(c => c.OrderName, c => c.IsExpanded, StringComparer.OrdinalIgnoreCase);

                foreach (var card in data.cards)
                {
                    card.PlanDate = date;
                    card.IsPastOrToday = isPastOrToday;
                    card.IsFallingBehind = isToday
                        ? (data.budget?.IsOverdue ?? false)
                        : (date.Date < DateTime.Today && !card.AllPartsDone);
                    if (data.reasons.TryGetValue(card.OrderName, out var reason))
                        card.DelayReason = reason;
                    card.ReasonDraft = reasonDrafts.TryGetValue(card.OrderName, out var oldDraft) && !string.IsNullOrEmpty(oldDraft)
                        ? oldDraft
                        : (card.DelayReason ?? "");
                    if (expandedState.TryGetValue(card.OrderName, out bool wasExp))
                        card.IsExpanded = wasExp;
                }

                Cards.Clear();
                foreach (var card in data.cards)
                    Cards.Add(card);
            }
        });
    }

    public void ToggleExpand(DashboardCardModel card)
    {
        if (card != null) card.IsExpanded = !card.IsExpanded;
    }

    /// <summary>Сохраняет причину недореза по заказу этой карточки на её дату. Пустой текст —
    /// это тоже осознанное действие (стереть ранее вписанную причину), поэтому не блокируем
    /// сохранение пустой строки отдельной проверкой — мастер сам решает, что там должно быть.</summary>
    public void SaveReason(DashboardCardModel card)
    {
        if (card == null) return;

        bool ok = _repo.SetDelayReasonSafe(card.OrderName, card.PlanDate, card.ReasonDraft ?? "");
        if (ok) AuditLogService.Log("Мастер", "Причина недореза", $"Заказ: {card.OrderName} ({card.PlanDate:dd.MM.yyyy}) — {card.ReasonDraft}");
        card.DelayReason = card.ReasonDraft;
        SaveMessage = ok
            ? $"Причина по «{card.OrderName}» сохранена."
            : "Нет связи с сервером — причина сохранится, когда появится сеть.";

        LoadDayStatuses(); // могла поменяться жёлтая/красная плашка над датой
    }

    public void ResolveManualCut(ManualCutApprovalModel req, bool approve)
    {
        if (req == null) return;
        bool ok = _dbService.ResolveManualCutApproval(req.Id, approve, req.ReviewDraft);
        SaveMessage = ok
            ? (approve
                ? $"✔ Подтверждено: «{req.DisplayTarget}» убран из плана."
                : $"Заявка «{req.DisplayTarget}» отклонена, позиция остаётся в плане.")
            : "Не удалось обновить статус заявки (проверьте связь с БД).";
        LoadPendingManualCuts();
        LoadDataForSelectedDate();
        LoadDayStatuses();
    }
}
