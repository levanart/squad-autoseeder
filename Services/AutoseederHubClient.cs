using Autoseeder.Client.Models;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.SignalR.Client;

namespace Autoseeder.Client.Services;

internal sealed class AutoseederHubClient : IAsyncDisposable
{
    private readonly AuthService _auth;
    private readonly SemaphoreSlim _connectionGate = new(1, 1);
    private readonly CancellationTokenSource _disposeToken = new();
    private HubConnection? _connection;
    private volatile bool _seedingRequested;
    private int _requestVersion;
    private int _recoveryRunning;
    public bool IsConnected => _connection?.State == HubConnectionState.Connected;
    public event Action<AutoseederStatus>? StatusChanged;
    public event Action<string>? Log;
    public event Action? ConnectionLost;
    public event Func<ClientCommandMessage, Task>? CommandReceived;

    public AutoseederHubClient(AuthService auth) => _auth = auth;

    public async Task ConnectAsync()
    {
        await _connectionGate.WaitAsync(_disposeToken.Token);
        try
        {
            if (_connection?.State is HubConnectionState.Connected or HubConnectionState.Connecting or HubConnectionState.Reconnecting)
                return;

            if (_connection is null)
                _connection = CreateConnection();

            Log?.Invoke("Hub: подключение к серверу");
            await _connection.StartAsync(_disposeToken.Token);
            Log?.Invoke("Hub: соединение установлено");
        }
        catch
        {
            if (_connection is not null)
            {
                await _connection.DisposeAsync();
                _connection = null;
            }
            throw;
        }
        finally
        {
            _connectionGate.Release();
        }
    }

    private HubConnection CreateConnection()
    {
        var connection = new HubConnectionBuilder()
            .WithUrl($"{AuthService.BaseUrl}/hubs/autoseeder", options =>
            {
                options.AccessTokenProvider = async () => await _auth.GetValidAccessToken();
                options.Transports = HttpTransportType.WebSockets;
                options.SkipNegotiation = true;
            })
            .WithAutomaticReconnect(new[] { TimeSpan.Zero, TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(15) })
            .Build();
        connection.On<AutoseederStatus>("StatusUpdate", status =>
        {
            if (_connection == connection && _auth.Current is not null)
                StatusChanged?.Invoke(status);
        });
        // The server pushes a fresh StatusUpdate the instant the live state a seeder's target
        // depends on actually changes (ServerStateBroadcastService.PushSeederStatusesAsync) -
        // reacting to CacheUpdate here too used to mean re-fetching the full status on every
        // unrelated server tick, for no benefit over just waiting for StatusUpdate.
        connection.On<ClientCommandMessage>("ClientCommand", async command =>
        {
            if (_connection == connection && _auth.Current is not null && CommandReceived is not null)
                await CommandReceived(command);
        });
        connection.Reconnecting += error =>
        {
            if (_connection == connection) ConnectionLost?.Invoke();
            Log?.Invoke($"Hub: соединение потеряно; встроенное переподключение начато{FormatError(error)}");
            return Task.CompletedTask;
        };
        connection.Reconnected += async connectionId =>
        {
            Log?.Invoke("Hub: соединение восстановлено; состояние автосидинга синхронизируется");
            if (!_seedingRequested || _connection != connection) return;
            try { await InvokeStartSeedingAsync(); }
            catch (Exception ex)
            {
                Log?.Invoke($"Не удалось восстановить сид: {ex.Message}");
                _ = RecoverClosedConnectionAsync();
            }
        };
        connection.Closed += error =>
        {
            if (_connection == connection) ConnectionLost?.Invoke();
            Log?.Invoke($"Hub: соединение закрыто после попыток восстановления{FormatError(error)}");
            if (_connection == connection && _seedingRequested && !_disposeToken.IsCancellationRequested)
                _ = RecoverClosedConnectionAsync();
            return Task.CompletedTask;
        };
        return connection;
    }

    public async Task StartAsync()
    {
        Interlocked.Increment(ref _requestVersion);
        _seedingRequested = true;
        try
        {
            await ConnectAsync();
            await InvokeStartSeedingAsync();
        }
        catch
        {
            _seedingRequested = false;
            await DisconnectAsync();
            throw;
        }
    }

