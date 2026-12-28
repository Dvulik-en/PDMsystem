using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Threading;
using BKMsystem.Models;
using BKMsystem.Services;

namespace BKMsystem.ViewModels;

public class StockViewModel : ViewModelBase
{
    private readonly StockRepository _repo = new();
    private List<StockRemnantItem> _allRemnants = new();

    public ObservableCollection<StockRemnantItem> FilteredRemnants { get; } = new();
    public ObservableCollection<FrequentRemnantPreset> FrequentPresets { get; } = new();
    public bool HasFrequentPresets => FrequentPresets.Count > 0;

    public List<string> CommonSteelGrades { get; } = new()
    {
        "09Г2С", "Ст3", "Сталь 20", "Сталь 45", "10ХСНД", "12Х18Н10Т", "AISI 304", "AISI 430", "Hardox 450"
    };

    public List<string> StatusFilterOptions { get; } = new()
    {
        "Все статусы", "Доступен", "В резерве", "Списан"
    };

    // --- Поля карточки редактируемого/нового делового остатка ---
    private int _editingId;
    public int EditingId
    {
        get => _editingId;
        set { _editingId = value; OnPropertyChanged(); OnPropertyChanged(nameof(SaveButtonText)); OnPropertyChanged(nameof(IsEditingExisting)); }
    }

    public bool IsEditingExisting => EditingId > 0;
    public string SaveButtonText => EditingId > 0 ? "💾 Обновить деловой остаток" : "💾 Сохранить остаток на склад";

    private string _code = "";
    public string Code
    {
        get => _code;
        set { _code = value; OnPropertyChanged(); }
    }

    private string _steelGrade = "09Г2С";
    public string SteelGrade
    {
        get => _steelGrade;
        set { _steelGrade = value; OnPropertyChanged(); }
    }

    private double _thicknessMm = 4.0;
    public double ThicknessMm
    {
        get => _thicknessMm;
        set
        {
            double clean = Math.Max(0.5, value);
            if (Math.Abs(_thicknessMm - clean) < 1e-4) return;
            _thicknessMm = clean;
            OnPropertyChanged();
            if (EditingId == 0 && (string.IsNullOrWhiteSpace(Code) || Code.StartsWith("ДО-", StringComparison.OrdinalIgnoreCase)))
                Code = _repo.GenerateNextCode(_thicknessMm);
            ThicknessChanged?.Invoke(_thicknessMm);
        }
    }

    public event Action<double>? ThicknessChanged;

    private int _quantity = 1;
    public int Quantity
    {
        get => _quantity;
        set { _quantity = Math.Max(1, value); OnPropertyChanged(); }
    }

    private string _storageLocation = "";
    public string StorageLocation
    {
        get => _storageLocation;
        set { _storageLocation = value; OnPropertyChanged(); }
    }

    private string _sourceOrder = "";
    public string SourceOrder
    {
        get => _sourceOrder;
        set { _sourceOrder = value; OnPropertyChanged(); }
    }

    private string _status = "Доступен";
    public string Status
    {
        get => _status;
        set { _status = value; OnPropertyChanged(); }
    }

    private string _comment = "";
    public string Comment
    {
        get => _comment;
        set { _comment = value; OnPropertyChanged(); }
    }

    // --- Быстрые параметры шаблона прямоугольника ---
    public double QuickRectWidth { get; set; } = 1500;
    public double QuickRectHeight { get; set; } = 1000;

    // --- Живые расчётные метрики контура ---
    private double _boundingWidthMm;
    private double _boundingHeightMm;
    private double _areaM2;
    private double _weightKg;
    private bool _isContourClosed;
    private bool _hasSelfIntersection;

    public string MetricsSummaryText => _hasSelfIntersection
        ? $"⛔ Контур самопересекается (красные линии) — исправьте углы или удалите лишнюю сторону · Габарит: {_boundingWidthMm:0} × {_boundingHeightMm:0} мм"
        : _isContourClosed
            ? $"✅ Контур замкнут · Габарит: {_boundingWidthMm:0} × {_boundingHeightMm:0} мм · Площадь: {_areaM2:F3} м² · Вес 1 шт: {_weightKg:F1} кг"
            : (_boundingWidthMm > 0 || _boundingHeightMm > 0
                ? $"⏳ Контур ещё не замкнут (соедините «+» с начальной точкой или нажмите «Замкнуть») · Текущий габарит: {_boundingWidthMm:0} × {_boundingHeightMm:0} мм"
                : "Выберите инструмент (Линия, Дуга, Прямоугольник, Круг, Эллипс) или вставьте готовый шаблон");

    public string MetricsSummaryColor => _hasSelfIntersection
        ? "#FF5252"
        : (_isContourClosed ? "#69F0AE" : "#FFD54F");

