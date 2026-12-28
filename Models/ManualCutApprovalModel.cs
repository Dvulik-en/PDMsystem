using System;
using System.Globalization;
using BKMsystem.Services;
using BKMsystem.ViewModels;

namespace BKMsystem.Models;

/// <summary>
/// Заявка ПДО/Админа на ручное закрытие узла (или листа узла) «Вырезано без УП по старым раскроям».
/// Пока Status == "Pending", узел остаётся в плане. После подтверждения мастером ("Approved")
/// задание снимается с календаря и не возвращается в «Не запланировано».
/// </summary>
public class ManualCutApprovalModel : ViewModelBase
{
    public long Id { get; set; }
    public string OrderName { get; set; } = "";
    public string ProductName { get; set; } = "";
    public string UnitName { get; set; } = "";
    public double? TargetThickness { get; set; }
    public string TargetSteelGrade { get; set; } = "";
    public int? TaskId { get; set; }
    public string Status { get; set; } = "Pending";
    public string RequestedBy { get; set; } = "";
    public DateTime RequestedAt { get; set; }
    public string RequestComment { get; set; } = "";
    public string ReviewedBy { get; set; } = "";
    public DateTime? ReviewedAt { get; set; }
    public string ReviewComment { get; set; } = "";

    private string _reviewDraft = "";
    public string ReviewDraft
    {
        get => _reviewDraft;
        set { _reviewDraft = value; OnPropertyChanged(); }
    }

    public string SheetSuffix => DatabaseService.FormatTargetSheetSuffix(TargetThickness, TargetSteelGrade);

    public string DisplayTarget
    {
        get
        {
            string unitPart = string.IsNullOrWhiteSpace(UnitName) || UnitName == "Весь узел"
                ? "(весь узел)"
                : UnitName;
            return $"{OrderName} → {ProductName} → {unitPart}{SheetSuffix}";
        }
    }

    public string RequestedAtText => RequestedAt.ToString("dd.MM.yyyy HH:mm", CultureInfo.InvariantCulture);

    public string StatusText => Status switch
    {
        "Approved" => "Подтверждено мастером",
        "Rejected" => "Отклонено мастером",
        _ => "Ожидает подтверждения мастера"
    };

    public bool HasRequestComment => !string.IsNullOrWhiteSpace(RequestComment);
}
