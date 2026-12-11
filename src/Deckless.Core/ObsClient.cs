using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Deckless.Obs;

public sealed record ObsScene(string Name, int Index);

public sealed record ObsSceneList(string? CurrentProgramScene, IReadOnlyList<ObsScene> Scenes)
{
    /// <summary>Scene names from the top of OBS's scene list to the bottom.</summary>
    public IReadOnlyList<string> NamesTopToBottom =>
        Scenes.OrderByDescending(s => s.Index).Select(s => s.Name).ToList();
}

/// <summary>
/// One connection to obs-websocket 5.x. It identifies (with a password when OBS asks for one),
/// sends requests, matches answers by request id, and raises scene-change events.
/// </summary>
public sealed class ObsClient : IAsyncDisposable
{
    private readonly ClientWebSocket _socket = new();
    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private readonly ConcurrentDictionary<string, TaskCompletionSource<JsonElement>> _pending = new();
    private readonly CancellationTokenSource _lifetime = new();
    private readonly TimeSpan _requestTimeout;
    private Task? _receiveLoop;
    private long _nextRequestId;
    private int _closed;

    public ObsClient(TimeSpan? requestTimeout = null)
    {
        _requestTimeout = requestTimeout ?? TimeSpan.FromSeconds(5);
        _socket.Options.AddSubProtocol(ObsProtocol.SubProtocol);
        _socket.Options.KeepAliveInterval = TimeSpan.FromSeconds(15);
    }

    /// <summary>Raised from the receive loop when OBS's program scene changes.</summary>
    public event Action<string>? ProgramSceneChanged;

    /// <summary>Raised once when the connection ends after a successful identify.</summary>
    public event Action<string>? Closed;

    public bool IsConnected => Volatile.Read(ref _closed) == 0 && _receiveLoop is not null && _socket.State == WebSocketState.Open;

    public string? ObsWebSocketVersion { get; private set; }

    public async Task ConnectAsync(Uri uri, string? password, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(uri);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(_requestTimeout);
        CancellationToken ct = timeout.Token;

        await _socket.ConnectAsync(uri, ct).ConfigureAwait(false);

        JsonElement hello = await ReceiveMessageAsync(ct).ConfigureAwait(false)
            ?? throw new ObsException(CloseDescription("OBS closed the connection before saying hello"));
        if (hello.GetProperty("op").GetInt32() != ObsProtocol.OpCode.Hello)
        {
            throw new ObsException("The first message from OBS was not Hello.");
        }

        JsonElement helloData = hello.GetProperty("d");
        if (helloData.TryGetProperty("obsWebSocketVersion", out JsonElement version))
        {
            ObsWebSocketVersion = version.GetString();
        }

        var identify = new JsonObject
        {
            ["rpcVersion"] = ObsProtocol.RpcVersion,
            ["eventSubscriptions"] = ObsProtocol.ScenesEventSubscription,
        };

        if (helloData.TryGetProperty("authentication", out JsonElement auth))
        {
            if (string.IsNullOrEmpty(password))
            {
                throw new ObsAuthenticationException("OBS asks for a password, and none is configured.");
            }

            identify["authentication"] = ObsAuth.BuildAuthString(
                password,
                auth.GetProperty("salt").GetString() ?? "",
                auth.GetProperty("challenge").GetString() ?? "");
        }

        await SendAsync(new JsonObject { ["op"] = ObsProtocol.OpCode.Identify, ["d"] = identify }, ct).ConfigureAwait(false);

        JsonElement? identified = await ReceiveMessageAsync(ct).ConfigureAwait(false);
        if (identified is null)
        {
            if ((int?)_socket.CloseStatus == ObsProtocol.CloseCode.AuthenticationFailed)
            {
                throw new ObsAuthenticationException("OBS refused the password.");
            }

            throw new ObsException(CloseDescription("OBS closed the connection during identify"));
        }

        if (identified.Value.GetProperty("op").GetInt32() != ObsProtocol.OpCode.Identified)
        {
            throw new ObsException("OBS did not answer Identify with Identified.");
        }

        _receiveLoop = Task.Run(() => ReceiveLoopAsync(_lifetime.Token), CancellationToken.None);
    }

    public async Task<JsonElement> RequestAsync(string requestType, JsonObject? requestData = null, CancellationToken cancellationToken = default)
    {
        if (!IsConnected)
        {
            throw new ObsNotConnectedException("Not connected to OBS.");
        }

        string id = Interlocked.Increment(ref _nextRequestId).ToString(System.Globalization.CultureInfo.InvariantCulture);
        var tcs = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[id] = tcs;
        try
        {
            var d = new JsonObject { ["requestType"] = requestType, ["requestId"] = id };
            if (requestData is not null)
            {
                d["requestData"] = requestData;
            }

            await SendAsync(new JsonObject { ["op"] = ObsProtocol.OpCode.Request, ["d"] = d }, cancellationToken).ConfigureAwait(false);

            JsonElement response = await tcs.Task.WaitAsync(_requestTimeout, cancellationToken).ConfigureAwait(false);
            JsonElement status = response.GetProperty("requestStatus");
            if (!status.GetProperty("result").GetBoolean())
            {
                string? comment = status.TryGetProperty("comment", out JsonElement c) ? c.GetString() : null;
                throw new ObsRequestException(requestType, status.GetProperty("code").GetInt32(), comment);
            }

            return response.TryGetProperty("responseData", out JsonElement data) ? data : default;
        }
        catch (TimeoutException ex)
        {
            throw new ObsException($"OBS did not answer {requestType} within {_requestTimeout.TotalSeconds:0.#} s.", ex);
        }
        finally
        {
            _pending.TryRemove(id, out _);
        }
    }

