using System;
using System.IO;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Threading;
using BKMsystem.Models;
using BKMsystem.Services;
using BKMsystem.Views;

namespace BKMsystem;

public partial class App : Application
{
    private static readonly string CrashLogPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "BKMsystem", "crash.log");

    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);

        // Глобальная защита от падений при потере связи с сервером и логирование неожиданных исключений
        AppDomain.CurrentDomain.UnhandledException += OnDomainUnhandledException;
        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            if (DatabaseService.IsConnectionError(e.Exception))
            {
                OfflineSyncService.MarkOffline();
                Dispatcher.UIThread.Post(() =>
                {
                    var desktop = ApplicationLifetime as IClassicDesktopStyleApplicationLifetime;
                    _ = ServerUnavailableWindow.ShowOnceAsync(desktop?.MainWindow, e.Exception.Message, allowOffline: desktop?.MainWindow is MainWindow);
                });
            }
            else
            {
                WriteCrashLog("UnobservedTask", e.Exception);
            }
            e.SetObserved();
        };

        // Ловим разворачивание/сворачивание узлов дерева ГЛОБАЛЬНО, один раз на всё
        // приложение — и сразу пишем в модель. Это замена не сработавшей Mode=TwoWay
        // привязке через Style Setter (она заносит значение из модели В TreeViewItem,
        // но обратно, при клике пользователя по стрелочке, в модель не возвращает).
        TreeViewItem.IsExpandedProperty.Changed.AddClassHandler<TreeViewItem>((item, e) =>
        {
            bool expanded = item.IsExpanded;
            switch (item.DataContext)
            {
                case NestingTreeNode n: n.IsExpanded = expanded; break;
                case PlanTaskGroupNode n: n.IsExpanded = expanded; break;
                case StatementItem n: n.IsExpanded = expanded; break;
            }
        });
    }

    private void OnDomainUnhandledException(object sender, UnhandledExceptionEventArgs e)
    {
        if (e.ExceptionObject is not Exception ex) return;

        if (DatabaseService.IsConnectionError(ex))
        {
            OfflineSyncService.MarkOffline();
            WriteCrashLog("Connection", ex);
            return;
        }

        WriteCrashLog("AppDomain", ex);
    }

    private static void WriteCrashLog(string scope, Exception ex)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(CrashLogPath)!);
            File.AppendAllText(CrashLogPath, $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] [{scope}] {ex}\n\n");
        }
        catch { }
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            // Приложение завершается, когда закрыты ВСЕ окна
            // (окно входа закрывается при успешном входе, MainWindow остаётся).
            desktop.ShutdownMode = Avalonia.Controls.ShutdownMode.OnLastWindowClose;

            // Сначала — окно входа / регистрации.
            desktop.MainWindow = new LoginWindow();
        }

        base.OnFrameworkInitializationCompleted();
    }
}