    private string _statusMessage = "";
    public string StatusMessage
    {
        get => _statusMessage;
        set { _statusMessage = value; OnPropertyChanged(); OnPropertyChanged(nameof(HasStatusMessage)); }
    }
    public bool HasStatusMessage => !string.IsNullOrWhiteSpace(_statusMessage);

    // --- Фильтры каталога склада справа ---
    private string _searchText = "";
    public string SearchText
    {
        get => _searchText;
        set { _searchText = value; OnPropertyChanged(); ApplyFilter(); }
    }

    private string _selectedStatusFilter = "Все статусы";
    public string SelectedStatusFilter
    {
        get => _selectedStatusFilter;
        set { _selectedStatusFilter = value; OnPropertyChanged(); ApplyFilter(); }
    }

    private StockRemnantItem? _selectedRemnant;
    public StockRemnantItem? SelectedRemnant
    {
        get => _selectedRemnant;
        set { _selectedRemnant = value; OnPropertyChanged(); }
    }

    public string StockTotalsText =>
        $"На складе доступно: {_allRemnants.Where(r => r.Status == "Доступен").Sum(r => r.Quantity)} л. " +
        $"({_allRemnants.Where(r => r.Status == "Доступен").Sum(r => r.WeightKg * r.Quantity):F1} кг)";

    public StockViewModel()
    {
        _ = InitializeAsync();
    }

