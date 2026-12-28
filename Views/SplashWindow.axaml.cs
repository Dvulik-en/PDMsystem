using System;
using System.Diagnostics;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Threading;
using BKMsystem.Models;
using BKMsystem.Services;
using BKMsystem.ViewModels;

namespace BKMsystem.Views;

public partial class SplashWindow : Window
{
    public SplashWindow() : this(null) { }

    public SplashWindow(UserAccount? user)
    {
        InitializeComponent();

        if (user != null)
        {
            string role = UserService.RoleDisplay(user.Role);
            UserGreetingText.Text = $"Вход выполнен: {user.FullName} ({role})";
        }
    }

    public async Task RunStartupAsync(UserAccount user)
    {
        var sw = Stopwatch.StartNew();
        var desktop = Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime;

        try
        {
            // 1. Проверка доступности сервера БД
            SetStatus("Проверка соединения с сервером базы данных...", 15);
            var (isOnline, _) = await DatabaseService.CheckServerAvailabilityAsync(5);

            if (isOnline)
            {
                // 2. Инициализация схемы БД и служебных таблиц в фоне
                SetStatus("Инициализация базы данных и таблиц...", 45);
                await Task.Run(() =>
                {
                    new DatabaseService().InitializeDatabase();
                    new NestingRepository().EnsureTables();
                    AuditLogService.EnsureTable();
                    NotificationService.EnsureTables();
                    DxfLibraryService.EnsureTable();
                });
            }
            else
            {
                OfflineSyncService.MarkOffline();
                SetStatus("Сервер недоступен — запуск в оффлайн-режиме...", 50);
            }

            // 3. Создание главного окна и его стартовой ViewModel
            SetStatus("Загрузка рабочей области...", 78);
            MainWindow main;
            try
            {
                var mainVm = new MainWindowViewModel(user);
                main = new MainWindow { DataContext = mainVm };
            }
            catch (Exception ex) when (DatabaseService.IsConnectionError(ex))
            {
                OfflineSyncService.MarkOffline();
                var res = await ServerUnavailableWindow.ShowOnceAsync(this, ex.Message, allowOffline: true);
                if (res == ServerUnavailableResult.Close)
                {
                    Close();
                    return;
                }
                var mainVm = new MainWindowViewModel(user);
                main = new MainWindow { DataContext = mainVm };
            }

            // 4. Небольшая выдержка, чтобы заставка не мигала мгновенно
            SetStatus("Готово", 100);
            long remainingMs = 750 - sw.ElapsedMilliseconds;
            if (remainingMs > 0)
                await Task.Delay((int)remainingMs);

            if (desktop != null)
                desktop.MainWindow = main;

            main.Show();
            Close();
        }
        catch (Exception ex)
        {
            var res = await ServerUnavailableWindow.ShowOnceAsync(this, ex.Message, allowOffline: false);
            if (res == ServerUnavailableResult.Connected)
            {
                await RunStartupAsync(user);
                return;
            }
            Close();
        }
    }

    private void SetStatus(string text, double progress)
    {
        Dispatcher.UIThread.Post(() =>
        {
            StatusText.Text = text;
            LoadProgress.Value = progress;
        });
    }
}
