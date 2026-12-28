using System;
using System.Collections.ObjectModel;
using BKMsystem.Services;

namespace BKMsystem.ViewModels;

/// <summary>
/// Базовый элемент плоского виртуализированного списка правой панели "Не запланировано".
/// Плоский список позволяет Avalonia ListBox виртуализировать сотни сборочных единиц и рисовать
/// только ~20 видимых в окне строк вместо создания тысяч контролов разом.
/// </summary>
public abstract class PlanPoolFlatNode : ViewModelBase { }

/// <summary>
/// Отдельная деталь внутри листа/сборочной единицы (показывается по галочке «Показывать детали» или при поиске).
/// Можно перетащить прямо на день в плане.
/// </summary>
public class PlanPoolDetailItem : PlanPoolFlatNode
{
    public string OrderName { get; set; } = "";
    public string ProductName { get; set; } = "";
    public string UnitName { get; set; } = "";
    public string DrawingNumber { get; set; } = "";
    public string Name { get; set; } = "";
    public double Thickness { get; set; }
    public string SteelGrade { get; set; } = "";
    public int Quantity { get; set; } = 1;

    public string Title => string.IsNullOrWhiteSpace(DrawingNumber)
        ? $"{Name} ×{Quantity}"
        : $"{DrawingNumber} {Name} ×{Quantity}";
}

/// <summary>
/// Отдельный лист (толщина + марка стали) внутри сборочной единицы — 4-й уровень дробления в правой панели "План".
/// Позволяет запланировать на день только конкретную толщину (напр. 4мм) из сборочной единицы,
/// а остальные листы дорезать позже (по одному или перетащив саму сборочную единицу целиком).
/// </summary>
public class PlanPoolSheetItem : PlanPoolFlatNode
{
    public string OrderName { get; set; } = "";
    public string ProductName { get; set; } = "";
    public string UnitName { get; set; } = "";
    public double Thickness { get; set; }
    public string SteelGrade { get; set; } = "";
    public string DisplayLabel { get; set; } = "";
    public TimeSpan? CuttingTime { get; set; }

    public ObservableCollection<PlanPoolDetailItem> Details { get; set; } = new();
    public bool HasDetails => Details.Count > 0;

    public string Title => $"📄 {DisplayLabel}";

    public string TimeBadgeText => CuttingTime.HasValue && CuttingTime.Value.TotalSeconds > 0
        ? $"⏱ {PlanScheduleService.FormatHours(CuttingTime.Value.TotalHours)}"
        : "";

    public bool HasTimeBadge => !string.IsNullOrEmpty(TimeBadgeText);
}

/// <summary>
/// Сборочная единица 1-го уровня внутри ведомости в правой панели вкладки "План".
/// Раскрываема по листам: можно вытащить один лист (напр. 4мм), а затем перетащить саму
/// сборочную единицу, чтобы запланировать все оставшиеся незапланированные листы по порядку.
/// </summary>
public class PlanPoolUnitItem : PlanPoolFlatNode
{
    public string OrderName { get; set; } = "";
    public string ProductName { get; set; } = "";
    public string UnitName { get; set; } = "";
    public TimeSpan? CuttingTime { get; set; }
    public int TotalSheetsCount { get; set; }
    public Action<PlanPoolUnitItem>? ToggleRequested { get; set; }

    public bool HasSheets => Sheets.Count > 0;
    public bool IsPartiallyPlanned => TotalSheetsCount > 0 && Sheets.Count > 0 && Sheets.Count < TotalSheetsCount;

    public string Title => IsPartiallyPlanned
        ? $"{UnitName} (ост. {Sheets.Count} из {TotalSheetsCount} л.)"
        : UnitName;

    public string TimeBadgeText => CuttingTime.HasValue && CuttingTime.Value.TotalSeconds > 0
        ? $"⏱ {PlanScheduleService.FormatHours(CuttingTime.Value.TotalHours)}"
        : "";

    public bool HasTimeBadge => !string.IsNullOrEmpty(TimeBadgeText);