    private async Task InvokeStartSeedingAsync()
    {
        if (!_seedingRequested) return;
        if (_connection?.State != HubConnectionState.Connected)
            throw new InvalidOperationException("Hub не подключён.");
        // StartSeeding already sends StatusUpdate before returning.
        await _connection.InvokeAsync<AutoseederStatus>("StartSeeding", _disposeToken.Token);
    }

    public async Task<AutoseederStatus> RefreshAsync()
    {
        var version = Volatile.Read(ref _requestVersion);
        await ConnectAsync();
        var connection = _connection ?? throw new InvalidOperationException("Hub не подключён.");
        var status = await connection.InvokeAsync<AutoseederStatus>("GetStatus", _disposeToken.Token);
        if (connection == _connection && version == Volatile.Read(ref _requestVersion))
            StatusChanged?.Invoke(status);
        return status;
    }

    public async Task StopAsync()
    {
        _seedingRequested = false;
        Interlocked.Increment(ref _requestVersion);
        if (_connection?.State != HubConnectionState.Connected) return;
        // A pending lobby publication can block subsequent hub calls for minutes.
        // Disconnect on timeout so a scheduled Squad close can still proceed.
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        try { await _connection.InvokeAsync<AutoseederStatus>("StopSeeding", timeout.Token); }
        catch
        {
            await DisconnectAsync();
            throw;
        }
    }

    public async Task ReportTelemetryAsync(ClientTelemetryReport report)
    {
        await ConnectAsync();
        await _connection!.InvokeAsync("ReportClientTelemetry", report);
    }

    public async Task AcknowledgeCommandAsync(ClientCommandAcknowledgement acknowledgement)
    {
        if (_connection?.State == HubConnectionState.Connected)
            await _connection.InvokeAsync("AcknowledgeClientCommand", acknowledgement);
    }

    public async Task DisconnectAsync()
    {
        _seedingRequested = false;
        Interlocked.Increment(ref _requestVersion);
        await _connectionGate.WaitAsync();
        try
        {
            var connection = _connection;
            _connection = null;
            if (connection is not null) await connection.DisposeAsync();
        }
        finally { _connectionGate.Release(); }
    }

    private async Task RecoverClosedConnectionAsync()
    {
        if (Interlocked.Exchange(ref _recoveryRunning, 1) != 0)
            return;
        try
        {
            var delays = new[] { 5, 15, 30, 60 };
            var attempt = 0;
            while (_seedingRequested && !_disposeToken.IsCancellationRequested)
            {
                var version = Volatile.Read(ref _requestVersion);
                var delaySeconds = delays[Math.Min(attempt, delays.Length - 1)];
                attempt++;
                Log?.Invoke($"Hub: фоновая попытка восстановления {attempt} через {delaySeconds} сек.");
                await Task.Delay(TimeSpan.FromSeconds(delaySeconds), _disposeToken.Token);
                if (!_seedingRequested || version != Volatile.Read(ref _requestVersion)) return;
                try
                {
                    await ConnectAsync();
                    if (!_seedingRequested || version != Volatile.Read(ref _requestVersion)) return;
                    await InvokeStartSeedingAsync();
                    Log?.Invoke("Hub: фоновое восстановление завершено");
                    return;
                }
                catch (SessionExpiredException ex)
                {
                    // Токены отозваны — переподключаться нечем, ждём повторного входа пользователя.
                    _seedingRequested = false;
                    Log?.Invoke($"Hub: восстановление прекращено — {ex.Message}");
                    return;
                }
                catch (Exception ex) when (!_disposeToken.IsCancellationRequested)
                {
                    Log?.Invoke($"Hub: попытка восстановления {attempt} не удалась: {ex.GetType().Name}: {ex.Message}");
                }
            }
        }
        catch (OperationCanceledException) { }
        finally
        {
            Interlocked.Exchange(ref _recoveryRunning, 0);
        }
    }

    private static string FormatError(Exception? error) =>
        error is null ? string.Empty : $": {error.GetType().Name}: {error.Message}";

    public async ValueTask DisposeAsync()
    {
        _seedingRequested = false;
        _disposeToken.Cancel();
        await DisconnectAsync();
        _disposeToken.Dispose();
        _connectionGate.Dispose();
    }
}