    private async Task InitializeAsync()
    {
        var items = await Task.Run(() =>
        {
            _repo.EnsureTable();
            return _repo.GetAll();
        });
        var nextCode = await Task.Run(() => _repo.GenerateNextCode(_thicknessMm));

        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            _allRemnants = items;
            if (string.IsNullOrWhiteSpace(Code))
                Code = nextCode;
            ApplyFilter();
            RebuildFrequentPresets();
            OnPropertyChanged(nameof(StockTotalsText));
        });
    }

    public async Task ReloadCatalogAsync()
    {
        var items = await Task.Run(() => _repo.GetAll());
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            _allRemnants = items;
            ApplyFilter();
            RebuildFrequentPresets();
            OnPropertyChanged(nameof(StockTotalsText));
        });
    }

    private void RebuildFrequentPresets()
    {
        FrequentPresets.Clear();
        var top = _allRemnants
            .Where(r => !string.IsNullOrWhiteSpace(r.GeometryJson) && r.BoundingWidthMm > 0 && r.BoundingHeightMm > 0)
            .GroupBy(r =>
            {
                // Группируем по округлённому габариту (до 10 мм), марке стали и толщине — чтобы находить самые частые остатки
                int w = (int)(Math.Round(r.BoundingWidthMm / 10.0) * 10);
                int h = (int)(Math.Round(r.BoundingHeightMm / 10.0) * 10);
                return (w, h, r.ThicknessMm, Steel: (r.SteelGrade ?? "").Trim());
            })
            .OrderByDescending(g => g.Sum(x => Math.Max(1, x.Quantity)))
            .ThenByDescending(g => g.Count())
            .Take(5)
            .Select(g =>
            {
                var sample = g.First();
                int count = g.Sum(x => Math.Max(1, x.Quantity));
                return new FrequentRemnantPreset
                {
                    Label = $"{g.Key.w}×{g.Key.h} · {g.Key.ThicknessMm:0.##}мм (×{count})",
                    SteelGrade = g.Key.Steel,
                    ThicknessMm = g.Key.ThicknessMm,
                    GeometryJson = sample.GeometryJson
                };
            })
            .ToList();

        foreach (var p in top)
            FrequentPresets.Add(p);
        OnPropertyChanged(nameof(HasFrequentPresets));
    }

    public void UpdateLiveMetrics(double widthMm, double heightMm, double areaM2, double weightKg, bool isClosed, bool hasSelfIntersection = false)
    {
        _boundingWidthMm = widthMm;
        _boundingHeightMm = heightMm;
        _areaM2 = areaM2;
        _weightKg = weightKg;
        _isContourClosed = isClosed;
        _hasSelfIntersection = hasSelfIntersection;
        OnPropertyChanged(nameof(MetricsSummaryText));
        OnPropertyChanged(nameof(MetricsSummaryColor));
    }

    public void PrepareNewCard()
    {
        EditingId = 0;
        Code = _repo.GenerateNextCode(ThicknessMm);
        Quantity = 1;
        Status = "Доступен";
        Comment = "";
        SelectedRemnant = null;
        StatusMessage = "Новая карточка делового остатка готова к рисованию.";
    }

    public RemnantGeometryPayload LoadRemnantIntoEditor(StockRemnantItem item)
    {
        EditingId = item.Id;
        Code = item.Code;
        SteelGrade = item.SteelGrade;
        _thicknessMm = item.ThicknessMm;
        OnPropertyChanged(nameof(ThicknessMm));
        ThicknessChanged?.Invoke(_thicknessMm);
        Quantity = item.Quantity;
        StorageLocation = item.StorageLocation;
        SourceOrder = item.SourceOrder;
        Status = item.Status;
        Comment = item.Comment;
        StatusMessage = $"Загружен остаток «{item.Code}» — кликните по любому размеру на чертеже, чтобы подправить его.";
        return StockRepository.DeserializeGeometry(item.GeometryJson);
    }

    public async Task<bool> SaveCurrentRemnantAsync(RemnantGeometryPayload geometry)
    {
        if (!_isContourClosed || geometry.Points.Count < 3)
        {
            StatusMessage = "⚠ Сначала замкните контур листа (соедините зелёный «+» с начальной точкой или нажмите «Замкнуть контур»).";
            return false;
        }

        if (string.IsNullOrWhiteSpace(SteelGrade))
        {
            StatusMessage = "⚠ Укажите марку стали остатка.";
            return false;
        }

        var dto = new StockRemnantItem
        {
            Id = EditingId,
            Code = string.IsNullOrWhiteSpace(Code) ? _repo.GenerateNextCode(ThicknessMm) : Code.Trim(),
            SteelGrade = SteelGrade.Trim(),
            ThicknessMm = ThicknessMm,
            Quantity = Quantity,
            StorageLocation = StorageLocation.Trim(),
            SourceOrder = SourceOrder.Trim(),
            Status = Status,
            Comment = Comment.Trim(),
            BoundingWidthMm = _boundingWidthMm,
            BoundingHeightMm = _boundingHeightMm,
            AreaM2 = _areaM2,
            WeightKg = _weightKg,
            GeometryJson = StockRepository.SerializeGeometry(geometry),
            CreatedBy = UserService.CurrentUser?.FullName ?? "Учетник"
        };

        try
        {
            int savedId = await Task.Run(() => _repo.SaveOrUpdate(dto));
            EditingId = savedId;
            Code = dto.Code;
            StatusMessage = $"✅ Деловой остаток «{dto.Code}» ({dto.BoundingWidthMm:0}×{dto.BoundingHeightMm:0} мм, {dto.WeightKg:F1} кг) сохранён на склад!";
            await ReloadCatalogAsync();
            return true;
        }
        catch (Exception ex)
        {
            StatusMessage = $"⛔ Ошибка сохранения: {ex.Message}";
            return false;
        }
    }

    public async Task SetItemStatusAsync(StockRemnantItem item, string newStatus)
    {
        if (item == null || item.Id <= 0) return;
        await Task.Run(() => _repo.UpdateStatus(item.Id, newStatus));
        if (EditingId == item.Id) Status = newStatus;
        StatusMessage = $"Статус остатка «{item.Code}» изменён на «{newStatus}».";
        await ReloadCatalogAsync();
    }

    public async Task DeleteItemAsync(StockRemnantItem item)
    {
        if (item == null || item.Id <= 0) return;
        await Task.Run(() => _repo.Delete(item.Id));
        if (EditingId == item.Id) PrepareNewCard();
        StatusMessage = $"Остаток «{item.Code}» удалён со склада.";
        await ReloadCatalogAsync();
    }

    private void ApplyFilter()
    {
        string q = (SearchText ?? "").Trim();
        bool filterStatus = !string.IsNullOrEmpty(SelectedStatusFilter) && SelectedStatusFilter != "Все статусы";

        var filtered = _allRemnants.Where(r =>
        {
            if (filterStatus && !string.Equals(r.Status, SelectedStatusFilter, StringComparison.OrdinalIgnoreCase))
                return false;

            if (q.Length == 0) return true;
            return r.Code.Contains(q, StringComparison.OrdinalIgnoreCase)
                   || r.SteelGrade.Contains(q, StringComparison.OrdinalIgnoreCase)
                   || r.StorageLocation.Contains(q, StringComparison.OrdinalIgnoreCase)
                   || r.SourceOrder.Contains(q, StringComparison.OrdinalIgnoreCase)
                   || r.ThicknessMm.ToString("0.##", CultureInfo.InvariantCulture).Contains(q, StringComparison.OrdinalIgnoreCase);
        }).ToList();

        FilteredRemnants.Clear();
        foreach (var item in filtered)
            FilteredRemnants.Add(item);
    }
}

/// <summary>Часто встречающийся деловой остаток (вычисляется автоматически по базе склада).</summary>
public sealed class FrequentRemnantPreset
{
    public string Label { get; set; } = "";
    public string SteelGrade { get; set; } = "";
    public double ThicknessMm { get; set; }
    public string GeometryJson { get; set; } = "";
}
