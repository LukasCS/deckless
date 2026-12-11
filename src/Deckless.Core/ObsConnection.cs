namespace Deckless.Obs;

public enum ObsConnectionState
{
    Disconnected,
    Connecting,
    Connected,
    AuthenticationFailed,
}

/// <summary>
/// Keeps one ObsClient connected. When the connection drops it reconnects with a delay that doubles
/// from <see cref="ReconnectDelay"/> up to <see cref="MaxReconnectDelay"/>. A wrong password stops retrying,
/// because trying the same password again cannot work.
/// </summary>
public sealed class ObsConnection : ISceneSwitcher, IAsyncDisposable
{
    private readonly Uri _uri;
    private readonly string? _password;
    private readonly TimeSpan _requestTimeout;
    private readonly CancellationTokenSource _stop = new();
    private readonly object _gate = new();
    private ObsClient? _client;
    private Task? _supervisor;
    private TaskCompletionSource _disconnected = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public ObsConnection(Uri uri, string? password, TimeSpan? requestTimeout = null)
    {
        _uri = uri ?? throw new ArgumentNullException(nameof(uri));
        _password = password;
        _requestTimeout = requestTimeout ?? TimeSpan.FromSeconds(5);
    }

    public TimeSpan ReconnectDelay { get; init; } = TimeSpan.FromSeconds(1);

    public TimeSpan MaxReconnectDelay { get; init; } = TimeSpan.FromSeconds(30);

    public ObsConnectionState State { get; private set; } = ObsConnectionState.Disconnected;

    /// <summary>The last error message, for the tray tooltip.</summary>
    public string? LastError { get; private set; }

    public int ConnectCount { get; private set; }

    public event Action<string>? ProgramSceneChanged;

    public event Action<ObsConnectionState>? StateChanged;

    public void Start()
    {
        lock (_gate)
        {
            _supervisor ??= Task.Run(() => SuperviseAsync(_stop.Token));
        }
    }

    /// <summary>Waits until the state is Connected (or the timeout passes).</summary>
    public async Task<bool> WaitConnectedAsync(TimeSpan timeout)
    {
        DateTime end = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < end)
        {
            if (State == ObsConnectionState.Connected)
            {
                return true;
            }

            await Task.Delay(10).ConfigureAwait(false);
        }

        return State == ObsConnectionState.Connected;
    }

    public async Task<IReadOnlyList<string>> GetSceneNamesAsync(CancellationToken cancellationToken = default)
    {
        ObsSceneList list = await Current().GetSceneListAsync(cancellationToken).ConfigureAwait(false);
        return list.NamesTopToBottom;
    }

    public Task<string> GetProgramSceneAsync(CancellationToken cancellationToken = default) =>
        Current().GetProgramSceneAsync(cancellationToken);

    public Task SetProgramSceneAsync(string sceneName, CancellationToken cancellationToken = default) =>
        Current().SetProgramSceneAsync(sceneName, cancellationToken);

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync().ConfigureAwait(false);
        lock (_gate)
        {
            _disconnected.TrySetResult();
        }

        if (_supervisor is not null)
        {
            try
            {
                await _supervisor.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
        }

        _stop.Dispose();
    }

    private ObsClient Current()
    {
        ObsClient? client = _client;
        if (client is null || !client.IsConnected)
        {
            throw new ObsNotConnectedException(LastError is null ? "Not connected to OBS." : "Not connected to OBS: " + LastError);
        }

        return client;
    }

    private async Task SuperviseAsync(CancellationToken ct)
    {
        TimeSpan delay = ReconnectDelay;
        while (!ct.IsCancellationRequested)
        {
            SetState(ObsConnectionState.Connecting);
            var client = new ObsClient(_requestTimeout);
            TaskCompletionSource closed;
            lock (_gate)
            {
                closed = _disconnected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            }

            client.ProgramSceneChanged += name => ProgramSceneChanged?.Invoke(name);
            client.Closed += reason =>
            {
                LastError = reason;
                closed.TrySetResult();
            };

            try
            {
                await client.ConnectAsync(_uri, _password, ct).ConfigureAwait(false);
                _client = client;
                ConnectCount++;
                LastError = null;
                delay = ReconnectDelay;
                SetState(ObsConnectionState.Connected);
                await closed.Task.WaitAsync(ct).ConfigureAwait(false);
            }
            catch (ObsAuthenticationException ex)
            {
                LastError = ex.Message;
                _client = null;
                await client.DisposeAsync().ConfigureAwait(false);
                SetState(ObsConnectionState.AuthenticationFailed);
                return;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                _client = null;
                await client.DisposeAsync().ConfigureAwait(false);
                break;
            }
            catch (Exception ex) when (ex is ObsException or System.Net.WebSockets.WebSocketException or OperationCanceledException or System.Text.Json.JsonException or KeyNotFoundException or InvalidOperationException)
            {
                LastError = ex.Message;
            }

            _client = null;
            await client.DisposeAsync().ConfigureAwait(false);
            SetState(ObsConnectionState.Disconnected);

            try
            {
                await Task.Delay(delay, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }

            delay = TimeSpan.FromTicks(Math.Min(delay.Ticks * 2, MaxReconnectDelay.Ticks));
        }

        SetState(ObsConnectionState.Disconnected);
    }

    private void SetState(ObsConnectionState state)
    {
        if (State == state)
        {
            return;
        }

        State = state;
        StateChanged?.Invoke(state);
    }
}
