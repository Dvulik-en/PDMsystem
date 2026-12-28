using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using BKMsystem.Models;
using BKMsystem.Services;

namespace BKMsystem.ViewModels;

public class PlanViewModel : ViewModelBase
{
    private readonly DatabaseService _dbService;

    // Кэш 3-уровневого дерева ведомостей, ключей плана и недорезанных остатков в памяти —
    // чтобы ввод в строку поиска и сворачивание/разворачивание папок фильтровали мгновенно (0 SQL-запросов).
    private List<StatementItem> _cachedHierarchyTree = new();
    private HashSet<string> _cachedPlannedKeys = new(StringComparer.OrdinalIgnoreCase);
    private HashSet<string> _cachedManualCutApprovedKeys = new(StringComparer.OrdinalIgnoreCase);
    private HashSet<string> _cachedManualCutPendingKeys = new(StringComparer.OrdinalIgnoreCase);
    private List<LeftoverTaskInfo> _cachedLeftovers = new();
    private long _hierarchyDirtyStamp = 1;
    private long _hierarchyLoadedStamp = 0;

    // --- Режим просмотра одного дня (увеличенный масштаб) ---
    private bool _isSingleDayMode;
    public bool IsSingleDayMode
    {
        get => _isSingleDayMode;
        private set
        {
            if (_isSingleDayMode == value) return;
            _isSingleDayMode = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(IsMultiDayMode));
            OnPropertyChanged(nameof(TimelineRangeText));
        }
    }
    public bool IsMultiDayMode => !_isSingleDayMode;

    private DateTime _focusedDayDate = DateTime.Today;
    public DateTime FocusedDayDate
    {
        get => _focusedDayDate;
        set
        {
            var clean = value.Date;
            if (_focusedDayDate == clean) return;
            _focusedDayDate = clean;
            OnPropertyChanged();
            OnPropertyChanged(nameof(TimelineRangeText));
            if (IsSingleDayMode) _ = RefreshTimelineAsync();
        }
    }

    private double _singleDayPixelsPerHour = 160.0;
    public double SingleDayPixelsPerHour
    {
        get => _singleDayPixelsPerHour;
        set
        {
            double clamped = Math.Clamp(value, 60.0, 600.0);
            if (Math.Abs(_singleDayPixelsPerHour - clamped) < 0.1) return;
            _singleDayPixelsPerHour = clamped;
            OnPropertyChanged();
            // В режиме горизонтального дня обновляем масштаб мгновенно в памяти без запроса в БД
            if (IsSingleDayMode && FocusedDayColumn != null)
                FocusedDayColumn.PixelsPerHour = clamped;
        }
    }

    private DayColumnViewModel? _focusedDayColumn;
    public DayColumnViewModel? FocusedDayColumn
    {
        get => _focusedDayColumn;
        private set
        {
            if (ReferenceEquals(_focusedDayColumn, value)) return;
            _focusedDayColumn = value;
            OnPropertyChanged();
        }
    }

    public void OpenSingleDay(DateTime date)
    {
        _focusedDayDate = date.Date;
        OnPropertyChanged(nameof(FocusedDayDate));
        IsSingleDayMode = true;
        EnsureTimelineColumnsCreated();
        _ = RefreshTimelineAsync();
    }

    public void OpenSingleDayForCurrentPlannedDate() => OpenSingleDay(PlannedDate.Date);

    public void ExitSingleDayMode()
    {
        if (!IsSingleDayMode) return;
        IsSingleDayMode = false;
        EnsureTimelineColumnsCreated();
        _ = RefreshTimelineAsync();
    }

    public void SetSingleDayZoom(double pph) => SingleDayPixelsPerHour = pph;

    // --- Заявка «Вырезано без УП по старым раскроям» (согласование с мастером) ---
    private bool _showManualCutForm;
    public bool ShowManualCutForm
    {
        get => _showManualCutForm;
        set { if (_showManualCutForm != value) { _showManualCutForm = value; OnPropertyChanged(); } }
    }

    private string _manualCutComment = "";
    public string ManualCutComment
    {
        get => _manualCutComment;
        set { if (_manualCutComment != value) { _manualCutComment = value; OnPropertyChanged(); } }
    }

    private string _manualCutStatusText = "";
    public string ManualCutStatusText
    {
        get => _manualCutStatusText;
        set { if (_manualCutStatusText != value) { _manualCutStatusText = value; OnPropertyChanged(); OnPropertyChanged(nameof(HasManualCutStatus)); } }
    }
    public bool HasManualCutStatus => !string.IsNullOrWhiteSpace(_manualCutStatusText);

    private int _pendingManualCutCount;
    public int PendingManualCutCount
    {
        get => _pendingManualCutCount;
        private set { if (_pendingManualCutCount != value) { _pendingManualCutCount = value; OnPropertyChanged(); OnPropertyChanged(nameof(HasPendingManualCuts)); OnPropertyChanged(nameof(PendingManualCutText)); } }
    }
    public bool HasPendingManualCuts => _pendingManualCutCount > 0;
    public string PendingManualCutText => _pendingManualCutCount > 0
        ? $"⏳ На согласовании у мастера: {_pendingManualCutCount}"
        : "";

    public void ToggleManualCutForm()
    {
        ShowManualCutForm = !ShowManualCutForm;
        if (ShowManualCutForm) ManualCutStatusText = "";
    }

    public void SubmitManualCutRequestFromSelection()
    {
        if (string.IsNullOrWhiteSpace(SelectedOrder))
        {
            ManualCutStatusText = "Сначала выберите заказ/ведомость/сборку сверху.";
            return;
        }
        double? th = (SelectedSheetOption != null && !SelectedSheetOption.IsAllSheets) ? SelectedSheetOption.TargetThickness : null;
        string? steel = (SelectedSheetOption != null && !SelectedSheetOption.IsAllSheets) ? SelectedSheetOption.TargetSteelGrade : null;

        long id = _dbService.CreateManualCutRequest(
            SelectedOrder,
            SelectedProduct ?? "Все изделия",
            SelectedUnit ?? "Весь узел",
            th, steel, null, ManualCutComment, out string? err);

        if (id > 0)
        {
            ManualCutComment = "";
            ShowManualCutForm = false;
            ManualCutStatusText = "✔ Заявка отправлена мастеру. После подтверждения узел будет убран из плана.";
            _ = RefreshAllAsync(reloadHierarchy: false);
        }
        else
        {
            ManualCutStatusText = "⚠ " + (err ?? "Не удалось отправить заявку.");
        }
    }

    public void SubmitManualCutRequestForTask(int taskId)
    {
        if (taskId <= 0) return;
        var info = _dbService.GetPlannedTaskInfo(taskId);
        if (info == null)
        {
            ManualCutStatusText = "⚠ Задание не найдено в базе.";
            return;
        }

        long id = _dbService.CreateManualCutRequest(
            info.Value.OrderName,
            info.Value.ProductName,
            info.Value.UnitName,
            info.Value.TargetThickness,
            info.Value.TargetSteelGrade,
            taskId,
            "Вырезано без УП по старым раскроям",
            out string? err);

        ManualCutStatusText = id > 0
            ? $"✔ Заявка по «{info.Value.UnitName}» отправлена мастеру."
            : "⚠ " + (err ?? "Не удалось отправить заявку.");
        _ = RefreshAllAsync(reloadHierarchy: false);
    }

    public void SubmitManualCutRequestForPoolItem(
        string orderName,
        string productName,
        string unitName,
        double? targetThickness,
        string? targetSteelGrade,
        string? comment)
    {
        if (string.IsNullOrWhiteSpace(orderName)) return;
        string finalComment = string.IsNullOrWhiteSpace(comment)
            ? "Вырезано без УП по старым раскроям"
            : comment.Trim();

        long id = _dbService.CreateManualCutRequest(
            orderName,
            productName ?? "",
            unitName ?? "",
            targetThickness,
            targetSteelGrade,
            null,
            finalComment,
            out string? err);

        string label = string.IsNullOrWhiteSpace(unitName) ? (productName ?? "") : unitName;
        ManualCutStatusText = id > 0
            ? $"✔ Заявка по «{label}» отправлена мастеру."
            : "⚠ " + (err ?? "Не удалось отправить заявку.");
        _ = RefreshAllAsync(reloadHierarchy: false);
    }

    private readonly Dictionary<string, bool> _expandedOrdersState = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, bool> _expandedProductsState = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, bool> _expandedUnitsState = new(StringComparer.OrdinalIgnoreCase);
    private List<PlanPoolOrderGroup> _currentPoolTree = new();

    private CancellationTokenSource? _poolSearchDebounceCts;
    private CancellationTokenSource? _urgentSearchDebounceCts;
    private CancellationTokenSource? _notifyRefreshDebounceCts;
    private int _refreshVersion;
    private long _suppressExternalNotifyUntilTicks;

    /// <summary>Меньше этого в день не кладём — если свободного места мельче, считаем, что
    /// места нет вообще (не заводим еле заметный обрубок-плитку на пару минут). Строго —
    /// либо влезло видимым куском, либо не влезло совсем, никакой "почти незаметной" середины.</summary>
    private const double MinPlaceableHours = 0.1; // 6 минут

    /// <summary>Условная накладная часть срочной дорезки, которая не является самой резкой —
    /// принести металл к столу, убрать со стола готовые/бракованные полуфабрикаты, разметить и
    /// т.п. По расчётной скорости реза считается только сам рез, поэтому эту часть всегда
    /// прибавляем сверху (см. RecomputeUrgentEstimate) — иначе оценка занижена, а до этого без
    /// данных резки в базе АДЖАН оценка вообще была 0 и добавить дорезку было нечем.</summary>
    private const double UrgentOverheadHours = 15.0 / 60.0; // 15 минут

    public ObservableCollection<string> Orders { get; set; } = new();
    public ObservableCollection<string> Products { get; set; } = new();
    public ObservableCollection<string> Units { get; set; } = new();
    public ObservableCollection<PlanSheetChoiceOption> SheetOptions { get; set; } = new();
    public ObservableCollection<StatementItem> SelectedOrderBrowserTree { get; set; } = new();

    // Это и есть наше дерево, которое отобразит TreeView
    public ObservableCollection<PlanTreeNode> PlanTree { get; set; } = new();

    // --- Визуальный таймлайн (плитки по дням, как в "onetask") ---
    /// <summary>Сколько дней показываем на таймлайне одновременно (окно можно листать).</summary>
    private const int TimelineDayCount = 10;
    /// <summary>На сколько дней сдвигается окно по кнопкам "Раньше"/"Позже".</summary>
    private const int TimelineShiftStep = 5;
    public ObservableCollection<DayColumnViewModel> TimelineDays { get; set; } = new();

    private DateTime _timelineStartDate = DateTime.Today;
    /// <summary>Первый день видимого окна таймлайна. НЕ привязан к "сегодня" — окно можно
    /// листать в прошлое (напр. если ПДО не успел перенести задание вовремя, оно осталось
    /// висеть на прошедшей дате и должно быть доступно для правки, а не потеряно).</summary>
    public DateTime TimelineStartDate
    {
        get => _timelineStartDate;
        set
        {
            var cleanDate = value.Date;
            if (_timelineStartDate == cleanDate) return;
            _timelineStartDate = cleanDate;
            OnPropertyChanged();
            OnPropertyChanged(nameof(TimelineRangeText));
            _ = RefreshTimelineAsync();
        }
    }

    public string TimelineRangeText => IsSingleDayMode
        ? $"День: {FocusedDayDate:dd.MM.yyyy (ddd)}"
        : $"{TimelineStartDate:dd.MM.yyyy} – {TimelineStartDate.AddDays(TimelineDayCount - 1):dd.MM.yyyy}";

    public void TimelineShiftBack()
    {
        if (IsSingleDayMode) FocusedDayDate = FocusedDayDate.AddDays(-1);
        else TimelineStartDate = TimelineStartDate.AddDays(-TimelineShiftStep);
    }

    public void TimelineShiftForward()
    {
        if (IsSingleDayMode) FocusedDayDate = FocusedDayDate.AddDays(1);
        else TimelineStartDate = TimelineStartDate.AddDays(TimelineShiftStep);
    }

    public void TimelineJumpToToday()
    {
        if (IsSingleDayMode) FocusedDayDate = DateTime.Today;
        else TimelineStartDate = DateTime.Today;
    }

    // --- Правая панель: ещё не запланированные Заказ/Изделие/Узел, плитками, с поиском ---
    public ObservableCollection<PlanPoolOrderGroup> PoolOrders { get; set; } = new();

    /// <summary>Плоский виртуализированный список узлов правой панели (Папка / Ведомость / Сборочная единица) —
    /// рендерится через ListBox с VirtualizingStackPanel, поэтому даже при сотнях сборочных единиц
    /// создаются только ~20 видимых карточек в окне прокрутки.</summary>
    public ObservableCollection<PlanPoolFlatNode> FlatPoolNodes { get; set; } = new();

    /// <summary>"Недорезанные остатки" — задания, у которых по норме осталось не пристроенное
    /// ни на один день время (сжали плитку, упёрлись в 17:00, при переносе не влезло целиком).
    /// Отдельный раздел правой панели, перетаскивается на день так же, как обычная плитка.</summary>
    public ObservableCollection<PlanPoolLeftoverItem> PoolLeftovers { get; set; } = new();

    private bool _hasLeftovers;
    /// <summary>Есть ли хоть один недорезанный остаток — чтобы прятать заголовок раздела,
    /// когда показывать нечего.</summary>
    public bool HasLeftovers
    {
        get => _hasLeftovers;
        private set { _hasLeftovers = value; OnPropertyChanged(); }
    }

    private string _poolSearchText = "";
    public string PoolSearchText
    {
        get => _poolSearchText;
        set
        {
            if (_poolSearchText == value) return;
            _poolSearchText = value;
            OnPropertyChanged();
            ScheduleDebouncedPoolFilter();
        }
    }

    private string? _selectedOrder;
    public string? SelectedOrder
    {
        get => _selectedOrder;
        set
        {
            if (_selectedOrder == value) return;
            _selectedOrder = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(HasSelectedOrder));
            LoadProductsForOrder();
            RebuildSelectedOrderBrowserTree();
            UpdateTimeEstimate();
        }
    }

    public bool HasSelectedOrder => !string.IsNullOrWhiteSpace(_selectedOrder);

    private bool _showOrderInspector;
    public bool ShowOrderInspector
    {
        get => _showOrderInspector;
        set { if (_showOrderInspector != value) { _showOrderInspector = value; OnPropertyChanged(); OnPropertyChanged(nameof(OrderInspectorToggleText)); } }
    }

    public string OrderInspectorToggleText => ShowOrderInspector ? "▾ Скрыть состав заказа" : "▸ Показать состав выбранного заказа";

    public void ToggleOrderInspector() => ShowOrderInspector = !ShowOrderInspector;

    private string? _selectedProduct;
    public string? SelectedProduct
    {
        get => _selectedProduct;
        set
        {
            if (_selectedProduct == value) return;
            _selectedProduct = value;
            OnPropertyChanged();
            LoadUnitsForProduct();
            UpdateTimeEstimate();
        }
    }

    private string? _selectedUnit;
    public string? SelectedUnit
    {
        get => _selectedUnit;
        set
        {
            if (_selectedUnit == value) return;
            _selectedUnit = value;
            OnPropertyChanged();
            LoadSheetsForUnit();
            UpdateTimeEstimate();
        }
    }

    private PlanSheetChoiceOption? _selectedSheetOption;
    public PlanSheetChoiceOption? SelectedSheetOption
    {
        get => _selectedSheetOption;
        set
        {
            if (_selectedSheetOption == value) return;
            _selectedSheetOption = value;
            OnPropertyChanged();
            UpdateTimeEstimate();
        }
    }

    public bool HasSelectedUnitEstimate => !string.IsNullOrWhiteSpace(_selectedUnitTimeText);

    // --- Шкала-оценка времени резки для текущего выбора (Заказ/Ведомость/Сборка/Лист) ---

    private string _selectedUnitTimeText = "";
    /// <summary>Текст под шкалой: "Оценка резки: 3ч 30м" или пояснение, почему данных нет.</summary>
    public string SelectedUnitTimeText
    {
        get => _selectedUnitTimeText;
        set { _selectedUnitTimeText = value; OnPropertyChanged(); OnPropertyChanged(nameof(HasSelectedUnitEstimate)); }
    }

    private double _selectedUnitTimeFraction;
    /// <summary>0..1 — заполнение шкалы относительно одной смены (8ч). Чисто наглядный
    /// ориентир, не ограничение: если резки на 14ч, шкала просто дойдёт до 100% и упрётся.</summary>
    public double SelectedUnitTimeFraction
    {
        get => _selectedUnitTimeFraction;
        set { _selectedUnitTimeFraction = value; OnPropertyChanged(); }
    }

    private void UpdateTimeEstimate()
    {
        if (string.IsNullOrEmpty(SelectedOrder))
        {
            SelectedUnitTimeText = "";
            SelectedUnitTimeFraction = 0;
            return;
        }

        TimeSpan? time = null;
        string scopeLabel;

        if (SelectedSheetOption != null && !SelectedSheetOption.IsAllSheets)
        {
            time = SelectedSheetOption.CuttingTime;
            scopeLabel = $"лист {SelectedSheetOption.Title}";
        }
        else if (!string.IsNullOrEmpty(SelectedProduct) && !string.IsNullOrEmpty(SelectedUnit))
        {
            time = SelectedSheetOption?.CuttingTime ?? FindCachedCuttingTime(SelectedOrder, SelectedProduct, SelectedUnit);
            scopeLabel = $"сборка «{SelectedUnit}»";
        }
        else if (!string.IsNullOrEmpty(SelectedProduct))
        {
            time = FindCachedCuttingTime(SelectedOrder, SelectedProduct, "");
            scopeLabel = $"ведомость «{SelectedProduct}»";
        }
        else
        {
            var ordNode = _cachedHierarchyTree.FirstOrDefault(o => string.Equals(o.Title, SelectedOrder, StringComparison.OrdinalIgnoreCase));
            time = ordNode?.PlasmaCuttingTime;
            scopeLabel = $"весь заказ «{SelectedOrder}»";
        }

        if (!time.HasValue || time.Value.TotalSeconds <= 0)
        {
            SelectedUnitTimeText = $"Выбрано: {scopeLabel} (точная трудоёмкость не указана)";
            SelectedUnitTimeFraction = 0;
            return;
        }

        SelectedUnitTimeText = $"Оценка резки ({scopeLabel}): {PlanScheduleService.FormatHours(time.Value.TotalHours)}";
        SelectedUnitTimeFraction = Math.Min(1.0, time.Value.TotalHours / 8.0);
    }

    private DateTimeOffset _plannedDate = DateTimeOffset.Now;
    public DateTimeOffset PlannedDate
    {
        get => _plannedDate;
        set { _plannedDate = value; OnPropertyChanged(); }
    }

    private int _selectedSheetIndex = 0;
    public int SelectedSheetIndex
    {
        get => _selectedSheetIndex;
        set { _selectedSheetIndex = value; OnPropertyChanged(); OnPropertyChanged(nameof(IsCustomSheet)); }
    }

    public bool IsCustomSheet => SelectedSheetIndex == 2;
    public double CustomWidth { get; set; } = 2000;
    public double CustomLength { get; set; } = 6000;

    private bool _isUrgent;
    public bool IsUrgent
    {
        get => _isUrgent;
        set
        {
            _isUrgent = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(ShowUrgentForm));
            if (value) { UrgentValidationError = ""; UrgentReasonMissing = false; }
        }
    }
    private string _reworkReason = "";
    /// <summary>Обязательное поле — без причины дорезку не поставить (см. AddUrgentRecut).
    /// Полноценное свойство (не auto-property), чтобы: 1) сброс после успешной постановки был
    /// виден в самом текстбоксе, 2) снимать подсветку "поле обязательно" как только начали
    /// писать, не дожидаясь повторного нажатия кнопки.</summary>
    public string ReworkReason
    {
        get => _reworkReason;
        set
        {
            _reworkReason = value;
            OnPropertyChanged();
            if (UrgentReasonMissing && !string.IsNullOrWhiteSpace(value)) UrgentReasonMissing = false;
        }
    }

    private bool _urgentReasonMissing;
    /// <summary>Подсветка поля "Причина дорезки" красным — включается только попыткой поставить
    /// дорезку с пустой причиной (AddUrgentRecut), а не сразу при открытии формы.</summary>
    public bool UrgentReasonMissing
    {
        get => _urgentReasonMissing;
        private set { _urgentReasonMissing = value; OnPropertyChanged(); }
    }

    private string _urgentValidationError = "";
    /// <summary>Причина, по которой "Добавить дорезку в план" ничего не сделала — раньше при
    /// невыполненном условии (например время оценки = 0) метод просто молча выходил, и техник
    /// не понимал, что вообще произошло. Теперь любой отказ объясняется текстом здесь.</summary>
    public string UrgentValidationError
    {
        get => _urgentValidationError;
        private set { _urgentValidationError = value; OnPropertyChanged(); OnPropertyChanged(nameof(HasUrgentValidationError)); }
    }
    public bool HasUrgentValidationError => !string.IsNullOrEmpty(UrgentValidationError);

    /// <summary>Форму срочной дорезки показываем только когда галочка включена — до этого
    /// момента поле причины/поиска детали технологу не нужны и только заняли бы место.</summary>
    public bool ShowUrgentForm => IsUrgent;

    // ------------------------------------------------------------------
    // Срочная дорезка: найти деталь по названию/чертежу (уже в ведомости, Details), указать
    // количество — время резки считается по заводской базе АДЖАН (CncCuttingNorms) через
    // марку стали + толщину этой детали, а суммарная длина реза берётся из самой ведомости
    // (то же поле Length, что и для генерации программ раскроя). Результат создаётся как
    // обычное "недорезанное" задание без единого сегмента — оно сразу попадает в правую
    // панель ("⚠ Недорезано") и дальше перетаскивается на день как любой другой остаток —
    // никакой отдельной плитки/логики дропа заводить не пришлось.
    // ------------------------------------------------------------------

    private string _urgentSearchText = "";
    public string UrgentSearchText
    {
        get => _urgentSearchText;
        set
        {
            if (_urgentSearchText == value) return;
            _urgentSearchText = value;
            OnPropertyChanged();
            ScheduleDebouncedUrgentSearch();
        }
    }

    public ObservableCollection<DetailSearchResult> UrgentSearchResults { get; set; } = new();

    private DetailSearchResult? _selectedUrgentPart;
    public DetailSearchResult? SelectedUrgentPart
    {
        get => _selectedUrgentPart;
        set
        {
            _selectedUrgentPart = value;
            // Подставляем в поле поиска именно то, что выбрали (а не то, что было напечатано
            // для поиска) — и убираем сам список результатов, он больше не нужен, пока выбор
            // не сброшен явно. Пишем в приватное поле напрямую (не через сеттер UrgentSearchText),
            // чтобы не запускать повторный SearchUrgentParts().
            _urgentSearchText = value?.Title ?? "";
            UrgentSearchResults.Clear();
            // Новая деталь — новая оценка: снимаем отметку "время введено вручную", чтобы для
            // неё снова подставилось расчётное предложение, а не время, оставшееся от прошлой.
            _urgentManualHoursOverridden = false;
            OnPropertyChanged(nameof(UrgentSearchText));
            OnPropertyChanged();
            OnPropertyChanged(nameof(HasSelectedUrgentPart));
            OnPropertyChanged(nameof(SelectedUrgentPartInfoText));
            LoadUrgentAmpOptions();
        }
    }

    public bool HasSelectedUrgentPart => SelectedUrgentPart != null;

    /// <summary>Марка стали в ведомости (Details.SteelGrade) хранится составной строкой вида
    /// "Лист г/к 4мм,09Г2С", а не чистым кодом марки — поэтому для поиска по базе АДЖАН
    /// (CncCuttingNorms, ключ — чистый код марки) её сначала нормализуем. Кэшируем результат
    /// здесь же, чтобы не искать по базе повторно ради одного только текста подсказки.</summary>
    private string? _matchedUrgentSteelGrade;

    public string SelectedUrgentPartInfoText
    {
        get
        {
            if (SelectedUrgentPart == null) return "";
            string gradeText = _matchedUrgentSteelGrade != null
                ? $"{SelectedUrgentPart.SteelGrade} → распознано как {_matchedUrgentSteelGrade}"
                : $"{SelectedUrgentPart.SteelGrade} (марка не распознана в базе АДЖАН — впишите время вручную)";
            return $"{gradeText}, {SelectedUrgentPart.Thickness:0.#} мм, длина реза 1 шт — {SelectedUrgentPart.LengthMm:0} мм";
        }
    }

    public ObservableCollection<CncNormOption> UrgentAmpOptions { get; set; } = new();

    private bool _hasUrgentAmpOptions;
    /// <summary>ObservableCollection.Count не биндится напрямую в IsVisible (нужен bool) —
    /// держим отдельный флаг, обновляемый вместе с самим списком.</summary>
    public bool HasUrgentAmpOptions
    {
        get => _hasUrgentAmpOptions;
        private set { _hasUrgentAmpOptions = value; OnPropertyChanged(); }
    }

    private CncNormOption? _selectedUrgentAmpOption;
    public CncNormOption? SelectedUrgentAmpOption
    {
        get => _selectedUrgentAmpOption;
        set { _selectedUrgentAmpOption = value; OnPropertyChanged(); RecomputeUrgentEstimate(); }
    }

    private int _urgentQuantity = 1;
    public int UrgentQuantity
    {
        get => _urgentQuantity;
        set { _urgentQuantity = Math.Max(1, value); OnPropertyChanged(); RecomputeUrgentEstimate(); }
    }

    /// <summary>Посчитанное по формуле время (в часах) — стартовое значение для
    /// UrgentManualHours. Реальная скорость реза на практике отличается от справочной (углы,
    /// качество листа и т.п.), поэтому это ВСЕГДА только предложение, которое технолог видит
    /// и может поправить перед постановкой — не скрытое и не жёстко фиксированное число.</summary>
    private double _urgentComputedHours;

    private double _urgentManualHours;
    /// <summary>Помечается true, как только технолог сам ввёл число в это поле — после этого
    /// RecomputeUrgentEstimate (срабатывает при смене количества/режима) больше не затирает
    /// ручной ввод автоматической подсказкой. Раньше затирал всегда, и ручное значение
    /// пропадало при первом же клике по стрелочке количества.</summary>
    private bool _urgentManualHoursOverridden;

    /// <summary>Итоговое время, которое реально уйдёт в план — предзаполняется расчётом
    /// (RecomputeUrgentEstimate), но технолог может скорректировать вручную перед постановкой,
    /// в том числе на несколько минут — минимум только МинPlaceableHours (6 минут), никакого
    /// дополнительного ограничения снизу нет.</summary>
    public double UrgentManualHours
    {
        get => _urgentManualHours;
        set { _urgentManualHours = Math.Max(0, value); _urgentManualHoursOverridden = true; OnPropertyChanged(); }
    }

    /// <summary>Подставляет предложенное расчётом время, не помечая его как "введённое вручную" —
    /// иначе последующий пересчёт (смена количества и т.п.) переставал бы обновлять подсказку
    /// даже пока технолог её ещё не трогал.</summary>
    private void ApplySuggestedManualHours(double hours)
    {
        _urgentManualHours = Math.Max(0, hours);
        OnPropertyChanged(nameof(UrgentManualHours));
    }

    public string UrgentEstimateText
    {
        get
        {
            if (SelectedUrgentPart == null) return "Сначала выберите деталь.";
            string overhead = $"+{PlanScheduleService.FormatHours(UrgentOverheadHours)} накладных (принести металл, убрать полуфабрикаты и т.п.)";
            if (SelectedUrgentAmpOption == null)
                return $"Нет данных резки в базе АДЖАН для этой марки/толщины — саму резку оценить не по чему, но время на постановку всё равно предложено ({overhead}). Поправьте вручную под фактическую резку.";
            double cuttingPart = Math.Max(0, _urgentComputedHours - UrgentOverheadHours);
            return $"Режим {SelectedUrgentAmpOption.AmpMode}: резка {PlanScheduleService.FormatHours(cuttingPart)} на {UrgentQuantity} шт. {overhead}. Итого {PlanScheduleService.FormatHours(_urgentComputedHours)} — можно поправить перед постановкой.";
        }
    }

    private void ScheduleDebouncedPoolFilter()
    {
        _poolSearchDebounceCts?.Cancel();
        var cts = new CancellationTokenSource();
        _poolSearchDebounceCts = cts;

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(140, cts.Token);
                if (cts.IsCancellationRequested) return;
                Dispatcher.UIThread.Post(() =>
                {
                    if (!cts.IsCancellationRequested)
                        RebuildPoolFromCache();
                });
            }
            catch (OperationCanceledException) { }
        });
    }

    private void ScheduleDebouncedUrgentSearch()
    {
        _urgentSearchDebounceCts?.Cancel();
        string q = (UrgentSearchText ?? "").Trim();
        if (q.Length < 2)
        {
            UrgentSearchResults.Clear();
            return;
        }

        var cts = new CancellationTokenSource();
        _urgentSearchDebounceCts = cts;

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(180, cts.Token);
                if (cts.IsCancellationRequested) return;
                var found = _dbService.SearchDetails(q);
                if (cts.IsCancellationRequested) return;
                Dispatcher.UIThread.Post(() =>
                {
                    if (cts.IsCancellationRequested) return;
                    UrgentSearchResults.Clear();
                    foreach (var r in found) UrgentSearchResults.Add(r);
                });
            }
            catch (OperationCanceledException) { }
        });
    }

    private void LoadUrgentAmpOptions()
    {
        UrgentAmpOptions.Clear();
        HasUrgentAmpOptions = false;
        SelectedUrgentAmpOption = null;
        _matchedUrgentSteelGrade = null;
        if (SelectedUrgentPart == null) return;

        // Details.SteelGrade — составная строка ("Лист г/к 4мм,09Г2С"), а не чистый код марки,
        // поэтому ищем среди известных базе АДЖАН марок ту, что входит в эту строку подстрокой
        // (см. DatabaseService.NormalizeSteelGradeForCncNorms).
        _matchedUrgentSteelGrade = _dbService.NormalizeSteelGradeForCncNorms(SelectedUrgentPart.SteelGrade);
        OnPropertyChanged(nameof(SelectedUrgentPartInfoText));

        if (_matchedUrgentSteelGrade != null)
        {
            foreach (var opt in _dbService.GetCncNormOptions(_matchedUrgentSteelGrade, SelectedUrgentPart.Thickness))
                UrgentAmpOptions.Add(opt);
        }
        HasUrgentAmpOptions = UrgentAmpOptions.Count > 0;

        // ПДО режим тока/газа сам не выбирает — на заводе это фиксированное правило по толщине
        // (2-8мм режут на 80А, 10-16мм на 130А, всё толще — на 260А), технологи знают это
        // наизусть, а тонкости самого резака им ни к чему. Поэтому вместо того чтобы отдавать
        // выбор в интерфейс, сразу подставляем вариант с "правильным" по этому правилу током;
        // если у конкретной марки в базе АДЖАН для него данных нет — берём ближайший найденный,
        // чтобы оценка времени всё равно была (технолог видит это по тексту UrgentEstimateText
        // и может поправить время вручную).
        string preferredAmp = PreferredAmpModeForThickness(SelectedUrgentPart.Thickness);
        SelectedUrgentAmpOption =
            UrgentAmpOptions.FirstOrDefault(o => o.AmpMode == preferredAmp && o.IsExactThickness)
            ?? UrgentAmpOptions.FirstOrDefault(o => o.AmpMode == preferredAmp)
            ?? UrgentAmpOptions.FirstOrDefault();
    }

    /// <summary>Заводское правило выбора тока плазмореза по толщине листа (не марке стали) —
    /// см. пояснение технолога: 2,3,4,6,8 мм режут на 80А; 10,12,14,16 мм — на 130А; толще —
    /// на 260А. Ток именно по толщине один и тот же независимо от марки стали.</summary>
    private static string PreferredAmpModeForThickness(double thicknessMm)
    {
        if (thicknessMm <= 8.01) return "80A";
        if (thicknessMm <= 16.01) return "130A";
        return "260A";
    }

    private void RecomputeUrgentEstimate()
    {
        if (SelectedUrgentPart == null)
        {
            _urgentComputedHours = 0;
            OnPropertyChanged(nameof(UrgentEstimateText));
            return;
        }

        double cuttingHoursPerPart = 0;
        double pierceHoursPerPart = 0;
        if (SelectedUrgentAmpOption != null)
        {
            double speedMmPerHour = SelectedUrgentAmpOption.CuttingSpeedMmPerMin * 60.0;
            cuttingHoursPerPart = speedMmPerHour > 0 ? SelectedUrgentPart.LengthMm / speedMmPerHour : 0;
            pierceHoursPerPart = SelectedUrgentAmpOption.PiercingTimeSec / 3600.0;
        }

        // Накладную часть (UrgentOverheadHours) прибавляем ВСЕГДА, даже если резки по базе
        // АДЖАН для этой марки/толщины нет вообще — тогда это единственная часть оценки, но
        // хотя бы не 0, и добавить дорезку можно, сразу же поправив время вручную под реальную
        // резку.
        _urgentComputedHours = (cuttingHoursPerPart + pierceHoursPerPart) * UrgentQuantity + UrgentOverheadHours;

        // Не затираем ручной ввод технолога: подсказку обновляем автоматически только пока он
        // её ещё не трогал (см. _urgentManualHoursOverridden).
        if (!_urgentManualHoursOverridden)
            ApplySuggestedManualHours(Math.Round(_urgentComputedHours, 2));

        OnPropertyChanged(nameof(UrgentEstimateText));
    }

    /// <summary>Ставит срочную дорезку в план — не на конкретный день, а сразу "недорезанным
    /// остатком" в правую панель (ManualNormSeconds = введённое/посчитанное время, сегментов
    /// по дням ещё нет), откуда ПДО перетаскивает её на нужный день точно так же, как любой
    /// другой остаток — со всеми уже существующими проверками вместимости/17:00.</summary>
    public void AddUrgentRecut()
    {
        // Раньше при невыполненном условии метод просто молча выходил — снаружи это выглядело
        // как "кнопка не работает" (см. отчёт технолога). Теперь каждый отказ объясняется в
        // UrgentValidationError, а недостающая причина ещё и подсвечивает своё поле.
        UrgentValidationError = "";
        UrgentReasonMissing = false;

        if (SelectedUrgentPart == null)
        {
            UrgentValidationError = "Сначала выберите деталь из списка.";
            return;
        }
        if (string.IsNullOrWhiteSpace(ReworkReason))
        {
            UrgentReasonMissing = true;
            UrgentValidationError = "Укажите причину дорезки — поле обязательно.";
            return;
        }
        if (UrgentManualHours < MinPlaceableHours)
        {
            UrgentValidationError = "Итоговое время должно быть больше 0 — если расчёт не подставился, впишите время вручную.";
            return;
        }

        string sheetFormat = SelectedSheetIndex switch
        {
            0 => "1500 x 6000 мм",
            1 => "2000 x 6000 мм",
            _ => $"{CustomWidth} x {CustomLength} мм"
        };

        var entry = new PlanEntry
        {
            OrderName = string.IsNullOrEmpty(SelectedUrgentPart.OrderName) ? "Срочная дорезка" : SelectedUrgentPart.OrderName,
            ProductName = string.IsNullOrEmpty(SelectedUrgentPart.ProductName) ? "Срочная дорезка" : SelectedUrgentPart.ProductName,
            UnitName = $"{SelectedUrgentPart.Title} ×{UrgentQuantity}",
            PlannedDate = DateTimeOffset.Now,
            SheetFormat = sheetFormat,
            IsUrgent = true,
            Comment = string.IsNullOrWhiteSpace(ReworkReason) ? "Срочная дорезка" : ReworkReason,
            ManualNormSeconds = UrgentManualHours * 3600.0,
            IsNormalPlan = false
        };

        MarkLocalWriteSuppression();
        _dbService.SavePlanEntry(entry);
        AuditLogService.Log("План", "Срочная дорезка", $"{entry.OrderName} / {entry.UnitName} ({UrgentManualHours:0.##} ч) — {entry.Comment}");
        NotificationService.Publish(
            new[] { "Technologist", "Master", "Admin" },
            "План",
            "Срочная дорезка / брак",
            $"{entry.OrderName} / {entry.UnitName} ({UrgentManualHours:0.##} ч) — {entry.Comment}",
            navigatePage: "NestingManage",
            severity: "Warning");

        // Сброс формы — деталь/количество были для ЭТОЙ дорезки, следующую вводим с нуля.
        // SelectedUrgentPart = null уже сам чистит текст поиска/список результатов (см. сеттер).
        SelectedUrgentPart = null;
        UrgentQuantity = 1;
        ReworkReason = "";
        UrgentValidationError = "";
        UrgentReasonMissing = false;
        // Сворачиваем форму галочки — дорезка уже ушла в правую панель "⚠ Недорезано",
        // держать форму открытой значило бы рисковать случайно поставить вторую дорезку.
        IsUrgent = false;

        _ = RefreshAllAsync(reloadHierarchy: false);
    }

    public PlanViewModel()
    {
        _dbService = new DatabaseService();
        EnsureTimelineColumnsCreated();
        SubscribeWeakToDatabaseUpdates(this);

        // Первый запуск: инициализацию таблиц и загрузку всех данных выполняем полностью в фоне,
        // чтобы переход на вкладку "План" происходил мгновенно и без фриза окна.
        _ = Task.Run(() => _dbService.InitPlanTable());
        _ = RefreshAllAsync(reloadHierarchy: true);
    }

    /// <summary>
    /// Постоянная слабая подписка PlanViewModel на изменения БД — работает даже тогда, когда пользователь
    /// переключился на вкладку "Настройки" (очистка БД / загрузка ведомостей), поэтому кэш заказов в "Плане"
    /// никогда не остаётся устаревшим и при этом не удерживает старый экземпляр VM при перелогине.
    /// </summary>
    private static void SubscribeWeakToDatabaseUpdates(PlanViewModel instance)
    {
        var weakRef = new WeakReference<PlanViewModel>(instance);
        Action<string>? handler = null;
        handler = tableName =>
        {
            if (!weakRef.TryGetTarget(out var vm))
            {
                if (handler != null)
                    DatabaseService.OnDatabaseUpdated -= handler;
                return;
            }

            if (tableName.Equals("plannedtasks", StringComparison.OrdinalIgnoreCase) ||
                tableName.Equals("details", StringComparison.OrdinalIgnoreCase) ||
                tableName.Equals("plantasksegments", StringComparison.OrdinalIgnoreCase) ||
                tableName.Equals("unitlabornorms", StringComparison.OrdinalIgnoreCase) ||
                tableName.Equals("plandaysettings", StringComparison.OrdinalIgnoreCase) ||
                tableName.Equals("manual_cut_approvals", StringComparison.OrdinalIgnoreCase))
            {
                vm.HandleExternalDatabaseNotification(tableName);
            }
        };
        DatabaseService.OnDatabaseUpdated += handler;
    }

    private void MarkLocalWriteSuppression()
    {
        Interlocked.Exchange(ref _suppressExternalNotifyUntilTicks, DateTime.UtcNow.AddMilliseconds(750).Ticks);
    }

    private bool _needsRefreshOnActivate;

    public override void OnTabActivated()
    {
        if (_needsRefreshOnActivate)
        {
            _needsRefreshOnActivate = false;
            bool needHierarchy = Interlocked.Read(ref _hierarchyDirtyStamp) > Interlocked.Read(ref _hierarchyLoadedStamp);
            _ = RefreshAllAsync(reloadHierarchy: needHierarchy);
        }
    }

    public void HandleExternalDatabaseNotification(string tableName)
    {
        bool affectsHierarchy = tableName.Equals("details", StringComparison.OrdinalIgnoreCase)
                             || tableName.Equals("unitlabornorms", StringComparison.OrdinalIgnoreCase);

        if (affectsHierarchy)
            Interlocked.Increment(ref _hierarchyDirtyStamp);

        // Если вкладка «План» сейчас неактивна — просто запоминаем, что нужно обновиться при переходе,
        // чтобы не нагружать UI-поток и не вызывать мерцание на других вкладках.
        if (!IsActiveTab)
        {
            _needsRefreshOnActivate = true;
            return;
        }

        // Если это собственное эхо от только что выполненной нами же записи — пропускаем,
        // т.к. локальный RefreshAllAsync уже запущен (для изменений Details/UnitLaborNorms не подавляем никогда).
        if (!affectsHierarchy && DateTime.UtcNow.Ticks < Interlocked.Read(ref _suppressExternalNotifyUntilTicks))
            return;

        _notifyRefreshDebounceCts?.Cancel();
        var cts = new CancellationTokenSource();
        _notifyRefreshDebounceCts = cts;

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(180, cts.Token);
                if (cts.IsCancellationRequested) return;
                bool needHierarchy = Interlocked.Read(ref _hierarchyDirtyStamp) > Interlocked.Read(ref _hierarchyLoadedStamp);
                await RefreshAllAsync(reloadHierarchy: needHierarchy);
            }
            catch (OperationCanceledException) { }
        });
    }

    private void EnsureTimelineColumnsCreated()
    {
        int expectedCount = IsSingleDayMode ? 1 : TimelineDayCount;
        double colWidth = IsSingleDayMode ? 620.0 : 220.0;
        double pph = IsSingleDayMode ? SingleDayPixelsPerHour : PlanScheduleService.PixelsPerHour;
        DateTime startDate = IsSingleDayMode ? FocusedDayDate : TimelineStartDate;

        if (TimelineDays.Count != expectedCount)
        {
            TimelineDays.Clear();
            for (int i = 0; i < expectedCount; i++)
            {
                var col = new DayColumnViewModel
                {
                    Date = startDate.AddDays(i),
                    ColumnWidth = colWidth,
                    PixelsPerHour = pph,
                    IsSingleDayMode = IsSingleDayMode
                };
                WireColumnCallbacks(col);
                TimelineDays.Add(col);
            }
            FocusedDayColumn = IsSingleDayMode ? TimelineDays.FirstOrDefault() : null;
            return;
        }

        for (int i = 0; i < expectedCount; i++)
        {
            var col = TimelineDays[i];
            col.Date = startDate.AddDays(i);
            col.ColumnWidth = colWidth;
            col.PixelsPerHour = pph;
            col.IsSingleDayMode = IsSingleDayMode;
        }
        FocusedDayColumn = IsSingleDayMode ? TimelineDays.FirstOrDefault() : null;
    }

    private void WireColumnCallbacks(DayColumnViewModel column)
    {
        column.ReorderRequested = taskIds => ReorderWithinDay(column.Date, taskIds);
        column.ResizeRequested = (taskId, newDuration) => ResizeSegment(taskId, column.Date, newDuration);
        column.PoolItemDropped = (orderName, productName, unitName, targetTh, targetSteel) =>
            AddPoolItemToPlanOnDate(orderName, productName, unitName, column.Date, targetTh, targetSteel);
        column.LeftoverDropped = taskId => AddLeftoverToDate(taskId, column.Date);
        column.MoveTileRequested = (taskId, fromDate, toDate) => MoveSegmentToDay(taskId, fromDate, toDate);
        column.RemoveFromDayRequested = taskId => RemoveSegmentFromDay(taskId, column.Date);
        column.RemoveManyFromDayRequested = taskIds => RemoveSegmentsFromDay(taskIds, column.Date);
        column.ToggleShift2Requested = () => ToggleShift2(column.Date);
        column.OpenSingleDayRequested = d => OpenSingleDay(d);
        column.ZoomChangedRequested = pph =>
        {
            _singleDayPixelsPerHour = Math.Clamp(pph, 60.0, 600.0);
            OnPropertyChanged(nameof(SingleDayPixelsPerHour));
        };
        column.RequestManualCutRequested = taskId => SubmitManualCutRequestForTask(taskId);
    }

    public void RefreshAll() =>
        _ = RefreshAllAsync(reloadHierarchy: Interlocked.Read(ref _hierarchyDirtyStamp) > Interlocked.Read(ref _hierarchyLoadedStamp));

    public async Task RefreshAllAsync(bool reloadHierarchy = false)
    {
        if (reloadHierarchy)
            Interlocked.Increment(ref _hierarchyDirtyStamp);

        int myVersion = Interlocked.Increment(ref _refreshVersion);
        bool singleDay = IsSingleDayMode;
        DateTime startDate = singleDay ? FocusedDayDate : TimelineStartDate;
        int dayCount = singleDay ? 1 : TimelineDayCount;
        long targetHierarchyStamp = Interlocked.Read(ref _hierarchyDirtyStamp);
        bool fetchHierarchy = targetHierarchyStamp > Interlocked.Read(ref _hierarchyLoadedStamp);

        var snapshotData = await Task.Run(() =>
        {
            List<StatementItem>? hierarchy = fetchHierarchy ? _dbService.GetPlanHierarchySummaryFromDb() : null;
            var plannedKeys = PlanQueryService.GetPlannedKeys();
            var approvedManual = PlanQueryService.GetManualCutKeysByStatus("Approved");
            var pendingManual = PlanQueryService.GetManualCutKeysByStatus("Pending");
            var pendingCount = _dbService.GetManualCutApprovals("Pending").Count;
            var leftovers = _dbService.GetLeftoverTasks();
            var timelineSnap = _dbService.GetTimelineWindowSnapshot(startDate, dayCount);
            var planTreeNodes = _dbService.GetPlanTreeFromDb();
            return (hierarchy, plannedKeys, approvedManual, pendingManual, pendingCount, leftovers, timelineSnap, planTreeNodes);
        });

        void ApplySnapshot()
        {
            if (myVersion != _refreshVersion) return;

            if (snapshotData.hierarchy != null)
            {
                _cachedHierarchyTree = snapshotData.hierarchy;
                Interlocked.Exchange(ref _hierarchyLoadedStamp, targetHierarchyStamp);

                if (_cachedHierarchyTree.Count == 0)
                {
                    _expandedOrdersState.Clear();
                    _expandedProductsState.Clear();
                    _expandedUnitsState.Clear();
                    UrgentSearchResults.Clear();
                    SelectedUrgentPart = null;
                    ShowOrderInspector = false;
                }
            }
            _cachedPlannedKeys = snapshotData.plannedKeys;
            _cachedManualCutApprovedKeys = snapshotData.approvedManual;
            _cachedManualCutPendingKeys = snapshotData.pendingManual;
            PendingManualCutCount = snapshotData.pendingCount;
            _cachedLeftovers = snapshotData.leftovers;

            ApplyPlanTreeNodes(snapshotData.planTreeNodes);
            ApplyTimelineSnapshot(startDate, snapshotData.timelineSnap);
            LoadInitialDataFromCache();
            RebuildPoolFromCache();
        }

        if (Avalonia.Application.Current != null)
            await Dispatcher.UIThread.InvokeAsync(ApplySnapshot);
        else
            ApplySnapshot();
    }

    public void RefreshPlanTree()
    {
        _ = Task.Run(() =>
        {
            var nodes = _dbService.GetPlanTreeFromDb();
            Dispatcher.UIThread.Post(() => ApplyPlanTreeNodes(nodes));
        });
    }

    private void ApplyPlanTreeNodes(IReadOnlyCollection<PlanTreeNode> nodes)
    {
        PlanTree.Clear();
        foreach (var node in nodes)
            PlanTree.Add(node);
    }

    public void RefreshTimeline() => _ = RefreshTimelineAsync();

    public async Task RefreshTimelineAsync()
    {
        bool singleDay = IsSingleDayMode;
        DateTime startDate = singleDay ? FocusedDayDate : TimelineStartDate;
        int dayCount = singleDay ? 1 : TimelineDayCount;
        var snap = await Task.Run(() => _dbService.GetTimelineWindowSnapshot(startDate, dayCount));
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            DateTime expected = IsSingleDayMode ? FocusedDayDate : TimelineStartDate;
            if (startDate == expected && singleDay == IsSingleDayMode)
                ApplyTimelineSnapshot(startDate, snap);
        });
    }

    private void ApplyTimelineSnapshot(DateTime startDate, TimelineWindowSnapshot snap)
    {
        EnsureTimelineColumnsCreated();
        int dayCount = IsSingleDayMode ? 1 : TimelineDayCount;

        for (int i = 0; i < dayCount; i++)
        {
            var date = startDate.AddDays(i).Date;
            var column = TimelineDays[i];
            column.Date = date;
            column.Shift2Enabled = snap.Shift2Dates.Contains(date);

            var segments = snap.SegmentsByDate.TryGetValue(date, out var list)
                ? list
                : new List<DaySegmentInfo>();

            var tiles = new List<DayTileViewModel>(segments.Count);
            foreach (var seg in segments)
            {
                string sheetSuffix = DatabaseService.FormatTargetSheetSuffix(seg.TargetThickness, seg.TargetSteelGrade);
                string title = string.IsNullOrEmpty(seg.UnitName) || seg.UnitName == "Весь узел"
                    ? $"{seg.OrderName} / {seg.ProductName}{sheetSuffix}"
                    : $"{seg.OrderName} / {seg.ProductName} / {seg.UnitName}{sheetSuffix}";

                var tile = new DayTileViewModel
                {
                    TaskId = seg.TaskId,
                    Title = title,
                    IsUrgent = seg.IsUrgent,
                    Duration = seg.Allocated,
                    PixelsPerHour = column.PixelsPerHour
                };

                if (seg.NormSeconds.HasValue && seg.NormSeconds.Value > 0)
                {
                    double otherDaysSec = Math.Max(0, seg.TotalAllocatedAllDaysSeconds - seg.Allocated.TotalSeconds);
                    tile.MaxTotalNormHours = Math.Max(0, (seg.NormSeconds.Value - otherDaysSec) / 3600.0);
                }

                tiles.Add(tile);
            }

            PlanScheduleService.ComputeSchedule(date, tiles);
            column.OccupiedHours = tiles.Sum(t => t.Duration.TotalHours);
            column.ReplaceTilesBatch(tiles);
        }
    }

    /// <summary>
    /// Сохраняет новый визуальный порядок плиток внутри одного дня (свободный drag-and-drop
    /// перетаскивания плитки в другое место в той же колонке) и пересчитывает Start/End всех
    /// плиток дня заново.
    /// </summary>
    public void ReorderWithinDay(DateTime date, List<int> taskIdsInNewOrder)
    {
        MarkLocalWriteSuppression();
        var col = TimelineDays.FirstOrDefault(c => c.Date.Date == date.Date);
        if (col != null)
        {
            var reordered = taskIdsInNewOrder
                .Select(id => col.Tiles.FirstOrDefault(t => t.TaskId == id))
                .Where(t => t != null)
                .Cast<DayTileViewModel>()
                .ToList();
            if (reordered.Count == col.Tiles.Count)
            {
                PlanScheduleService.ComputeSchedule(date, reordered);
                col.ReplaceTilesBatch(reordered);
            }
        }

        _ = Task.Run(() => _dbService.SetSegmentSortOrders(date, taskIdsInNewOrder));
    }

    /// <summary>
    /// Ручное изменение длительности плитки перетаскиванием нижнего края. Сжатие просто
    /// уменьшает время на ЭТОТ день — освободившееся время НИКУДА автоматически не
    /// перекладывается: оно становится недорезанным остатком в правой панели, и ПДО сам
    /// решает, на какой день его перетащить дальше (см. GetLeftoverTasks). Растягивание
    /// ограничено свободным местом ЭТОГО дня (вместимость минус то, что уже занято другими
    /// заданиями) — "одолжить" время у соседних дней больше нельзя.
    /// </summary>
    public void ResizeSegment(int taskId, DateTime date, TimeSpan newDuration)
    {
        if (taskId <= 0 || newDuration < TimeSpan.Zero) return;

        MarkLocalWriteSuppression();
        _ = Task.Run(async () =>
        {
            var existing = _dbService.GetTaskSegments(taskId);
            if (!existing.Any(s => s.Date.Date == date.Date)) return;

            double capacity = GetDayCapacityHours(date);
            double occupiedOther = GetDayOccupiedHoursExcluding(date, taskId);
            double maxByDay = Math.Max(0, capacity - occupiedOther);

            double maxByNorm = double.MaxValue;
            var norm = _dbService.GetTaskLaborNorm(taskId);
            if (norm.HasValue)
            {
                double allocatedOtherDays = existing.Where(s => s.Date.Date != date.Date).Sum(s => s.Duration.TotalHours);
                maxByNorm = Math.Max(0, norm.Value.TotalHours - allocatedOtherDays);
            }

            double maxAllowed = Math.Min(maxByDay, maxByNorm);
            var clampedDuration = TimeSpan.FromHours(Math.Min(newDuration.TotalHours, maxAllowed));

            var current = existing.First(s => s.Date.Date == date.Date);
            if (clampedDuration == current.Duration) return;

            var updated = existing
                .Select(s => s.Date.Date == date.Date ? (s.Date, Duration: clampedDuration) : s)
                .Where(s => s.Duration > TimeSpan.Zero)
                .ToList();

            if (updated.Count == 0)
            {
                _dbService.SetTaskSegments(taskId, updated);
                _dbService.DeletePlannedTask(taskId);
                AuditLogService.Log("План", "Снятие с плана", $"Задание ID {taskId} сжато до 0 на {date:dd.MM.yyyy}");
            }
            else
            {
                _dbService.SetTaskSegments(taskId, updated);
                AuditLogService.Log("План", "Изменение длительности", $"Задание ID {taskId} на {date:dd.MM.yyyy}: {clampedDuration.TotalHours:0.##} ч");
            }

            await RefreshAllAsync(reloadHierarchy: false);
        });
    }

    // ------------------------------------------------------------------
    // Списки выбора и кэшированное построение правой панели "Не запланировано"
    // ------------------------------------------------------------------

    private void LoadInitialDataFromCache()
    {
        var tree = _cachedHierarchyTree;
        var planned = _cachedPlannedKeys;
        string? prevOrder = SelectedOrder;
        string? prevProduct = SelectedProduct;
        string? prevUnit = SelectedUnit;

        Orders.Clear();
        foreach (var item in tree)
        {
            if (PlanQueryService.IsPlanned(planned, item.Title)) continue;

            bool hasAvailableProduct = item.Children.Any(p =>
                !PlanQueryService.IsPlanned(planned, item.Title, p.Title) && !AllUnitsPlanned(planned, item.Title, p));

            if (!hasAvailableProduct) continue;
            Orders.Add(item.Title);
        }

        if (!string.IsNullOrEmpty(prevOrder) && Orders.Contains(prevOrder))
        {
            _selectedOrder = prevOrder;
            LoadProductsForOrder();
            if (!string.IsNullOrEmpty(prevProduct) && Products.Contains(prevProduct))
            {
                _selectedProduct = prevProduct;
                OnPropertyChanged(nameof(SelectedProduct));
                LoadUnitsForProduct();
                if (!string.IsNullOrEmpty(prevUnit) && Units.Contains(prevUnit))
                {
                    _selectedUnit = prevUnit;
                    OnPropertyChanged(nameof(SelectedUnit));
                    LoadSheetsForUnit();
                }
            }
            RebuildSelectedOrderBrowserTree();
            UpdateTimeEstimate();
        }
        else if (!string.IsNullOrEmpty(prevOrder))
        {
            SelectedOrder = null;
        }
    }

    private void LoadProductsForOrder()
    {
        Products.Clear();
        Units.Clear();
        SheetOptions.Clear();
        _selectedProduct = null;
        _selectedUnit = null;
        _selectedSheetOption = null;
        OnPropertyChanged(nameof(SelectedProduct));
        OnPropertyChanged(nameof(SelectedUnit));
        OnPropertyChanged(nameof(SelectedSheetOption));

        if (string.IsNullOrEmpty(SelectedOrder)) return;

        var tree = _cachedHierarchyTree;
        var planned = _cachedPlannedKeys;

        var orderNode = tree.FirstOrDefault(x => x.Title == SelectedOrder);
        if (orderNode != null)
        {
            foreach (var child in orderNode.Children)
            {
                if (PlanQueryService.IsPlanned(planned, SelectedOrder, child.Title)) continue;
                if (AllUnitsPlanned(planned, SelectedOrder, child)) continue;

                Products.Add(child.Title);
            }
        }
    }

    private void LoadUnitsForProduct()
    {
        Units.Clear();
        SheetOptions.Clear();
        _selectedUnit = null;
        _selectedSheetOption = null;
        OnPropertyChanged(nameof(SelectedUnit));
        OnPropertyChanged(nameof(SelectedSheetOption));

        if (string.IsNullOrEmpty(SelectedOrder) || string.IsNullOrEmpty(SelectedProduct)) return;

        var tree = _cachedHierarchyTree;
        var planned = _cachedPlannedKeys;

        var orderNode = tree.FirstOrDefault(x => x.Title == SelectedOrder);
        var productNode = orderNode?.Children.FirstOrDefault(x => x.Title == SelectedProduct);

        if (productNode != null)
        {
            foreach (var child in productNode.Children)
            {
                if (IsUnitFullyPlanned(planned, SelectedOrder, SelectedProduct, child)) continue;
                Units.Add(child.Title);
            }
        }
    }

    private void LoadSheetsForUnit()
    {
        SheetOptions.Clear();
        _selectedSheetOption = null;
        OnPropertyChanged(nameof(SelectedSheetOption));

        if (string.IsNullOrEmpty(SelectedOrder) || string.IsNullOrEmpty(SelectedProduct) || string.IsNullOrEmpty(SelectedUnit))
            return;

        var planned = _cachedPlannedKeys;
        var orderNode = _cachedHierarchyTree.FirstOrDefault(x => x.Title == SelectedOrder);
        var productNode = orderNode?.Children.FirstOrDefault(x => x.Title == SelectedProduct);
        var unitNode = productNode?.Children.FirstOrDefault(x => x.Title == SelectedUnit);
        if (unitNode == null) return;

        var unplannedSheets = unitNode.Children
            .Where(s => !PlanQueryService.IsSheetPlanned(planned, SelectedOrder, SelectedProduct, SelectedUnit, s.Thickness, s.SteelGrade))
            .ToList();

        double remSec = unplannedSheets.Where(s => s.PlasmaCuttingTime.HasValue).Sum(s => s.PlasmaCuttingTime!.Value.TotalSeconds);
        TimeSpan? allRemTime = remSec > 0 ? TimeSpan.FromSeconds(remSec) : unitNode.PlasmaCuttingTime;
        string allLabel = unplannedSheets.Count > 0 && unplannedSheets.Count < unitNode.Children.Count
            ? $"Все оставшиеся листы ({unplannedSheets.Count} из {unitNode.Children.Count})"
            : "Вся сборочная единица целиком";

        var allOpt = new PlanSheetChoiceOption
        {
            Title = allRemTime.HasValue ? $"{allLabel} — {PlanScheduleService.FormatHours(allRemTime.Value.TotalHours)}" : allLabel,
            CuttingTime = allRemTime
        };
        SheetOptions.Add(allOpt);

        foreach (var sh in unplannedSheets)
        {
            double.TryParse(sh.Thickness.Replace(',', '.'),
                System.Globalization.NumberStyles.Any,
                System.Globalization.CultureInfo.InvariantCulture,
                out double thVal);

            string timePart = sh.PlasmaCuttingTime.HasValue
                ? $" — {PlanScheduleService.FormatHours(sh.PlasmaCuttingTime.Value.TotalHours)}"
                : "";
            SheetOptions.Add(new PlanSheetChoiceOption
            {
                Title = $"{sh.Title}{timePart}",
                TargetThickness = thVal,
                TargetSteelGrade = sh.SteelGrade,
                CuttingTime = sh.PlasmaCuttingTime
            });
        }

        SelectedSheetOption = allOpt;
    }

    /// <summary>
    /// Строит широкое и наглядное дерево состава выбранного заказа (Ведомости -> Сборочные единицы -> Листы с их статусом в плане),
    /// чтобы ПДО сразу видел, что именно лежит внутри заказа и что уже запланировано, не роясь в узкой боковой колонке.
    /// </summary>
    private void RebuildSelectedOrderBrowserTree()
    {
        SelectedOrderBrowserTree.Clear();
        if (string.IsNullOrEmpty(SelectedOrder)) return;

        var planned = _cachedPlannedKeys;
        var manualApproved = _cachedManualCutApprovedKeys;
        var manualPending = _cachedManualCutPendingKeys;
        var orderNode = _cachedHierarchyTree.FirstOrDefault(x => string.Equals(x.Title, SelectedOrder, StringComparison.OrdinalIgnoreCase));
        if (orderNode == null) return;

        foreach (var prod in orderNode.Children)
        {
            bool prodDone = PlanQueryService.IsPlanned(planned, orderNode.Title, prod.Title) || AllUnitsPlanned(planned, orderNode.Title, prod);
            var prodClone = new StatementItem
            {
                Title = prodDone ? $"✅ {prod.Title} (в плане)" : prod.Title,
                OrderName = orderNode.Title,
                ProductName = prod.Title,
                Icon = "📋",
                IsGroup = true,
                IsExpanded = true,
                PlasmaCuttingTime = prod.PlasmaCuttingTime
            };

            foreach (var unit in prod.Children)
            {
                bool unitApproved = PlanQueryService.IsPlanned(manualApproved, orderNode.Title, prod.Title, unit.Title);
                bool unitPending = PlanQueryService.IsPlanned(manualPending, orderNode.Title, prod.Title, unit.Title);
                bool unitDone = IsUnitFullyPlanned(planned, orderNode.Title, prod.Title, unit);
                string unitTitle = unitApproved
                    ? $"✂ {unit.Title} (вырезано без УП, подтв. мастером)"
                    : unitPending
                        ? $"⏳ {unit.Title} (на согласовании у мастера)"
                        : (unitDone ? $"✅ {unit.Title} (в плане)" : unit.Title);
                var unitClone = new StatementItem
                {
                    Title = unitTitle,
                    OrderName = orderNode.Title,
                    ProductName = prod.Title,
                    UnitName = unit.Title,
                    Icon = "🧩",
                    IsGroup = true,
                    IsExpanded = false,
                    PlasmaCuttingTime = unit.PlasmaCuttingTime
                };

                foreach (var sh in unit.Children)
                {
                    bool shApproved = PlanQueryService.IsSheetPlanned(manualApproved, orderNode.Title, prod.Title, unit.Title, sh.Thickness, sh.SteelGrade);
                    bool shPending = PlanQueryService.IsSheetPlanned(manualPending, orderNode.Title, prod.Title, unit.Title, sh.Thickness, sh.SteelGrade);
                    bool shDone = PlanQueryService.IsSheetPlanned(planned, orderNode.Title, prod.Title, unit.Title, sh.Thickness, sh.SteelGrade);
                    string shTitle = shApproved
                        ? $"✂ {sh.Title} (вырезано без УП)"
                        : shPending
                            ? $"⏳ {sh.Title} (ожидает мастера)"
                            : (shDone ? $"✅ {sh.Title} (в плане)" : sh.Title);
                    unitClone.Children.Add(new StatementItem
                    {
                        Title = shTitle,
                        OrderName = orderNode.Title,
                        ProductName = prod.Title,
                        UnitName = unit.Title,
                        Thickness = sh.Thickness,
                        SteelGrade = sh.SteelGrade,
                        Icon = "📄",
                        IsGroup = false,
                        PlasmaCuttingTime = sh.PlasmaCuttingTime
                    });
                }

                prodClone.Children.Add(unitClone);
            }

            SelectedOrderBrowserTree.Add(prodClone);
        }
    }

    public void SelectNodeFromOrderBrowser(StatementItem? node)
    {
        if (node == null || string.IsNullOrEmpty(node.OrderName)) return;

        if (SelectedOrder != node.OrderName && Orders.Contains(node.OrderName))
            SelectedOrder = node.OrderName;

        if (!string.IsNullOrEmpty(node.ProductName) && Products.Contains(node.ProductName))
            SelectedProduct = node.ProductName;

        if (!string.IsNullOrEmpty(node.UnitName) && Units.Contains(node.UnitName))
            SelectedUnit = node.UnitName;

        if (!string.IsNullOrEmpty(node.Thickness) && double.TryParse(
                node.Thickness.Replace(',', '.'),
                System.Globalization.NumberStyles.Any,
                System.Globalization.CultureInfo.InvariantCulture,
                out double th) && th > 0)
        {
            var matchOpt = SheetOptions.FirstOrDefault(o =>
                o.TargetThickness.HasValue
                && Math.Abs(o.TargetThickness.Value - th) <= 0.05
                && string.Equals((o.TargetSteelGrade ?? "").Trim(), (node.SteelGrade ?? "").Trim(), StringComparison.OrdinalIgnoreCase));
            if (matchOpt != null)
                SelectedSheetOption = matchOpt;
        }
    }

    private static bool IsUnitFullyPlanned(HashSet<string> planned, string order, string product, StatementItem unitNode)
    {
        if (PlanQueryService.IsPlanned(planned, order, product, unitNode.Title)) return true;
        if (unitNode.Children.Count == 0) return false;
        return unitNode.Children.All(s =>
            PlanQueryService.IsSheetPlanned(planned, order, product, unitNode.Title, s.Thickness, s.SteelGrade));
    }

    /// <summary>Все узлы изделия уже стоят в плане (целиком или полистово) -> изделие считается полностью выставленным.</summary>
    private static bool AllUnitsPlanned(HashSet<string> planned, string order, StatementItem productNode)
    {
        if (productNode.Children.Count == 0) return false;

        return productNode.Children.All(u => IsUnitFullyPlanned(planned, order, productNode.Title, u));
    }

    private TimeSpan? FindCachedCuttingTime(string orderName, string productName, string unitName)
    {
        var orderNode = _cachedHierarchyTree.FirstOrDefault(o => string.Equals(o.Title, orderName, StringComparison.OrdinalIgnoreCase));
        if (orderNode == null) return null;

        var prodNode = orderNode.Children.FirstOrDefault(p => string.Equals(p.Title, productName, StringComparison.OrdinalIgnoreCase));
        if (prodNode == null) return null;

        if (string.IsNullOrWhiteSpace(unitName) || unitName.Equals("Весь узел", StringComparison.OrdinalIgnoreCase))
            return prodNode.PlasmaCuttingTime;

        var unitNode = prodNode.Children.FirstOrDefault(u => string.Equals(u.Title, unitName, StringComparison.OrdinalIgnoreCase));
        return unitNode?.PlasmaCuttingTime;
    }

    /// <summary>
    /// Мгновенно перестраивает правую панель "Не запланировано" из оперативного кэша в памяти
    /// с 4 уровнями дробления: Папка -> Ведомость -> Сборочная единица -> Лист (толщина + марка стали).
    /// Если у сборочной единицы часть листов уже запланирована (напр. 4мм), она остаётся в пуле
    /// с оставшимися незапланированными листами и обновлённым временем остатка.
    /// </summary>
    private void RebuildPoolFromCache()
    {
        var tree = _cachedHierarchyTree;
        var planned = _cachedPlannedKeys;
        string filter = (PoolSearchText ?? "").Trim();
        bool hasFilter = filter.Length > 0;

        var newOrders = new List<PlanPoolOrderGroup>();
        foreach (var orderItem in tree)
        {
            if (PlanQueryService.IsPlanned(planned, orderItem.Title)) continue;

            bool orderMatches = !hasFilter || orderItem.Title.Contains(filter, StringComparison.OrdinalIgnoreCase);

            var productGroups = new List<PlanPoolProductGroup>();
            foreach (var productItem in orderItem.Children)
            {
                if (PlanQueryService.IsPlanned(planned, orderItem.Title, productItem.Title)) continue;
                if (AllUnitsPlanned(planned, orderItem.Title, productItem)) continue;

                bool productMatches = orderMatches || productItem.Title.Contains(filter, StringComparison.OrdinalIgnoreCase);

                var units = new List<PlanPoolUnitItem>();
                double remainingProdSec = 0;
                foreach (var unitItem in productItem.Children)
                {
                    if (IsUnitFullyPlanned(planned, orderItem.Title, productItem.Title, unitItem)) continue;

                    bool unitMatches = productMatches || unitItem.Title.Contains(filter, StringComparison.OrdinalIgnoreCase);

                    // Собираем ещё НЕ запланированные листы (толщины) этой сборочной единицы
                    var remainingSheets = new List<PlanPoolSheetItem>();
                    double remainingUnitSec = 0;
                    bool anySheetMatchedDirectly = false;

                    foreach (var sheetItem in unitItem.Children)
                    {
                        if (PlanQueryService.IsSheetPlanned(planned, orderItem.Title, productItem.Title, unitItem.Title, sheetItem.Thickness, sheetItem.SteelGrade))
                            continue;

                        double.TryParse(sheetItem.Thickness.Replace(',', '.'),
                            System.Globalization.NumberStyles.Any,
                            System.Globalization.CultureInfo.InvariantCulture,
                            out double thVal);

                        bool sheetMatches = unitMatches
                                            || sheetItem.Title.Contains(filter, StringComparison.OrdinalIgnoreCase)
                                            || sheetItem.Thickness.Contains(filter, StringComparison.OrdinalIgnoreCase)
                                            || sheetItem.SteelGrade.Contains(filter, StringComparison.OrdinalIgnoreCase);

                        string sheetKey = $"{orderItem.Title}|{productItem.Title}|{unitItem.Title}|{Math.Round(thVal, 2).ToString("0.##", System.Globalization.CultureInfo.InvariantCulture)}|{sheetItem.SteelGrade}";
                        List<(string DrawingNumber, string Name, int Quantity)>? detList = null;
                        bool anyDetailMatched = false;

                        if (ShowDetailsInPool || hasFilter)
                        {
                            if (_cachedSheetDetails == null)
                                EnsureSheetDetailsLoadedAsync();
                            else if (_cachedSheetDetails.TryGetValue(sheetKey, out detList) && hasFilter && !sheetMatches)
                                anyDetailMatched = detList.Any(d =>
                                    (string.IsNullOrWhiteSpace(d.DrawingNumber) ? d.Name : $"{d.DrawingNumber} {d.Name}")
                                        .Contains(filter, StringComparison.OrdinalIgnoreCase));
                        }

                        if (hasFilter && !sheetMatches && !anyDetailMatched)
                            continue;

                        if (hasFilter && !unitMatches && (sheetMatches || anyDetailMatched))
                            anySheetMatchedDirectly = true;

                        if (sheetItem.PlasmaCuttingTime.HasValue)
                            remainingUnitSec += sheetItem.PlasmaCuttingTime.Value.TotalSeconds;

                        var poolSheet = new PlanPoolSheetItem
                        {
                            OrderName = orderItem.Title,
                            ProductName = productItem.Title,
                            UnitName = unitItem.Title,
                            Thickness = thVal,
                            SteelGrade = sheetItem.SteelGrade,
                            DisplayLabel = sheetItem.Title,
                            CuttingTime = sheetItem.PlasmaCuttingTime
                        };

                        // Детали внутри листа — наполняем из кэша БД (подгружается автоматически при включении галочки или поиске)
                        if ((ShowDetailsInPool || hasFilter) && detList != null)
                        {
                            foreach (var (drw, nm, qty) in detList)
                            {
                                string display = string.IsNullOrWhiteSpace(drw) ? nm : $"{drw} {nm}";
                                if (hasFilter && !sheetMatches && !display.Contains(filter, StringComparison.OrdinalIgnoreCase))
                                    continue;
                                poolSheet.Details.Add(new PlanPoolDetailItem
                                {
                                    OrderName = orderItem.Title,
                                    ProductName = productItem.Title,
                                    UnitName = unitItem.Title,
                                    DrawingNumber = drw,
                                    Name = nm,
                                    Thickness = thVal,
                                    SteelGrade = sheetItem.SteelGrade,
                                    Quantity = qty
                                });
                            }
                        }

                        remainingSheets.Add(poolSheet);
                    }

                    // Если у узла были листы, но ни один не подошёл под фильтр или все вырезаны — пропускаем
                    if (unitItem.Children.Count > 0 && remainingSheets.Count == 0)
                        continue;
                    if (unitItem.Children.Count == 0 && hasFilter && !unitMatches)
                        continue;

                    TimeSpan? unitCutTime = unitItem.Children.Count > 0 && remainingUnitSec > 0
                        ? TimeSpan.FromSeconds(remainingUnitSec)
                        : unitItem.PlasmaCuttingTime;

                    if (unitCutTime.HasValue)
                        remainingProdSec += unitCutTime.Value.TotalSeconds;

                    string unitKey = $"{orderItem.Title}|{productItem.Title}|{unitItem.Title}";
                    bool unitExpanded = anySheetMatchedDirectly
                        || (_expandedUnitsState.TryGetValue(unitKey, out var savedUnitExp) && savedUnitExp);

                    var pu = new PlanPoolUnitItem
                    {
                        OrderName = orderItem.Title,
                        ProductName = productItem.Title,
                        UnitName = unitItem.Title,
                        CuttingTime = unitCutTime,
                        TotalSheetsCount = unitItem.Children.Count,
                        IsExpanded = unitExpanded
                    };
                    foreach (var sh in remainingSheets) pu.Sheets.Add(sh);
                    pu.ToggleRequested = OnUnitGroupToggled;
                    units.Add(pu);
                }

                if (units.Count == 0 && (!productMatches || productItem.Children.Count > 0))
                    continue;

                string prodKey = $"{orderItem.Title}|{productItem.Title}";
                bool prodExpanded = hasFilter
                    ? (!productMatches || units.Count <= 25)
                    : (_expandedProductsState.TryGetValue(prodKey, out var savedProdExp) && savedProdExp);

                var pg = new PlanPoolProductGroup
                {
                    OrderName = orderItem.Title,
                    ProductName = productItem.Title,
                    RemainingCuttingTime = remainingProdSec > 0 ? TimeSpan.FromSeconds(remainingProdSec) : productItem.PlasmaCuttingTime,
                    IsExpanded = prodExpanded
                };
                foreach (var u in units) pg.Units.Add(u);
                pg.ToggleRequested = OnProductGroupToggled;
                productGroups.Add(pg);
            }

            if (productGroups.Count == 0) continue;

            bool ordExpanded = hasFilter || (!_expandedOrdersState.TryGetValue(orderItem.Title, out var savedOrdExp) || savedOrdExp);
            var og = new PlanPoolOrderGroup
            {
                OrderName = orderItem.Title,
                ProductCount = productGroups.Count,
                IsExpanded = ordExpanded
            };
            foreach (var pg in productGroups) og.Products.Add(pg);
            og.ToggleRequested = OnOrderGroupToggled;
            newOrders.Add(og);
        }

        _currentPoolTree = newOrders;
        RebuildFlatPoolNodes();

        var leftovers = _cachedLeftovers
            .Where(l => !hasFilter
                        || l.OrderName.Contains(filter, StringComparison.OrdinalIgnoreCase)
                        || l.ProductName.Contains(filter, StringComparison.OrdinalIgnoreCase)
                        || l.UnitName.Contains(filter, StringComparison.OrdinalIgnoreCase))
            .Select(l => new PlanPoolLeftoverItem
            {
                TaskId = l.TaskId,
                OrderName = l.OrderName,
                ProductName = l.ProductName,
                UnitName = l.UnitName,
                TargetThickness = l.TargetThickness,
                TargetSteelGrade = l.TargetSteelGrade,
                Remaining = l.Remaining
            })
            .ToList();

        PoolLeftovers.Clear();
        foreach (var l in leftovers) PoolLeftovers.Add(l);
        HasLeftovers = PoolLeftovers.Count > 0;
    }

    private void OnOrderGroupToggled(PlanPoolOrderGroup orderGroup)
    {
        _expandedOrdersState[orderGroup.OrderName] = orderGroup.IsExpanded;
        RebuildFlatPoolNodes();
    }

    private void OnProductGroupToggled(PlanPoolProductGroup productGroup)
    {
        _expandedProductsState[$"{productGroup.OrderName}|{productGroup.ProductName}"] = productGroup.IsExpanded;
        RebuildFlatPoolNodes();
    }

    private void OnUnitGroupToggled(PlanPoolUnitItem unitItem)
    {
        _expandedUnitsState[$"{unitItem.OrderName}|{unitItem.ProductName}|{unitItem.UnitName}"] = unitItem.IsExpanded;
        RebuildFlatPoolNodes();
    }

    private Dictionary<string, List<(string DrawingNumber, string Name, int Quantity)>>? _cachedSheetDetails;
    private bool _loadingSheetDetails;

    private void EnsureSheetDetailsLoadedAsync()
    {
        if (_cachedSheetDetails != null || _loadingSheetDetails) return;
        _loadingSheetDetails = true;
        _ = Task.Run(() =>
        {
            var data = _dbService.GetAllPlasmaDetailsGroupedBySheet();
            Avalonia.Threading.Dispatcher.UIThread.Post(() =>
            {
                _cachedSheetDetails = data;
                _loadingSheetDetails = false;
                RebuildPoolFromCache();
            });
        });
    }

    private bool _showDetailsInPool;
    public bool ShowDetailsInPool
    {
        get => _showDetailsInPool;
        set
        {
            if (_showDetailsInPool == value) return;
            _showDetailsInPool = value;
            OnPropertyChanged();
            if (value && _cachedSheetDetails == null)
                EnsureSheetDetailsLoadedAsync();
            else
                RebuildPoolFromCache();
        }
    }

    private void RebuildFlatPoolNodes()
    {
        var flat = new List<PlanPoolFlatNode>();
        bool hasFilter = !string.IsNullOrWhiteSpace(PoolSearchText);
        foreach (var og in _currentPoolTree)
        {
            flat.Add(og);
            if (!og.IsExpanded) continue;

            foreach (var pg in og.Products)
            {
                flat.Add(pg);
                if (!pg.IsExpanded) continue;

                foreach (var u in pg.Units)
                {
                    flat.Add(u);
                    if (!u.IsExpanded) continue;

                    foreach (var sh in u.Sheets)
                    {
                        flat.Add(sh);
                        if ((ShowDetailsInPool || hasFilter) && sh.HasDetails)
                        {
                            foreach (var det in sh.Details)
                                flat.Add(det);
                        }
                    }
                }
            }
        }

        // Обновляем FlatPoolNodes НА МЕСТЕ (без Clear()), чтобы ListBox не сбрасывал скролл наверх
        // при раскрытии/сворачивании узлов или перетаскивании плитки на день!
        int common = Math.Min(FlatPoolNodes.Count, flat.Count);
        int i = 0;
        for (; i < common; i++)
        {
            if (!ReferenceEquals(FlatPoolNodes[i], flat[i]))
                FlatPoolNodes[i] = flat[i];
        }
        while (FlatPoolNodes.Count > flat.Count)
            FlatPoolNodes.RemoveAt(FlatPoolNodes.Count - 1);
        for (; i < flat.Count; i++)
            FlatPoolNodes.Add(flat[i]);
    }

    // ------------------------------------------------------------------
    // Вместимость дня: 8ч (первая смена, до 17:00) по умолчанию, 13ч — если ПДО явно включил
    // вторую смену для этого конкретного дня кнопкой на колонке календаря.
    // ------------------------------------------------------------------

    private double GetDayCapacityHours(DateTime date) =>
        _dbService.GetShift2Enabled(date) ? PlanScheduleService.TotalCapacityHours : PlanScheduleService.Shift1CapacityHours;

    /// <summary>Сколько часов дня уже занято ДРУГИМИ заданиями (не считая текущее) — остаток
    /// показывает, сколько ещё можно добавить/растянуть без пересечения вместимости дня.</summary>
    private double GetDayOccupiedHoursExcluding(DateTime date, int excludeTaskId) =>
        _dbService.GetDaySegments(date).Where(s => s.TaskId != excludeTaskId).Sum(s => s.Allocated.TotalHours);

    /// <summary>
    /// Добавляет в план плитку, перетащенную из правой панели, сразу на день, на который её бросили:
    ///   1) Конкретный ЛИСТ (targetThickness > 0) -> создаётся полистовое задание только на этот лист,
    ///      а сама сборочная единица остаётся в пуле с остальными листами.
    ///   2) СБОРОЧНАЯ ЕДИНИЦА -> если часть её листов уже была запланирована ранее, ставит по порядку
    ///      все ОСТАВШИЕСЯ незапланированные листы (в пределах свободной ёмкости дня); если ни один лист
    ///      ещё не трогали — ставит сборочную единицу целиком как единое задание.
    ///   3) ВЕДОМОСТЬ -> ставит по очереди её оставшиеся незапланированные сборочные единицы / листы.
    /// </summary>
    public void AddPoolItemToPlanOnDate(
        string orderName,
        string productName,
        string unitName,
        DateTime date,
        double? targetThickness = null,
        string? targetSteelGrade = null)
    {
        if (string.IsNullOrEmpty(orderName)) return;

        string sheetFormat = SelectedSheetIndex switch
        {
            0 => "1500 x 6000 мм",
            1 => "2000 x 6000 мм",
            _ => $"{CustomWidth} x {CustomLength} мм"
        };
        bool urgent = IsUrgent;
        string comment = urgent ? ReworkReason : "Плановое задание";

        IsUrgent = false;
        ReworkReason = "";

        MarkLocalWriteSuppression();
        _ = Task.Run(async () =>
        {
            var tree = _cachedHierarchyTree.Count > 0 ? _cachedHierarchyTree : _dbService.GetPlanHierarchySummaryFromDb();
            var planned = PlanQueryService.GetPlannedKeys();

            var orderNode = tree.FirstOrDefault(o => string.Equals(o.Title, orderName, StringComparison.OrdinalIgnoreCase));
            var productNode = orderNode?.Children.FirstOrDefault(p => string.Equals(p.Title, productName, StringComparison.OrdinalIgnoreCase));

            double cap = GetDayCapacityHours(date);
            double occ = GetDayOccupiedHoursExcluding(date, -1);

            // СЛУЧАЙ 1: Перетащили конкретный ЛИСТ (например, только 4мм из сборочной единицы)
            if (targetThickness.HasValue && targetThickness.Value > 0)
            {
                string targetProd = string.IsNullOrEmpty(productName) ? "Все изделия" : productName;
                string targetUnit = string.IsNullOrEmpty(unitName) ? "Весь узел" : unitName;
                var unitNode = productNode?.Children.FirstOrDefault(u => string.Equals(u.Title, targetUnit, StringComparison.OrdinalIgnoreCase));
                string wantThKey = PlanQueryService.NormalizeThicknessKey(targetThickness.Value);
                var sheetNode = unitNode?.Children.FirstOrDefault(s =>
                    PlanQueryService.NormalizeThicknessKey(s.Thickness) == wantThKey
                    && string.Equals((s.SteelGrade ?? "").Trim(), (targetSteelGrade ?? "").Trim(), StringComparison.OrdinalIgnoreCase));

                double avail = Math.Max(0, cap - occ);
                TimeSpan sheetTime = sheetNode?.PlasmaCuttingTime ?? TimeSpan.FromMinutes(20);

                ScheduleSingleUnitOnDateCore(
                    orderName,
                    targetProd,
                    targetUnit,
                    date,
                    sheetFormat,
                    urgent,
                    comment,
                    avail,
                    sheetTime,
                    targetThickness.Value,
                    targetSteelGrade,
                    sheetTime.TotalSeconds);

                NotificationService.Publish(
                    new[] { "Technologist", "Admin" },
                    "План",
                    "Добавлено в план резки",
                    $"{orderName} → {targetProd} → {targetUnit}{DatabaseService.FormatTargetSheetSuffix(targetThickness, targetSteelGrade)} на {date:dd.MM.yyyy}",
                    navigatePage: "NestingManage",
                    severity: "Info");

                await RefreshAllAsync(reloadHierarchy: false);
                return;
            }

            // СЛУЧАЙ 2: Перетащили заголовок ВЕДОМОСТИ целиком (unitName пустой)
            if (string.IsNullOrWhiteSpace(unitName) || unitName.Equals("Весь узел", StringComparison.OrdinalIgnoreCase))
            {
                if (productNode != null && productNode.Children.Count > 0)
                {
                    var availableUnits = productNode.Children
                        .Where(u => !IsUnitFullyPlanned(planned, orderName, productName, u))
                        .ToList();

                    foreach (var uNode in availableUnits)
                    {
                        double avail = Math.Max(0, cap - occ);
                        if (avail < MinPlaceableHours)
                            break;

                        occ += ScheduleUnitOrRemainingSheets(
                            planned, orderName, productName, uNode, date, sheetFormat, urgent, comment, cap, occ);
                    }

                    NotificationService.Publish(
                        new[] { "Technologist", "Admin" },
                        "План",
                        "Добавлено в план резки",
                        $"{orderName} → {productName} (ведомость) на {date:dd.MM.yyyy}",
                        navigatePage: "NestingManage",
                        severity: "Info");

                    await RefreshAllAsync(reloadHierarchy: false);
                    return;
                }
            }

            // СЛУЧАЙ 3: Перетащили СБОРОЧНУЮ ЕДИНИЦУ
            string cleanProd = string.IsNullOrEmpty(productName) ? "Все изделия" : productName;
            string cleanUnit = string.IsNullOrEmpty(unitName) ? "Весь узел" : unitName;
            var matchedUnitNode = productNode?.Children.FirstOrDefault(u => string.Equals(u.Title, cleanUnit, StringComparison.OrdinalIgnoreCase));

            if (matchedUnitNode != null)
            {
                ScheduleUnitOrRemainingSheets(
                    planned, orderName, cleanProd, matchedUnitNode, date, sheetFormat, urgent, comment, cap, occ);
            }
            else
            {
                double singleAvail = Math.Max(0, cap - occ);
                TimeSpan? cachedCut = FindCachedCuttingTime(orderName, cleanProd, cleanUnit);
                ScheduleSingleUnitOnDateCore(
                    orderName,
                    cleanProd,
                    cleanUnit,
                    date,
                    sheetFormat,
                    urgent,
                    comment,
                    singleAvail,
                    cachedCut);
            }

            NotificationService.Publish(
                new[] { "Technologist", "Admin" },
                "План",
                "Добавлено в план резки",
                $"{orderName} → {cleanProd} → {cleanUnit} на {date:dd.MM.yyyy}",
                navigatePage: "NestingManage",
                severity: "Info");

            await RefreshAllAsync(reloadHierarchy: false);
        });
    }

    /// <summary>
    /// Если у сборочной единицы ещё НИ ОДИН лист не был запланирован отдельно — ставит её целиком одной плиткой.
    /// Если часть листов уже запланирована ранее (например, лист 4мм уже вынесли вчера), то при переносе
    /// самой сборочной единицы ставит по порядку все её ОСТАВШИЕСЯ незапланированные листы (6мм, 8мм, 10мм...),
    /// пока хватает свободного времени в выбранном дне (остальные останутся в пуле на следующий день).
    /// </summary>
    private double ScheduleUnitOrRemainingSheets(
        HashSet<string> planned,
        string orderName,
        string productName,
        StatementItem unitNode,
        DateTime date,
        string sheetFormat,
        bool isUrgent,
        string comment,
        double dayCapacityHours,
        double initialOccupiedHours)
    {
        if (unitNode.Children.Count > 0)
        {
            var unplannedSheets = unitNode.Children
                .Where(s => !PlanQueryService.IsSheetPlanned(planned, orderName, productName, unitNode.Title, s.Thickness, s.SteelGrade))
                .ToList();

            // Часть листов уже запланирована -> дорезаем остальные листы по порядку!
            if (unplannedSheets.Count > 0 && unplannedSheets.Count < unitNode.Children.Count)
            {
                double addedSum = 0;
                foreach (var sh in unplannedSheets)
                {
                    double avail = Math.Max(0, dayCapacityHours - (initialOccupiedHours + addedSum));
                    if (avail < MinPlaceableHours)
                        break; // День заполнен — оставшиеся листы этой сборки остаются в пуле!

                    double.TryParse(sh.Thickness.Replace(',', '.'),
                        System.Globalization.NumberStyles.Any,
                        System.Globalization.CultureInfo.InvariantCulture,
                        out double thVal);

                    TimeSpan shTime = sh.PlasmaCuttingTime ?? TimeSpan.FromMinutes(20);
                    double added = ScheduleSingleUnitOnDateCore(
                        orderName,
                        productName,
                        unitNode.Title,
                        date,
                        sheetFormat,
                        isUrgent,
                        comment,
                        avail,
                        shTime,
                        thVal,
                        sh.SteelGrade,
                        shTime.TotalSeconds);
                    addedSum += added;
                }
                return addedSum;
            }
        }

        // Ни один лист отдельно не трогали -> ставим всю сборочную единицу целиком одной плиткой
        double unitAvail = Math.Max(0, dayCapacityHours - initialOccupiedHours);
        return ScheduleSingleUnitOnDateCore(
            orderName,
            productName,
            unitNode.Title,
            date,
            sheetFormat,
            isUrgent,
            comment,
            unitAvail,
            unitNode.PlasmaCuttingTime);
    }

    private double ScheduleSingleUnitOnDateCore(
        string orderName,
        string productName,
        string unitName,
        DateTime date,
        string sheetFormat,
        bool isUrgent,
        string comment,
        double availableHours,
        TimeSpan? preloadedCuttingTime = null,
        double? targetThickness = null,
        string? targetSteelGrade = null,
        double? manualNormSeconds = null)
    {
        if (availableHours < MinPlaceableHours)
            return 0;

        var entry = new PlanEntry
        {
            OrderName = orderName,
            ProductName = productName,
            UnitName = unitName,
            PlannedDate = new DateTimeOffset(date.Date),
            SheetFormat = sheetFormat,
            IsUrgent = isUrgent,
            Comment = comment,
            TargetThickness = targetThickness,
            TargetSteelGrade = targetSteelGrade,
            ManualNormSeconds = manualNormSeconds,
            IsNormalPlan = true
        };

        MarkLocalWriteSuppression();
        int taskId = _dbService.SavePlanEntry(entry);
        if (taskId <= 0) return 0;

        var total = preloadedCuttingTime
                    ?? (manualNormSeconds.HasValue && manualNormSeconds.Value > 0 ? (TimeSpan?)TimeSpan.FromSeconds(manualNormSeconds.Value) : null)
                    ?? _dbService.GetPlasmaCuttingTime(entry.OrderName, entry.ProductName, entry.UnitName)
                    ?? TimeSpan.FromMinutes(30);

        double allocatedHours = Math.Min(Math.Max(MinPlaceableHours, total.TotalHours), availableHours);
        if (allocatedHours < MinPlaceableHours)
        {
            _dbService.DeletePlannedTask(taskId);
            return 0;
        }

        _dbService.SetTaskSegments(taskId, new List<(DateTime, TimeSpan)>
        {
            (date.Date, TimeSpan.FromHours(allocatedHours))
        });

        AuditLogService.Log("План", "Постановка в план", $"{orderName} / {productName} / {unitName}{DatabaseService.FormatTargetSheetSuffix(targetThickness, targetSteelGrade)} → {date:dd.MM.yyyy} ({allocatedHours:0.##} ч)");
        return allocatedHours;
    }

    /// <summary>
    /// Перетащили "недорезанный остаток" из правой панели на день — добавляет сегмент к уже
    /// существующему заданию (не создаёт новое), тоже с обрезкой по вместимости дня.
    /// </summary>
    public void AddLeftoverToDate(int taskId, DateTime date)
    {
        if (taskId <= 0) return;

        MarkLocalWriteSuppression();
        _ = Task.Run(async () =>
        {
            var leftover = _cachedLeftovers.FirstOrDefault(l => l.TaskId == taskId)
                           ?? _dbService.GetLeftoverTasks().FirstOrDefault(l => l.TaskId == taskId);
            if (leftover == null || leftover.RemainingSeconds <= 0) return;

            var existing = _dbService.GetTaskSegments(taskId);
            bool hasAlready = existing.Any(s => s.Date.Date == date.Date);
            double alreadyOwnHours = hasAlready ? existing.First(s => s.Date.Date == date.Date).Duration.TotalHours : 0.0;

            double capacity = GetDayCapacityHours(date);
            double occupiedOther = GetDayOccupiedHoursExcluding(date, taskId);
            double totalAvailableForThisTask = Math.Max(0, capacity - occupiedOther);
            double addHours = Math.Min(leftover.Remaining.TotalHours, Math.Max(0, totalAvailableForThisTask - alreadyOwnHours));
            if (addHours < MinPlaceableHours) return;

            var updated = existing.Where(s => s.Date.Date != date.Date).ToList();
            var newDuration = TimeSpan.FromHours(alreadyOwnHours + addHours);
            updated.Add((date.Date, newDuration));

            _dbService.SetTaskSegments(taskId, updated);
            await RefreshAllAsync(reloadHierarchy: false);
        });
    }

    /// <summary>
    /// Перетащили уже стоящую плитку на ДРУГОЙ день — снимает её с дня-источника и добавляет
    /// (с обрезкой по вместимости) на день-получатель. Если на новом дне не хватило места —
    /// нехватка не теряется, а становится недорезанным остатком в правой панели.
    /// </summary>
    public void MoveSegmentToDay(int taskId, DateTime fromDate, DateTime toDate)
    {
        if (taskId <= 0 || fromDate.Date == toDate.Date) return;

        MarkLocalWriteSuppression();
        _ = Task.Run(async () =>
        {
            var existing = _dbService.GetTaskSegments(taskId);
            if (!existing.Any(s => s.Date.Date == fromDate.Date)) return;
            var moving = existing.First(s => s.Date.Date == fromDate.Date).Duration;

            bool hasTarget = existing.Any(s => s.Date.Date == toDate.Date);
            double targetOwnHours = hasTarget ? existing.First(s => s.Date.Date == toDate.Date).Duration.TotalHours : 0.0;

            double capacity = GetDayCapacityHours(toDate);
            double occupiedOther = GetDayOccupiedHoursExcluding(toDate, taskId);
            double totalAvailableForThisTask = Math.Max(0, capacity - occupiedOther);
            double available = Math.Max(0, totalAvailableForThisTask - targetOwnHours);

            if (available < MinPlaceableHours) return;

            var movedDuration = TimeSpan.FromHours(Math.Min(moving.TotalHours, available));

            var rest = existing.Where(s => s.Date.Date != fromDate.Date).ToList();
            var updated = rest.Where(s => s.Date.Date != toDate.Date).ToList();
            if (movedDuration > TimeSpan.Zero)
            {
                var totalOnTarget = TimeSpan.FromHours(targetOwnHours) + movedDuration;
                updated.Add((toDate.Date, totalOnTarget));
            }
            else if (hasTarget)
            {
                updated.Add((toDate.Date, TimeSpan.FromHours(targetOwnHours)));
            }

            if (updated.Count == 0)
            {
                _dbService.SetTaskSegments(taskId, updated);
                _dbService.DeletePlannedTask(taskId);
                AuditLogService.Log("План", "Снятие с плана", $"Задание ID {taskId} снято при переносе с {fromDate:dd.MM.yyyy}");
            }
            else
            {
                _dbService.SetTaskSegments(taskId, updated);
                AuditLogService.Log("План", "Перенос между днями", $"Задание ID {taskId}: {fromDate:dd.MM.yyyy} → {toDate:dd.MM.yyyy}");
                var movedInfo = _dbService.GetPlannedTaskInfo(taskId);
                string taskLabel = movedInfo != null
                    ? $"{movedInfo.Value.OrderName} → {movedInfo.Value.UnitName}"
                    : $"Задание ID {taskId}";
                NotificationService.Publish(
                    new[] { "Technologist", "Operator", "Admin" },
                    "План",
                    "Перенос задания в плане",
                    $"{taskLabel}: {fromDate:dd.MM.yyyy} → {toDate:dd.MM.yyyy}",
                    navigatePage: "NestingManage",
                    severity: "Info");
            }

            await RefreshAllAsync(reloadHierarchy: false);
        });
    }

    /// <summary>
    /// ПКМ на плитке календаря → "Убрать с этого дня": снимает именно этот сегмент. Если у
    /// задания больше не осталось сегментов ни на один день — оно полностью снимается с
    /// плана и узел снова становится обычной незапланированной позицией в правой панели.
    /// </summary>
    public void RemoveSegmentFromDay(int taskId, DateTime date)
    {
        if (taskId <= 0) return;

        MarkLocalWriteSuppression();
        _ = Task.Run(async () =>
        {
            var existing = _dbService.GetTaskSegments(taskId);
            var remaining = existing.Where(s => s.Date.Date != date.Date).ToList();
            if (remaining.Count == existing.Count) return;

            _dbService.SetTaskSegments(taskId, remaining);
            if (remaining.Count == 0)
            {
                _dbService.DeletePlannedTask(taskId);
            }
            AuditLogService.Log("План", "Снятие с дня", $"Задание ID {taskId} убрано с {date:dd.MM.yyyy}");

            await RefreshAllAsync(reloadHierarchy: false);
        });
    }

    /// <summary>Массовое удаление сразу нескольких выбранных плиток (Ctrl+клик) с одного дня.</summary>
    public void RemoveSegmentsFromDay(List<int> taskIds, DateTime date)
    {
        var distinct = taskIds.Where(id => id > 0).Distinct().ToList();
        if (distinct.Count == 0) return;

        MarkLocalWriteSuppression();
        _ = Task.Run(async () =>
        {
            foreach (int taskId in distinct)
            {
                var existing = _dbService.GetTaskSegments(taskId);
                var remaining = existing.Where(s => s.Date.Date != date.Date).ToList();
                if (remaining.Count == existing.Count) continue;
                _dbService.SetTaskSegments(taskId, remaining);
                if (remaining.Count == 0)
                    _dbService.DeletePlannedTask(taskId);
            }
            AuditLogService.Log("План", "Массовое снятие с дня", $"Снято позиций: {distinct.Count} с {date:dd.MM.yyyy}");
            await RefreshAllAsync(reloadHierarchy: false);
        });
    }

    /// <summary>
    /// Кнопка "Вывести 2-ю смену" на колонке дня. При отключении 2-й смены автоматически
    /// обрезает плитки дня по границе 17:00 (8 рабочих часов), отправляя вытесненное время
    /// в "⚠ Недорезано" (или обратно в пул, если плитка стояла полностью во 2-й смене и других дней у неё нет).
    /// </summary>
    public void ToggleShift2(DateTime date)
    {
        MarkLocalWriteSuppression();
        _ = Task.Run(async () =>
        {
            bool current = _dbService.GetShift2Enabled(date);
            bool nextEnabled = !current;
            _dbService.SetShift2Enabled(date, nextEnabled);

            if (!nextEnabled)
            {
                var daySegments = _dbService.GetDaySegments(date);
                double limitHours = PlanScheduleService.Shift1CapacityHours;
                double usedHours = 0;

                foreach (var seg in daySegments)
                {
                    double segHours = seg.Allocated.TotalHours;
                    double remainingInShift1 = Math.Max(0, limitHours - usedHours);

                    if (segHours <= remainingInShift1 + 1e-6)
                    {
                        usedHours += segHours;
                        continue;
                    }

                    var allTaskSegs = _dbService.GetTaskSegments(seg.TaskId);
                    if (remainingInShift1 >= MinPlaceableHours)
                    {
                        usedHours = limitHours;
                        var trimmed = allTaskSegs
                            .Select(s => s.Date.Date == date.Date ? (s.Date, TimeSpan.FromHours(remainingInShift1)) : s)
                            .ToList();
                        _dbService.SetTaskSegments(seg.TaskId, trimmed);
                    }
                    else
                    {
                        var withoutToday = allTaskSegs.Where(s => s.Date.Date != date.Date).ToList();
                        _dbService.SetTaskSegments(seg.TaskId, withoutToday);
                        if (withoutToday.Count == 0)
                        {
                            var norm = _dbService.GetTaskLaborNorm(seg.TaskId);
                            if (!seg.IsUrgent || !norm.HasValue)
                                _dbService.DeletePlannedTask(seg.TaskId);
                        }
                    }
                }
            }

            await RefreshAllAsync(reloadHierarchy: false);
        });
    }

    public void AddToPlan()
    {
        if (string.IsNullOrEmpty(SelectedOrder)) return;

        double? targetTh = null;
        string? targetSteel = null;
        if (SelectedSheetOption != null && !SelectedSheetOption.IsAllSheets)
        {
            targetTh = SelectedSheetOption.TargetThickness;
            targetSteel = SelectedSheetOption.TargetSteelGrade;
        }

        // Если выбрали весь заказ без конкретной ведомости — ставим по очереди его незапланированные ведомости в пределах ёмкости дня
        if (string.IsNullOrEmpty(SelectedProduct))
        {
            string ord = SelectedOrder;
            DateTime targetDate = PlannedDate.Date;
            var prodsToPlan = Products.ToList();
            foreach (var p in prodsToPlan)
                AddPoolItemToPlanOnDate(ord, p, "", targetDate);
            return;
        }

        AddPoolItemToPlanOnDate(
            SelectedOrder,
            SelectedProduct ?? "",
            SelectedUnit ?? "",
            PlannedDate.Date,
            targetTh,
            targetSteel);
    }

    /// <summary>
    /// Растягивает уже поставленное задание на переданный набор дней с учётом свободной
    /// вместимости каждого дня (избыток, не поместившийся в смену, остаётся в "Недорезано").
    /// </summary>
    public void SplitTaskAcrossDays(int taskId, List<DateTime> dates)
    {
        if (taskId <= 0 || dates.Count == 0) return;

        MarkLocalWriteSuppression();
        _ = Task.Run(async () =>
        {
            var existing = _dbService.GetTaskSegments(taskId);
            if (existing.Count == 0) return;

            var norm = _dbService.GetTaskLaborNorm(taskId);
            var total = norm ?? TimeSpan.FromTicks(existing.Sum(s => s.Duration.Ticks));
            var evenSplit = PlanSplitService.EvenSplit(total, dates);

            var clamped = new List<(DateTime Date, TimeSpan Duration)>();
            foreach (var (d, dur) in evenSplit)
            {
                double cap = GetDayCapacityHours(d);
                double occOther = GetDayOccupiedHoursExcluding(d, taskId);
                double avail = Math.Max(0, cap - occOther);
                double alloc = Math.Min(dur.TotalHours, avail);
                if (alloc >= MinPlaceableHours)
                    clamped.Add((d.Date, TimeSpan.FromHours(alloc)));
            }

            if (clamped.Count == 0) return;

            _dbService.SetTaskSegments(taskId, clamped);
            await RefreshAllAsync(reloadHierarchy: false);
        });
    }

    /// <summary>
    /// Убирает один день из разбивки задания — оставшееся время равномерно
    /// перераспределяется между оставшимися днями (не пропадает и не "зависает" на убранном дне).
    /// </summary>
    public void RemoveDayFromSplit(int taskId, DateTime date)
    {
        if (taskId <= 0) return;
        _ = Task.Run(() =>
        {
            var existing = _dbService.GetTaskSegments(taskId);
            var remainingDates = existing
                .Select(s => s.Date)
                .Where(d => d.Date != date.Date)
                .Distinct()
                .ToList();

            if (remainingDates.Count == 0) return;
            SplitTaskAcrossDays(taskId, remainingDates);
        });
    }

    /// <summary>
    /// Тестовый быстрый вызов из дерева (правый клик на узле): добавляет к текущей разбивке
    /// ещё один день сразу после самого позднего уже занятого — время равномерно
    /// пересчитывается на все дни целиком. Если у задания вообще нет разбивки — берёт за
    /// основу его собственную PlannedDate.
    /// </summary>
    public void AddNextDayToSplit(int taskId)
    {
        if (taskId <= 0) return;

        DateTime fallbackDate = PlannedDate.Date;
        _ = Task.Run(() =>
        {
            var existing = _dbService.GetTaskSegments(taskId);
            var dates = existing.Select(s => s.Date).ToList();

            DateTime baseDate = dates.Count > 0 ? dates.Max() : fallbackDate;
            if (dates.Count == 0) dates.Add(baseDate);

            var nextDate = baseDate.AddDays(1);
            if (!dates.Contains(nextDate)) dates.Add(nextDate);

            SplitTaskAcrossDays(taskId, dates);
        });
    }

    /// <summary>Тестовый быстрый вызов из дерева: убирает самый поздний день разбивки
    /// (если день всего один — ничего не делает, убирать нечего).</summary>
    public void RemoveLastDayFromSplit(int taskId)
    {
        if (taskId <= 0) return;

        _ = Task.Run(() =>
        {
            var existing = _dbService.GetTaskSegments(taskId);
            if (existing.Count <= 1) return;

            var lastDate = existing.Max(s => s.Date);
            RemoveDayFromSplit(taskId, lastDate);
        });
    }
}
