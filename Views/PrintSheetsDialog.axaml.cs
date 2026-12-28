using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using Avalonia.Controls;
using Avalonia.Interactivity;
using BKMsystem.Services;

namespace BKMsystem.Views;

public sealed class PrintableSheetItem : INotifyPropertyChanged
{
    private bool _isSelected;
    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            if (_isSelected == value) return;
            _isSelected = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsSelected)));
        }
    }

    public int FileId { get; set; }
    public string DocumentName { get; set; } = "";
    public string Title { get; set; } = "";
    public string Subtitle { get; set; } = "";
    public int PageIndex { get; set; }
    public byte[] PdfBytes { get; set; } = Array.Empty<byte>();

    public event PropertyChangedEventHandler? PropertyChanged;
}

public sealed record PrintSheetsDialogResult(string PrinterName, int Copies, List<PrintableSheetItem> SelectedItems);

public partial class PrintSheetsDialog : Window
{
    private readonly ObservableCollection<PrintableSheetItem> _items = new();

    public PrintSheetsDialog() : this(Array.Empty<PrintableSheetItem>()) { }

    public PrintSheetsDialog(IEnumerable<PrintableSheetItem> items)
    {
        InitializeComponent();

        foreach (var item in items)
        {
            item.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(PrintableSheetItem.IsSelected))
                    UpdateSummary();
            };
            _items.Add(item);
        }

        SheetsList.ItemsSource = _items;
        LoadPrinters();
        UpdateSummary();
    }

    private void LoadPrinters()
    {
        var (printers, defPrinter) = PdfPrintService.GetInstalledPrinters();
        PrinterComboBox.ItemsSource = printers;
        PrinterComboBox.SelectedItem = !string.IsNullOrWhiteSpace(defPrinter) && printers.Contains(defPrinter)
            ? defPrinter
            : printers.FirstOrDefault();

        HintText.Text = printers.Count == 0
            ? "Установленные принтеры не найдены."
            : $"Найдено принтеров: {printers.Count}";
        UpdateSummary();
    }

    private void UpdateSummary()
    {
        int count = _items.Count(i => i.IsSelected);
        SelectedCountText.Text = $"Выбрано листов: {count}";
        bool hasPrinter = PrinterComboBox.SelectedItem is string s && !string.IsNullOrWhiteSpace(s);
        PrintButton.IsEnabled = hasPrinter && count > 0;
    }

    private void OnRefreshPrintersClick(object? sender, RoutedEventArgs e) => LoadPrinters();

    private void OnSelectAllClick(object? sender, RoutedEventArgs e)
    {
        foreach (var i in _items) i.IsSelected = true;
        UpdateSummary();
    }

    private void OnClearAllClick(object? sender, RoutedEventArgs e)
    {
        foreach (var i in _items) i.IsSelected = false;
        UpdateSummary();
    }

    private void OnCancelClick(object? sender, RoutedEventArgs e) => Close(null);

    private void OnPrintClick(object? sender, RoutedEventArgs e)
    {
        string? printer = PrinterComboBox.SelectedItem as string;
        var selected = _items.Where(i => i.IsSelected).ToList();
        if (string.IsNullOrWhiteSpace(printer) || selected.Count == 0)
            return;

        int copies = Math.Clamp((int)Math.Round(CopiesBox.Value ?? 1), 1, 50);
        Close(new PrintSheetsDialogResult(printer, copies, selected));
    }
}
