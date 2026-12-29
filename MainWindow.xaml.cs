using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Reflection;
using Autoseeder.Client.Models;
using Autoseeder.Client.Services;
using Color = System.Windows.Media.Color;
using ColorConverter = System.Windows.Media.ColorConverter;

namespace Autoseeder.Client;

public partial class MainWindow : Window
{
    private readonly AuthService _auth = new();
    private readonly AutoseederHubClient _hub;
    private readonly ClientRuntimeService _runtime = new();
    private readonly AppLog _log;
    private readonly TrayIconService _tray;
    private readonly ScheduledStartService _scheduledStart = new();
    private readonly ReconnectStateMachine _reconnect = new();
    private readonly ObservableCollection<AutoseederServer> _servers = [];
    private readonly ObservableCollection<string> _logs = [];
    private readonly Queue<double> _cpuHistory = new();
    private readonly Queue<double> _memoryHistory = new();
    private readonly Dictionary<string, Queue<double>> _gpuHistories = new(StringComparer.OrdinalIgnoreCase);
    private readonly ObservableCollection<MetricDisplay> _systemMetrics = [];
    private readonly CancellationTokenSource _hardwareStop = new();
    private long _lastStatusAt = Environment.TickCount64;
    private bool _busy;
    private bool _loggingOut;
    private bool _enabled;
    private readonly bool _launchAsScheduled;
    private bool _exitRequested;
    private int _exitState;
    private bool _trayNoticeShown;

    internal MainWindow(AppLog log, bool launchAsScheduled)
    {
        _log = log;
        _launchAsScheduled = launchAsScheduled;
        InitializeComponent();
        ServersList.ItemsSource = _servers;
        LogsList.ItemsSource = _logs;
        SystemMetricsList.ItemsSource = _systemMetrics;
        _hub = new AutoseederHubClient(_auth);
        _hub.StatusChanged += status => Dispatcher.Invoke(() => ApplyStatus(status));
        _hub.ConnectionLost += () => Dispatcher.InvokeAsync(() =>
        {
            if (_enabled) StateText.Text = "Связь потеряна · восстанавливаем подключение";
        });
        _hub.Log += message => Dispatcher.Invoke(() => AddLog(message));
        _hub.CommandReceived += HandleRemoteCommandAsync;
        _auth.SessionExpired += () => Dispatcher.InvokeAsync(async () => await HandleSessionExpiredAsync());
        _runtime.TimerFailed += ex => AddLog($"Не удалось выполнить таймер: {ex.Message}");
        _runtime.BeforeCloseSquad += () => Dispatcher.InvokeAsync(async () =>
        {
            if (_enabled) await StopAsync();
        }).Task.Unwrap();
        _runtime.ShutdownScheduleChanged += _ => Dispatcher.Invoke(() => UpdateShutdownSchedule(_runtime.ShutdownAtUtc));
        _log.EntryWritten += entry => Dispatcher.Invoke(() => AppendLogEntry(entry));
        _tray = new TrayIconService();
        _tray.ShowRequested += () => Dispatcher.Invoke(ShowFromTray);
        _tray.StartRequested += () => Dispatcher.Invoke(async () => await StartAsync());
        _tray.StopRequested += () => Dispatcher.Invoke(async () => await StopAsync());
        _tray.ExitRequested += () => Dispatcher.Invoke(async () => await ExitAsync());
        UpdateAccount();
        UpdateShutdownSchedule(_runtime.ShutdownAtUtc);
        var nextStart = DateTime.Now.AddHours(1);
        try
        {
            if (ScheduledStartService.NextRun() is { } planned)
            {
                nextStart = planned;
                ScheduledStartStatusText.Text = $"Запуск запланирован на {planned:dd.MM.yyyy в HH:mm}";
            }
        }
        catch (Exception ex)
        {
            ScheduledStartStatusText.Text = "Не удалось проверить автозапуск";
            AddLog($"Планировщик: {ex.Message}");
        }
        ScheduledStartDatePicker.SelectedDate = nextStart.Date;
        ScheduledStartTimeText.Text = nextStart.ToString("HH:mm");
        Closing += OnClosing;
        Loaded += async (_, _) =>
        {
            AddLog("Клиент запущен; файловый журнал активен");
            if (_launchAsScheduled)
                await StartFromScheduleAsync();
        };
        StateChanged += (_, _) => ApplyMaximizedBounds();
        _ = MonitorHardwareAsync(_hardwareStop.Token);
        _ = WatchStatusAsync(_hardwareStop.Token);
    }

