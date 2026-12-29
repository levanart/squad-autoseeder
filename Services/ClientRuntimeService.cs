using System.Diagnostics;
using System.IO;
using System.Text.Json;

namespace Autoseeder.Client.Services;

internal sealed class ClientRuntimeService : IDisposable
{
    private readonly string _settingsPath;
    private static readonly string DefaultSettingsPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "5thMR", "Autoseeder", "client-settings.json");
    private readonly object _sync = new();
    private readonly TimeProvider _clock;
    private readonly Func<string, Task> _execute;
    private ITimer? _shutdownTimer;

    public string DeviceId { get; private set; } = Guid.NewGuid().ToString("N");
    public DateTime? ShutdownAtUtc { get; private set; }
    public string ScheduledAction { get; private set; } = "shutdown_pc";
    public event Action<DateTime?>? ShutdownScheduleChanged;
    public event Action<Exception>? TimerFailed;
    public event Func<Task>? BeforeCloseSquad;

    public ClientRuntimeService() : this(DefaultSettingsPath, TimeProvider.System, null) { }

    internal ClientRuntimeService(string settingsPath, TimeProvider clock, Func<string, Task>? execute)
    {
        _settingsPath = settingsPath;
        _clock = clock;
        _execute = execute ?? ExecuteAsync;
        Load();
        ArmTimer();
    }

    public bool IsSquadRunning()
    {
        var processes = GetSquadProcesses();
        foreach (var process in processes) process.Dispose();
        return processes.Count > 0;
    }

    public async Task CloseSquadAsync()
    {
        if (BeforeCloseSquad is not null) await BeforeCloseSquad();
        var processes = GetSquadProcesses();
        foreach (var process in processes)
        {
            using (process)
            {
                try
                {
                    if (process.CloseMainWindow() && await WaitForExitAsync(process, TimeSpan.FromSeconds(5)))
                        continue;
                    process.Kill(entireProcessTree: true);
                    await WaitForExitAsync(process, TimeSpan.FromSeconds(5));
                }
                catch (InvalidOperationException) { }
            }
        }
    }

    public void SetShutdown(DateTime shutdownAtUtc, string scheduledAction = "shutdown_pc")
    {
        if (shutdownAtUtc <= _clock.GetUtcNow().UtcDateTime.AddSeconds(10))
            throw new ArgumentOutOfRangeException(nameof(shutdownAtUtc), "Время выключения должно быть в будущем.");
        if (scheduledAction is not ("shutdown_pc" or "close_squad"))
            throw new ArgumentException("Неизвестное действие таймера.", nameof(scheduledAction));
        lock (_sync)
        {
            Save(shutdownAtUtc, scheduledAction);
            ShutdownAtUtc = shutdownAtUtc;
            ScheduledAction = scheduledAction;
            ArmTimer();
        }
        ShutdownScheduleChanged?.Invoke(ShutdownAtUtc);
    }

    public void CancelShutdown()
    {
        lock (_sync)
        {
            ShutdownAtUtc = null;
            _shutdownTimer?.Dispose();
            _shutdownTimer = null;
            Save(null, ScheduledAction);
        }
        ShutdownScheduleChanged?.Invoke(null);
    }

    public static void ShutdownComputer()
    {
        Process.Start(new ProcessStartInfo
        {
            FileName = "shutdown.exe",
            Arguments = "/s /t 0",
            UseShellExecute = false,
            CreateNoWindow = true
        });
    }

    private void ArmTimer()
    {
        _shutdownTimer?.Dispose();
        _shutdownTimer = null;
        if (ShutdownAtUtc is not { } target) return;
        var due = target - _clock.GetUtcNow().UtcDateTime;
        if (due <= TimeSpan.Zero)
        {
            ShutdownAtUtc = null;
            return;
        }
        // A disposed timer may already have queued a callback. Only the current timer can fire.
        ITimer? timer = null;
        timer = _clock.CreateTimer(async _ =>
        {
            try
            {
                string action;
                lock (_sync)
                {
                    if (_shutdownTimer != timer) return;
                    if (_clock.GetUtcNow().UtcDateTime < target)
                    {
                        ArmTimer();
                        return;
                    }
                    action = ScheduledAction;
                    _shutdownTimer?.Dispose();
                    _shutdownTimer = null;
                    ShutdownAtUtc = null;
                    Save(ShutdownAtUtc, ScheduledAction);
                }
                ShutdownScheduleChanged?.Invoke(null);
                await _execute(action);
            }
            catch (Exception ex) { TimerFailed?.Invoke(ex); }
        }, null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        _shutdownTimer = timer;
        timer.Change(due > TimeSpan.FromDays(1) ? TimeSpan.FromDays(1) : due, Timeout.InfiniteTimeSpan);
    }

    private async Task ExecuteAsync(string action)
    {
        if (action == "close_squad") await CloseSquadAsync();
        else if (action == "shutdown_pc") ShutdownComputer();
    }

    private void Load()
    {
        try
        {
            if (!File.Exists(_settingsPath)) { Save(ShutdownAtUtc, ScheduledAction); return; }
            var settings = JsonSerializer.Deserialize<ClientSettings>(File.ReadAllText(_settingsPath));
            if (settings is null) return;
            DeviceId = string.IsNullOrWhiteSpace(settings.DeviceId) ? DeviceId : settings.DeviceId;
            if (settings.ScheduledAction is not (null or "shutdown_pc" or "close_squad")) return;
            ShutdownAtUtc = settings.ShutdownAtUtc > _clock.GetUtcNow().UtcDateTime ? settings.ShutdownAtUtc : null;
            ScheduledAction = settings.ScheduledAction == "close_squad" ? "close_squad" : "shutdown_pc";
        }
        catch (JsonException) { }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private void Save(DateTime? target, string action)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_settingsPath)!);
        var temp = _settingsPath + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(new ClientSettings(DeviceId, target, action)));
        File.Move(temp, _settingsPath, overwrite: true);
    }

    private static List<Process> GetSquadProcesses()
    {
        var names = new[] { "SquadGame", "SquadGame_BE", "Squad", "SquadGame-Win64-Shipping" };
        return names.SelectMany(Process.GetProcessesByName)
            .GroupBy(x => x.Id)
            .Select(x => x.First())
            .ToList();
    }

    private static async Task<bool> WaitForExitAsync(Process process, TimeSpan timeout)
    {
        using var stop = new CancellationTokenSource(timeout);
        try { await process.WaitForExitAsync(stop.Token); return true; }
        catch (OperationCanceledException) { return false; }
    }

    public void Dispose()
    {
        lock (_sync)
        {
            _shutdownTimer?.Dispose();
            _shutdownTimer = null;
        }
    }

    private sealed record ClientSettings(string DeviceId, DateTime? ShutdownAtUtc, string? ScheduledAction);
}