    public async Task<ObsSceneList> GetSceneListAsync(CancellationToken cancellationToken = default)
    {
        JsonElement data = await RequestAsync("GetSceneList", null, cancellationToken).ConfigureAwait(false);
        var scenes = new List<ObsScene>();
        foreach (JsonElement scene in data.GetProperty("scenes").EnumerateArray())
        {
            scenes.Add(new ObsScene(scene.GetProperty("sceneName").GetString() ?? "", scene.GetProperty("sceneIndex").GetInt32()));
        }

        string? current = data.TryGetProperty("currentProgramSceneName", out JsonElement c) ? c.GetString() : null;
        return new ObsSceneList(current, scenes);
    }

    public async Task<string> GetProgramSceneAsync(CancellationToken cancellationToken = default)
    {
        JsonElement data = await RequestAsync("GetCurrentProgramScene", null, cancellationToken).ConfigureAwait(false);
        JsonElement name = data.TryGetProperty("sceneName", out JsonElement n) ? n : data.GetProperty("currentProgramSceneName");
        return name.GetString() ?? "";
    }

    public Task SetProgramSceneAsync(string sceneName, CancellationToken cancellationToken = default) =>
        RequestAsync("SetCurrentProgramScene", new JsonObject { ["sceneName"] = sceneName }, cancellationToken);

    public async ValueTask DisposeAsync()
    {
        if (_socket.State == WebSocketState.Open)
        {
            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(1));
                await _socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "bye", cts.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is WebSocketException or OperationCanceledException)
            {
                // The socket is going away either way.
            }
        }

        await _lifetime.CancelAsync().ConfigureAwait(false);
        if (_receiveLoop is not null)
        {
            try
            {
                await _receiveLoop.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
        }

        MarkClosed("disposed");
        _socket.Dispose();
        _sendLock.Dispose();
        _lifetime.Dispose();
    }

    private async Task ReceiveLoopAsync(CancellationToken ct)
    {
        string reason = "connection closed";
        try
        {
            while (!ct.IsCancellationRequested)
            {
                JsonElement? message = await ReceiveMessageAsync(ct).ConfigureAwait(false);
                if (message is null)
                {
                    reason = CloseDescription("OBS closed the connection");
                    break;
                }

                Dispatch(message.Value);
            }
        }
        catch (OperationCanceledException)
        {
            reason = "disconnected";
        }
        catch (WebSocketException ex)
        {
            reason = "connection lost: " + ex.Message;
        }
        catch (JsonException ex)
        {
            reason = "OBS sent a message that is not valid JSON: " + ex.Message;
        }
        finally
        {
            MarkClosed(reason);
        }
    }

    private void Dispatch(JsonElement message)
    {
        int op = message.GetProperty("op").GetInt32();
        JsonElement d = message.GetProperty("d");
        if (op == ObsProtocol.OpCode.RequestResponse)
        {
            string? id = d.GetProperty("requestId").GetString();
            if (id is not null && _pending.TryGetValue(id, out TaskCompletionSource<JsonElement>? tcs))
            {
                tcs.TrySetResult(d);
            }
        }
        else if (op == ObsProtocol.OpCode.Event
            && d.GetProperty("eventType").GetString() == "CurrentProgramSceneChanged"
            && d.TryGetProperty("eventData", out JsonElement data))
        {
            ProgramSceneChanged?.Invoke(data.GetProperty("sceneName").GetString() ?? "");
        }
    }

    private void MarkClosed(string reason)
    {
        if (Interlocked.Exchange(ref _closed, 1) != 0)
        {
            return;
        }

        foreach (TaskCompletionSource<JsonElement> tcs in _pending.Values)
        {
            tcs.TrySetException(new ObsNotConnectedException("The OBS connection closed: " + reason));
        }

        if (_receiveLoop is not null)
        {
            Closed?.Invoke(reason);
        }
    }

    private string CloseDescription(string prefix) =>
        _socket.CloseStatus is { } status
            ? $"{prefix} (code {(int)status}{(string.IsNullOrEmpty(_socket.CloseStatusDescription) ? "" : ", " + _socket.CloseStatusDescription)})"
            : prefix;

    private async Task SendAsync(JsonObject message, CancellationToken ct)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(message.ToJsonString());
        await _sendLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await _socket.SendAsync(bytes, WebSocketMessageType.Text, endOfMessage: true, ct).ConfigureAwait(false);
        }
        catch (WebSocketException ex)
        {
            throw new ObsNotConnectedException("Could not send to OBS: " + ex.Message, ex);
        }
        finally
        {
            _sendLock.Release();
        }
    }

    /// <summary>Reads one whole text message. Returns null when the socket closes.</summary>
    private async Task<JsonElement?> ReceiveMessageAsync(CancellationToken ct)
    {
        var buffer = new byte[8192];
        using var stream = new MemoryStream();
        while (true)
        {
            WebSocketReceiveResult result = await _socket.ReceiveAsync(buffer, ct).ConfigureAwait(false);
            if (result.MessageType == WebSocketMessageType.Close)
            {
                if (_socket.State == WebSocketState.CloseReceived)
                {
                    try
                    {
                        await _socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, ct).ConfigureAwait(false);
                    }
                    catch (WebSocketException)
                    {
                    }
                }

                return null;
            }

            stream.Write(buffer, 0, result.Count);
            if (stream.Length > 16 * 1024 * 1024)
            {
                throw new JsonException("Message is larger than 16 MB.");
            }

            if (result.EndOfMessage)
            {
                using JsonDocument doc = JsonDocument.Parse(stream.ToArray());
                return doc.RootElement.Clone();
            }
        }
    }
}