    public void HandleActivation(string value) => Dispatcher.Invoke(async () =>
    {
        if (string.Equals(value, "--scheduled-start", StringComparison.OrdinalIgnoreCase))
        {
            await StartFromScheduleAsync();
            return;
        }

        Activate();
        WindowState = WindowState.Normal;
        if (_auth.Current is not null || _loggingOut) return;
        if (_auth.CompleteLogin(value))
        {
            AddLog("Вход через Steam выполнен");
            UpdateAccount();
        }
        else AddLog("Не удалось завершить вход через Steam");
        await Task.CompletedTask;
    });

    private void LoginClick(object sender, RoutedEventArgs e) { AddLog("Открыта страница входа Steam"); _auth.StartLogin(); }
    private async void LogoutClick(object sender, RoutedEventArgs e)
    {
        _loggingOut = true;
        try
        {
            await StopAsync();
            await _hub.DisconnectAsync();
        }
        catch (Exception ex) { AddLog($"Ошибка отключения: {ex.Message}"); }
        finally
        {
            _auth.Logout();
            _loggingOut = false;
            _servers.Clear();
            UpdateAccount();
            AddLog("Сессия завершена");
        }
    }

    private async void RetryClick(object sender, RoutedEventArgs e)
    {
        if (!_enabled || _busy) return;
        _reconnect.Clear();
        await RunBusy(async () => await _hub.RefreshAsync());
    }
    private async void ToggleClick(object sender, RoutedEventArgs e) { if (_enabled) await StopAsync(); else await StartAsync(); }
    private async void RefreshClick(object sender, RoutedEventArgs e) => await RunBusy(async () => await _hub.RefreshAsync());
    private void TitleBarMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount == 2) { ToggleMaximize(); return; }
        if (e.LeftButton == MouseButtonState.Pressed) DragMove();
    }
    private void MinimizeClick(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;
    private void MaximizeClick(object sender, RoutedEventArgs e) => ToggleMaximize();
    private void CloseClick(object sender, RoutedEventArgs e) => Close();

    private async Task StartAsync()
    {
        if (_enabled || _busy || _loggingOut || _auth.Current is null) return;
        await RunBusy(async () =>
        {
            AddLog("Запуск автосидера…");
            _enabled = true;
            _lastStatusAt = Environment.TickCount64;
            ToggleButton.Content = "Остановить";
            StateText.Text = "Автосидер работает";
            ShowActiveBadge();
            await _hub.StartAsync();
        }, resetOnError: true);
    }

    private async Task StopAsync()
    {
        _enabled = false;
        RetryButton.Visibility = Visibility.Collapsed;
        _reconnect.Clear(AddLog);
        ToggleButton.Content = "Запустить";
        StateText.Text = "Автосидер выключен";
        ActiveBadge.Visibility = Visibility.Collapsed;
        TargetText.Text = "Ожидание запуска";
        await RunBusy(async () => await _hub.StopAsync());
        AddLog("Автосидер остановлен");
    }

    private void ApplyStatus(AutoseederStatus status)
    {
        if (_loggingOut || _auth.Current is null || _exitRequested) return;
        _lastStatusAt = Environment.TickCount64;
        ServerSummary.Text = $"ПОРОГ {status.SeedThreshold}   ·   {DateTime.Now:HH:mm:ss}";
        var index = 0;
        foreach (var server in status.Servers.OrderBy(x => x.SeedOrder))
        {
            if (index == _servers.Count) _servers.Add(server);
            else if (_servers[index] != server) _servers[index] = server;
            index++;
        }
        while (_servers.Count > index) _servers.RemoveAt(_servers.Count - 1);

        var target = _servers.FirstOrDefault(x => x.IsSelected);
        var available = _servers.Count(x => x.Status is "seed" or "healthy");
        FleetText.Text = $"Доступно серверов · {available} из {_servers.Count}";
        SeedText.Text = target?.Online is int online
            ? $"До порога на {target.Name} · {Math.Max(0, status.SeedThreshold - online)}"
            : "Нет цели для сида";
        if (!_enabled) return;
        RetryButton.Visibility = target is { IsCurrentUserPresent: false } ? Visibility.Visible : Visibility.Collapsed;
        TargetText.Text = target is null ? "Сид сейчас не требуется" : target.Name;
        if (target is null)
        {
            StateText.Text = "Ожидаем сервер для сида";
            _reconnect.Clear(AddLog);
            return;
        }

        if (target.IsCurrentUserPresent)
        {
            StateText.Text = "Подключение подтверждено";
            _reconnect.ShouldOpen(target.Key, true, DateTimeOffset.UtcNow, AddLog);
            return;
        }

        if (target.JoinUrl is not { Length: > 0 } joinUrl)
        {
            StateText.Text = "Ожидаем приглашение Steam";
            return;
        }

        var now = DateTimeOffset.UtcNow;
        if (!_reconnect.ShouldOpen(target.Key, false, now, AddLog))
            return;

        try
        {
            if (!ReconnectStateMachine.IsSquadInvite(joinUrl))
                throw new InvalidOperationException("Сервер вернул ссылку с неподдерживаемой схемой.");
            AddLog($"Reconnect: открывается подключение к {target.Name}");
            Process.Start(new ProcessStartInfo { FileName = joinUrl, UseShellExecute = true });
            _reconnect.MarkOpened(target.Key, now, AddLog);
            StateText.Text = $"Ждём входа в Squad · попытка {_reconnect.Attempt} · повтор с {_reconnect.NextAttemptAt.LocalDateTime:HH:mm:ss}";
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception)
        {
            _reconnect.MarkFailed(target.Key, now, AddLog);
            StateText.Text = "Не удалось открыть Steam";
            AddLog($"Reconnect: ошибка запуска Steam: {ex.Message}");
        }
    }

    private async Task HandleSessionExpiredAsync()
    {
        AddLog("Сессия истекла — требуется повторный вход через Steam");
        if (_enabled)
            await StopAsync();
        await RunBusy(_hub.DisconnectAsync);
        _servers.Clear();
        UpdateAccount();
        ShowFromTray();
    }

    private async Task RunBusy(Func<Task> action, bool resetOnError = false)
    {
        _busy = true;
        LogoutButton.IsEnabled = RetryButton.IsEnabled = ToggleButton.IsEnabled = RefreshButton.IsEnabled = false;
        try { await action(); }
        catch (Exception ex)
        {
            AddLog($"Ошибка: {ex.Message}");
            if (resetOnError)
            {
                _enabled = false;
                _reconnect.Clear();
                ToggleButton.Content = "Запустить";
                StateText.Text = "Ошибка запуска";
                TargetText.Text = "Проверьте соединение и повторите запуск";
                ActiveBadge.Visibility = RetryButton.Visibility = Visibility.Collapsed;
            }
        }
        finally
        {
            _busy = false;
            LogoutButton.IsEnabled = RetryButton.IsEnabled = ToggleButton.IsEnabled = RefreshButton.IsEnabled = _auth.Current is not null;
        }
    }

    private void UpdateAccount()
    {
        var account = _auth.Current;
        var loggedIn = account is not null;
        LogoutButton.IsEnabled = loggedIn;
        if (!loggedIn)
        {
            ServerSummary.Text = "НЕТ ДАННЫХ";
            FleetText.Text = "Нет данных о серверах";
            SeedText.Text = string.Empty;
        }
        AccountText.Text = account?.Username ?? "Steam не подключён";
        AccountSubtext.Text = account?.SteamId ?? "Авторизуйтесь для запуска";
        AccountDot.Fill = new SolidColorBrush((Color)ColorConverter.ConvertFromString(loggedIn ? "#FF29D67C" : "#FF676B74"));
        LoginButton.Visibility = loggedIn ? Visibility.Collapsed : Visibility.Visible;
        LogoutButton.Visibility = loggedIn ? Visibility.Visible : Visibility.Collapsed;
        ToggleButton.Visibility = loggedIn ? Visibility.Visible : Visibility.Collapsed;
        RefreshButton.Visibility = loggedIn ? Visibility.Visible : Visibility.Collapsed;
        ToggleButton.IsEnabled = loggedIn;
        RefreshButton.IsEnabled = loggedIn;
        if (!_enabled)
            TargetText.Text = loggedIn ? "Готов к запуску" : "Войдите через Steam, чтобы начать";
    }

    private void AddLog(string message)
    {
        _log.Write(message);
    }

    private void AppendLogEntry(string entry)
    {
        _logs.Add(entry);
        while (_logs.Count > 200) _logs.RemoveAt(0);
        LogsList.ScrollIntoView(_logs.LastOrDefault());
    }

    private async Task StartFromScheduleAsync()
    {
        ScheduledStartStatusText.Text = "Планировщик выполнил запуск";
        AddLog("Планировщик: получен запуск --scheduled-start");
        if (_auth.Current is null)
        {
            AddLog("Планировщик: автозапуск пропущен — сначала требуется вход через Steam");
            ShowFromTray();
            return;
        }

        if (!_enabled)
            await StartAsync();
        if (_enabled)
        {
            Hide();
            AddLog("Планировщик: автосидер запущен, окно скрыто в область уведомлений");
        }
    }

    private void ShowFromTray()
    {
        Show();
        WindowState = WindowState.Normal;
        Activate();
    }

    private void OnClosing(object? sender, CancelEventArgs e)
    {
        if (_exitRequested)
            return;
        e.Cancel = true;
        Hide();
        AddLog("Окно закрыто; клиент продолжает работать в области уведомлений");
        if (!_trayNoticeShown)
        {
            _trayNoticeShown = true;
            _tray.ShowHiddenNotice();
        }
    }

    private async Task ExitAsync()
    {
        if (Interlocked.CompareExchange(ref _exitState, 1, 0) != 0)
            return;

        var shutdownRequested = false;
        _exitRequested = true;
        AddLog("Завершение работы клиента");
        TryCleanup(_hardwareStop.Cancel, "Не удалось остановить мониторинг оборудования");
        TryCleanup(_runtime.Dispose, "Не удалось освободить системные службы");

        try
        {
            await _hub.DisposeAsync();
        }
        catch (Exception ex)
        {
            _log.Write(ex, "Не удалось закрыть Hub-соединение");
        }
        finally
        {
            TryCleanup(_tray.Dispose, "Не удалось удалить значок области уведомлений");
            TryCleanup(Close, "Не удалось закрыть главное окно");
            try
            {
                System.Windows.Application.Current.Shutdown();
                shutdownRequested = true;
            }
            catch (Exception ex)
            {
                _log.Write(ex, "Не удалось завершить приложение");
            }

            if (!shutdownRequested)
            {
                _exitRequested = false;
                Interlocked.Exchange(ref _exitState, 0);
            }
        }
    }

    private void TryCleanup(Action cleanup, string failureMessage)
    {
        try
        {
            cleanup();
        }
        catch (Exception ex)
        {
            _log.Write(ex, failureMessage);
        }
    }

    private void ShowActiveBadge()
    {
        ActiveBadge.Opacity = 0;
        ActiveBadge.Visibility = Visibility.Visible;
        ActiveBadge.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(220))
        {
            EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut }
        });
    }

    private void ToggleMaximize()
    {
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
        MaximizeButton.Content = WindowState == WindowState.Maximized ? "❐" : "□";
        MaximizeButton.ToolTip = WindowState == WindowState.Maximized ? "Восстановить" : "Развернуть";
    }

    private void ApplyMaximizedBounds()
    {
        if (WindowState != WindowState.Maximized) return;
        var area = SystemParameters.WorkArea;
        MaxWidth = area.Width;
        MaxHeight = area.Height;
    }

    // Push remains the normal path. Only ask for a fresh invite if the stream went quiet.
    private async Task WatchStatusAsync(CancellationToken cancellationToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(5));
        try
        {
            while (await timer.WaitForNextTickAsync(cancellationToken))
            {
                if (!_enabled || _busy || _loggingOut || !_hub.IsConnected ||
                    Environment.TickCount64 - _lastStatusAt < 30_000) continue;
                _lastStatusAt = Environment.TickCount64;
                try { await _hub.RefreshAsync(); }
                catch (Exception ex) { AddLog($"Не удалось проверить цель: {ex.Message}"); }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
    }

    private async Task MonitorHardwareAsync(CancellationToken cancellationToken)
    {
        HardwareMonitorService? monitor = null;
        var retryAt = DateTime.MinValue;
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                HardwareSnapshot snapshot = new(null, null, null, null, null, []);
                if (DateTime.UtcNow >= retryAt)
                {
                    try
                    {
                        monitor ??= await Task.Run(() => new HardwareMonitorService(), cancellationToken);
                        snapshot = await Task.Run(monitor.Read, cancellationToken);
                        cancellationToken.ThrowIfCancellationRequested();
                        ApplyHardwareSnapshot(snapshot);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        AddLog($"Датчики системы недоступны: {ex.Message}");
                        retryAt = DateTime.UtcNow.AddMinutes(1);
                    }
                }
                if (_auth.Current is not null && !_loggingOut)
                {
                    try
                    {
                        await _hub.ReportTelemetryAsync(new ClientTelemetryReport(
                            _runtime.DeviceId,
                            Environment.MachineName,
                            Assembly.GetExecutingAssembly().GetName().Version?.ToString() ?? "1.0.0",
                            _enabled,
                            _runtime.IsSquadRunning(),
                            _runtime.ShutdownAtUtc,
                            _runtime.ScheduledAction,
                            new ClientTelemetryPoint(
                                DateTime.UtcNow,
                                snapshot.CpuLoad,
                                snapshot.CpuTemperature,
                                snapshot.MemoryLoad,
                                snapshot.MemoryUsedGigabytes,
                                snapshot.MemoryTotalGigabytes,
                                snapshot.Gpus.Select(gpu => new ClientGpuTelemetry(
                                    gpu.Name, gpu.Load, gpu.Temperature)).ToArray())));
                    }
                    catch (Exception ex)
                    {
                        AddLog($"Telemetry не отправлена: {ex.Message}");
                    }
                }
                await Task.Delay(TimeSpan.FromSeconds(2), cancellationToken);
            }
        }
        catch (OperationCanceledException) { }
        finally { monitor?.Dispose(); }
    }

    private void ApplyHardwareSnapshot(HardwareSnapshot snapshot)
    {
        AppendHistory(_cpuHistory, snapshot.CpuLoad);
        AppendHistory(_memoryHistory, snapshot.MemoryLoad);

        _systemMetrics.Clear();
        _systemMetrics.Add(new MetricDisplay(
            "CPU",
            FormatPercent(snapshot.CpuLoad),
            FormatTemperature(snapshot.CpuTemperature),
            _cpuHistory.ToArray(),
            Brush("#FFFF7A1A"),
            Brush("#FFFFB15C")));
        _systemMetrics.Add(new MetricDisplay(
            "ОПЕРАТИВНАЯ ПАМЯТЬ",
            FormatPercent(snapshot.MemoryLoad),
            FormatMemory(snapshot.MemoryUsedGigabytes, snapshot.MemoryTotalGigabytes),
            _memoryHistory.ToArray(),
            Brush("#FF29D67C"),
            Brush("#FF4AE697")));
        for (var index = 0; index < snapshot.Gpus.Count; index++)
        {
            var gpu = snapshot.Gpus.ElementAt(index);
            if (!_gpuHistories.TryGetValue(gpu.Name, out var history))
            {
                history = new Queue<double>();
                _gpuHistories[gpu.Name] = history;
            }
            AppendHistory(history, gpu.Load);
            var stroke = index % 2 == 0 ? "#FFFBBF24" : "#FF7DD3FC";
            _systemMetrics.Add(new MetricDisplay(
                gpu.Name.ToUpperInvariant(),
                FormatPercent(gpu.Load),
                FormatTemperature(gpu.Temperature),
                history.ToArray(),
                Brush(stroke),
                Brush(stroke)));
        }
    }

    private static void AppendHistory(Queue<double> history, double? value)
    {
        history.Enqueue(Math.Clamp(value ?? 0, 0, 100));
        while (history.Count > 60) history.Dequeue();
    }

    private static string FormatPercent(double? value) => value.HasValue ? $"{value.Value:0.0} %" : "— %";
    private static string FormatTemperature(double? value) => value.HasValue ? $"{value.Value:0.0} °C" : "— °C";
    private static string FormatMemory(double? used, double? total) =>
        used.HasValue && total.HasValue ? $"{used.Value:0.0} / {total.Value:0.0} ГБ" : "— / — ГБ";

    private async Task HandleRemoteCommandAsync(ClientCommandMessage command)
    {
        var succeeded = false;
        string? error = null;
        try
        {
            switch (command.Command)
            {
                case "start_seeding":
                    await Dispatcher.InvokeAsync(async () =>
                    {
                        if (!_enabled)
                            await StartAsync();
                        if (!_enabled) throw new InvalidOperationException("Не удалось запустить автосидер.");
                    }).Task.Unwrap();
                    break;
                case "stop_seeding":
                    await Dispatcher.InvokeAsync(async () => await StopAsync()).Task.Unwrap();
                    break;
                case "close_squad":
                    await _runtime.CloseSquadAsync();
                    break;
                case "shutdown_pc":
                    await _hub.AcknowledgeCommandAsync(new ClientCommandAcknowledgement(
                        command.RequestId, _runtime.DeviceId, command.Command, true, null));
                    ClientRuntimeService.ShutdownComputer();
                    return;
                case "set_shutdown" when command.ShutdownAtUtc.HasValue:
                    _runtime.SetShutdown(command.ShutdownAtUtc.Value, command.ScheduledAction ?? "shutdown_pc");
                    break;
                case "cancel_shutdown":
                    _runtime.CancelShutdown();
                    break;
                default:
                    throw new InvalidOperationException("Неизвестная команда");
            }
            succeeded = true;
            AddLog($"Выполнена удалённая команда: {command.Command}");
        }
        catch (Exception ex)
        {
            error = ex.Message;
            AddLog($"Ошибка удалённой команды: {ex.Message}");
        }

        await _hub.AcknowledgeCommandAsync(new ClientCommandAcknowledgement(
            command.RequestId, _runtime.DeviceId, command.Command, succeeded, error));
    }

    private void ScheduleShutdownClick(object sender, RoutedEventArgs e)
    {
        if (ShutdownDatePicker.SelectedDate is not { } date ||
            !TimeOnly.TryParseExact(ShutdownTimeText.Text, ["H:mm", "HH:mm"], out var time))
        {
            AddLog("Укажите дату и время выключения");
            return;
        }

        var local = DateTime.SpecifyKind(date.Date + time.ToTimeSpan(), DateTimeKind.Local);
        ChangeTimer(() => _runtime.SetShutdown(local.ToUniversalTime(), GetScheduledAction()));
    }

    private void ScheduleShutdownDelayClick(object sender, RoutedEventArgs e)
    {
        if (!int.TryParse(ShutdownDelayMinutesText.Text, out var minutes) || minutes <= 0)
        {
            AddLog("Укажите положительное количество минут");
            return;
        }

        ChangeTimer(() => _runtime.SetShutdown(DateTime.UtcNow.AddMinutes(minutes), GetScheduledAction()));
    }

    private void CancelShutdownClick(object sender, RoutedEventArgs e)
    {
        try { _runtime.CancelShutdown(); }
        catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException)
        {
            UpdateShutdownSchedule(null);
            ShutdownStatusText.Text = "Отменено до перезапуска. Не удалось сохранить отмену.";
            AddLog($"Не удалось сохранить отмену таймера: {ex.Message}");
        }
    }

    private void ChangeTimer(Action change)
    {
        try { change(); }
        catch (Exception ex) when (ex is ArgumentException or System.IO.IOException or UnauthorizedAccessException)
        {
            AddLog($"Не удалось изменить таймер: {ex.Message}");
            ShutdownStatusText.Text = _runtime.ShutdownAtUtc is { } time
                ? $"Ошибка. Таймер остался на {time.ToLocalTime():dd.MM HH:mm}"
                : "Таймер не установлен. Подробности в журнале.";
        }
    }

    private void ScheduleAutoseederClick(object sender, RoutedEventArgs e)
    {
        if (_auth.Current is null)
        {
            AddLog("Планировщик: сначала войдите через Steam");
            return;
        }
        if (ScheduledStartDatePicker.SelectedDate is not { } date ||
            !TimeOnly.TryParseExact(ScheduledStartTimeText.Text, ["H:mm", "HH:mm"], out var time))
        {
            AddLog("Планировщик: укажите корректные дату и время запуска");
            return;
        }

        var localStart = DateTime.SpecifyKind(date.Date + time.ToTimeSpan(), DateTimeKind.Local);
        try
        {
            _scheduledStart.Schedule(localStart, WakeToRunCheckBox.IsChecked == true);
            ScheduledStartStatusText.Text = $"Запуск запланирован на {localStart:dd.MM.yyyy в HH:mm}";
            AddLog($"Планировщик: задача создана на {localStart:O}; WakeToRun={WakeToRunCheckBox.IsChecked == true}");
        }
        catch (Exception ex)
        {
            ScheduledStartStatusText.Text = "Не удалось создать задачу. Подробности в журнале.";
            AddLog($"Планировщик: не удалось создать задачу: {ex.Message}");
        }
    }

    private void RemoveScheduledAutoseederClick(object sender, RoutedEventArgs e)
    {
        try
        {
            _scheduledStart.Remove();
            ScheduledStartStatusText.Text = "Автозапуск не запланирован";
            AddLog("Планировщик: задача автозапуска удалена");
        }
        catch (Exception ex)
        {
            ScheduledStartStatusText.Text = "Не удалось удалить задачу. Подробности в журнале.";
            AddLog($"Планировщик: не удалось удалить задачу: {ex.Message}");
        }
    }

    private void UpdateShutdownSchedule(DateTime? shutdownAtUtc)
    {
        if (shutdownAtUtc is { } utc)
        {
            var local = utc.ToLocalTime();
            ShutdownDatePicker.SelectedDate = local.Date;
            ShutdownTimeText.Text = local.ToString("HH:mm");
            ShutdownStatusText.Text = _runtime.ScheduledAction == "close_squad"
                ? $"Squad закроется {local:dd.MM.yyyy в HH:mm}"
                : $"ПК выключится {local:dd.MM.yyyy в HH:mm}";
            CloseSquadTimerRadio.IsChecked = _runtime.ScheduledAction == "close_squad";
            ShutdownPcTimerRadio.IsChecked = _runtime.ScheduledAction != "close_squad";
            CancelShutdownButton.IsEnabled = true;
        }
        else
        {
            var next = DateTime.Now.AddHours(1);
            ShutdownDatePicker.SelectedDate = next.Date;
            ShutdownTimeText.Text = next.ToString("HH:mm");
            ShutdownStatusText.Text = "Таймер не запланирован";
            CancelShutdownButton.IsEnabled = false;
        }
    }

    private string GetScheduledAction() =>
        CloseSquadTimerRadio.IsChecked == true ? "close_squad" : "shutdown_pc";

    private static SolidColorBrush Brush(string color) =>
        new((Color)ColorConverter.ConvertFromString(color));

    private sealed record MetricDisplay(
        string Title,
        string Value,
        string Secondary,
        double[] Values,
        SolidColorBrush Stroke,
        SolidColorBrush SecondaryBrush);
}