    private bool _isExpanded;
    public bool IsExpanded
    {
        get => _isExpanded;
        set
        {
            if (_isExpanded == value) return;
            _isExpanded = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(ChevronText));
            ToggleRequested?.Invoke(this);
        }
    }

    public string ChevronText => IsExpanded ? "▾" : "▸";

    public ObservableCollection<PlanPoolSheetItem> Sheets { get; set; } = new();
}

/// <summary>
/// Ведомость внутри папки заказа. Перетаскивание заголовка ведомости ставит на выбранный день
/// её оставшиеся незапланированные сборочные единицы (в пределах свободной ёмкости смены).
/// </summary>
public class PlanPoolProductGroup : PlanPoolFlatNode
{
    public string OrderName { get; set; } = "";
    public string ProductName { get; set; } = "";
    public TimeSpan? RemainingCuttingTime { get; set; }
    public Action<PlanPoolProductGroup>? ToggleRequested { get; set; }

    public string Title => ProductName;

    public string TimeBadgeText => RemainingCuttingTime.HasValue && RemainingCuttingTime.Value.TotalSeconds > 0
        ? $"⏱ {PlanScheduleService.FormatHours(RemainingCuttingTime.Value.TotalHours)}"
        : "";

    public bool HasTimeBadge => !string.IsNullOrEmpty(TimeBadgeText);

    private bool _isExpanded;
    public bool IsExpanded
    {
        get => _isExpanded;
        set
        {
            if (_isExpanded == value) return;
            _isExpanded = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(ChevronText));
            ToggleRequested?.Invoke(this);
        }
    }

    public string ChevronText => IsExpanded ? "▾" : "▸";

    public ObservableCollection<PlanPoolUnitItem> Units { get; set; } = new();
}

/// <summary>
/// Папка (заказ) — верхний уровень правой панели "Не запланировано".
/// </summary>
public class PlanPoolOrderGroup : PlanPoolFlatNode
{
    public string OrderName { get; set; } = "";
    public int ProductCount { get; set; }
    public Action<PlanPoolOrderGroup>? ToggleRequested { get; set; }

    public string Title => ProductCount > 0 ? $"📁 {OrderName} ({ProductCount})" : $"📁 {OrderName}";

    private bool _isExpanded = true;
    public bool IsExpanded
    {
        get => _isExpanded;
        set
        {
            if (_isExpanded == value) return;
            _isExpanded = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(ChevronText));
            ToggleRequested?.Invoke(this);
        }
    }

    public string ChevronText => IsExpanded ? "▾" : "▸";

    public ObservableCollection<PlanPoolProductGroup> Products { get; set; } = new();
}

/// <summary>
/// Опция выбора конкретного листа (или всей сборочной единицы) в каскадных выпадающих списках вкладки "План".
/// </summary>
public class PlanSheetChoiceOption
{
    public string Title { get; set; } = "";
    public double? TargetThickness { get; set; }
    public string? TargetSteelGrade { get; set; }
    public TimeSpan? CuttingTime { get; set; }
    public bool IsAllSheets => !TargetThickness.HasValue || TargetThickness.Value <= 0;

    public override string ToString() => Title;
}

/// <summary>
/// "Недорезанный остаток" — задание, которому по норме осталось распределить время на другие дни.
/// </summary>
public class PlanPoolLeftoverItem
{
    public int TaskId { get; set; }
    public string OrderName { get; set; } = "";
    public string ProductName { get; set; } = "";
    public string UnitName { get; set; } = "";
    public double? TargetThickness { get; set; }
    public string TargetSteelGrade { get; set; } = "";
    public TimeSpan Remaining { get; set; }

    public string Title
    {
        get
        {
            string sheetSuffix = DatabaseService.FormatTargetSheetSuffix(TargetThickness, TargetSteelGrade);
            return string.IsNullOrEmpty(UnitName)
                ? $"{OrderName} / {ProductName}{sheetSuffix} — остаток {PlanScheduleService.FormatHours(Remaining.TotalHours)}"
                : $"{OrderName} / {ProductName} / {UnitName}{sheetSuffix} — остаток {PlanScheduleService.FormatHours(Remaining.TotalHours)}";
        }
    }
}
