using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Deckless.Obs;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace Deckless.FakeObs;

/// <summary>
/// A stand-in for OBS that speaks the parts of obs-websocket 5.x Deckless uses: Hello with an
/// authentication challenge, Identify, GetSceneList, GetCurrentProgramScene, SetCurrentProgramScene
/// and the CurrentProgramSceneChanged event. It keeps a log of requests so tests can check them.
/// </summary>
public sealed class FakeObsServer : IAsyncDisposable
{
    private readonly object _gate = new();
    private readonly List<string> _scenes;
    private readonly ConcurrentDictionary<int, Session> _sessions = new();
    private readonly ConcurrentQueue<string> _requestLog = new();
    private WebApplication? _app;
    private int _nextSession;
    private string _current;

    public FakeObsServer(IEnumerable<string> scenesTopToBottom, string? password = null)
    {
        _scenes = scenesTopToBottom.ToList();
        if (_scenes.Count == 0)
        {
            throw new ArgumentException("At least one scene is needed.", nameof(scenesTopToBottom));
        }

        _current = _scenes[0];
        Password = password;
    }

    public string? Password { get; }

    public int Port { get; private set; }

    public Uri Uri => new($"ws://127.0.0.1:{Port}");

    /// <summary>Delay added before each answer, to imitate a busy OBS.</summary>
    public TimeSpan ResponseDelay { get; set; }

    /// <summary>When true, requests get no answer at all (to test timeouts).</summary>
    public bool IgnoreRequests { get; set; }

    public string CurrentScene
    {
        get
        {
            lock (_gate)
            {
                return _current;
            }
        }
    }

    public int IdentifiedClients => _sessions.Values.Count(s => s.Identified);

    private int _failedAuthentications;

    public int FailedAuthentications => Volatile.Read(ref _failedAuthentications);

    public IReadOnlyList<string> RequestLog => _requestLog.ToArray();

    public async Task StartAsync(int port = 0)
    {
        WebApplicationBuilder builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls($"http://127.0.0.1:{port}");
        _app = builder.Build();
        _app.UseWebSockets();
        _app.Run(HandleAsync);
        await _app.StartAsync().ConfigureAwait(false);
        string address = _app.Urls.First();
        Port = new Uri(address).Port;
    }

    public async Task StopAsync()
    {
        if (_app is null)
        {
            return;
        }

        DropAllClients();
        await _app.StopAsync().ConfigureAwait(false);
        await _app.DisposeAsync().ConfigureAwait(false);
        _app = null;
    }

    public ValueTask DisposeAsync() => new(StopAsync());

    /// <summary>Imitates the streamer clicking a scene inside OBS.</summary>
    public Task SwitchFromObsAsync(string scene) => SetSceneAsync(scene);

    /// <summary>Cuts every connection without a close handshake.</summary>
    public void DropAllClients()
    {
        foreach (Session session in _sessions.Values)
        {
            session.Socket.Abort();
        }
    }

    private async Task HandleAsync(HttpContext context)
    {
        if (!context.WebSockets.IsWebSocketRequest)
        {
            context.Response.StatusCode = 400;
            return;
        }

        if (!context.WebSockets.WebSocketRequestedProtocols.Contains(ObsProtocol.SubProtocol))
        {
            context.Response.StatusCode = 400;
            return;
        }

        using WebSocket socket = await context.WebSockets.AcceptWebSocketAsync(ObsProtocol.SubProtocol).ConfigureAwait(false);
        int id = Interlocked.Increment(ref _nextSession);
        using var session = new Session(socket);
        _sessions[id] = session;
        try
        {
            await RunSessionAsync(session, context.RequestAborted).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is WebSocketException or OperationCanceledException or JsonException or InvalidOperationException or KeyNotFoundException)
        {
            // A dropped or misbehaving client ends its own session only.
        }
        finally
        {
            _sessions.TryRemove(id, out _);
        }
    }

    private async Task RunSessionAsync(Session session, CancellationToken ct)
    {
        string salt = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        string challenge = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        var hello = new JsonObject { ["obsWebSocketVersion"] = "5.x-fake", ["rpcVersion"] = ObsProtocol.RpcVersion };
        if (Password is not null)
        {
            hello["authentication"] = new JsonObject { ["challenge"] = challenge, ["salt"] = salt };
        }

        await session.SendAsync(new JsonObject { ["op"] = ObsProtocol.OpCode.Hello, ["d"] = hello }, ct).ConfigureAwait(false);

        while (session.Socket.State == WebSocketState.Open)
        {
            JsonElement? message = await ReceiveAsync(session.Socket, ct).ConfigureAwait(false);
            if (message is null)
            {
                return;
            }

            int op = message.Value.GetProperty("op").GetInt32();
            JsonElement d = message.Value.GetProperty("d");
            if (!session.Identified)
            {
                if (op != ObsProtocol.OpCode.Identify)
                {
                    await session.CloseAsync(ObsProtocol.CloseCode.NotIdentified, "Not identified", ct).ConfigureAwait(false);
                    return;
                }

                if (Password is not null)
                {
                    string expected = ObsAuth.BuildAuthString(Password, salt, challenge);
                    string? given = d.TryGetProperty("authentication", out JsonElement a) ? a.GetString() : null;
                    if (!string.Equals(expected, given, StringComparison.Ordinal))
                    {
                        Interlocked.Increment(ref _failedAuthentications);
                        await session.CloseAsync(ObsProtocol.CloseCode.AuthenticationFailed, "Authentication failed.", ct).ConfigureAwait(false);
                        return;
                    }
                }

                session.EventSubscriptions = d.TryGetProperty("eventSubscriptions", out JsonElement subs) ? subs.GetInt32() : 0;
                session.Identified = true;
                await session.SendAsync(new JsonObject
                {
                    ["op"] = ObsProtocol.OpCode.Identified,
                    ["d"] = new JsonObject { ["negotiatedRpcVersion"] = ObsProtocol.RpcVersion },
                }, ct).ConfigureAwait(false);
                continue;
            }

            if (op == ObsProtocol.OpCode.Identify)
            {
                await session.CloseAsync(ObsProtocol.CloseCode.AlreadyIdentified, "Already identified", ct).ConfigureAwait(false);
                return;
            }

            if (op == ObsProtocol.OpCode.Request)
            {
                _ = Task.Run(() => AnswerAsync(session, d.Clone(), ct), CancellationToken.None);
            }
        }
    }

    private async Task AnswerAsync(Session session, JsonElement d, CancellationToken ct)
    {
        string type = d.GetProperty("requestType").GetString() ?? "";
        string requestId = d.GetProperty("requestId").GetString() ?? "";
        JsonElement data = d.TryGetProperty("requestData", out JsonElement rd) ? rd : default;
        _requestLog.Enqueue(type + (data.ValueKind == JsonValueKind.Object && data.TryGetProperty("sceneName", out JsonElement sn) ? " " + sn.GetString() : ""));

        if (IgnoreRequests)
        {
            return;
        }

        if (ResponseDelay > TimeSpan.Zero)
        {
            await Task.Delay(ResponseDelay, ct).ConfigureAwait(false);
        }

        int code = ObsProtocol.RequestStatus.Success;
        string? comment = null;
        JsonObject? responseData = null;
        bool changed = false;
        string newScene = "";

        lock (_gate)
        {
            switch (type)
            {
                case "GetSceneList":
                    var scenes = new JsonArray();
                    for (int i = _scenes.Count - 1; i >= 0; i--)
                    {
                        scenes.Add(new JsonObject { ["sceneIndex"] = _scenes.Count - 1 - i, ["sceneName"] = _scenes[i], ["sceneUuid"] = SceneUuid(_scenes[i]) });
                    }

                    responseData = new JsonObject
                    {
                        ["currentProgramSceneName"] = _current,
                        ["currentProgramSceneUuid"] = SceneUuid(_current),
                        ["currentPreviewSceneName"] = null,
                        ["scenes"] = scenes,
                    };
                    break;
                case "GetCurrentProgramScene":
                    responseData = new JsonObject
                    {
                        ["sceneName"] = _current,
                        ["sceneUuid"] = SceneUuid(_current),
                        ["currentProgramSceneName"] = _current,
                    };
                    break;
                case "SetCurrentProgramScene":
                    string? name = data.ValueKind == JsonValueKind.Object && data.TryGetProperty("sceneName", out JsonElement n) ? n.GetString() : null;
                    if (name is null)
                    {
                        code = ObsProtocol.RequestStatus.MissingRequestField;
                        comment = "Your request is missing the `sceneName` field.";
                    }
                    else if (!_scenes.Contains(name))
                    {
                        code = ObsProtocol.RequestStatus.ResourceNotFound;
                        comment = "No source was found by the name of `" + name + "`.";
                    }
                    else if (name != _current)
                    {
                        _current = name;
                        changed = true;
                        newScene = name;
                    }

                    break;
                default:
                    code = ObsProtocol.RequestStatus.UnknownRequestType;
                    comment = "Your request type is not valid.";
                    break;
            }
        }

        // Like OBS, the scene-change event goes out before the request's answer.
        if (changed)
        {
            await BroadcastSceneChangedAsync(newScene, ct).ConfigureAwait(false);
        }

        var status = new JsonObject { ["result"] = code == ObsProtocol.RequestStatus.Success, ["code"] = code };
        if (comment is not null)
        {
            status["comment"] = comment;
        }

        var response = new JsonObject { ["requestType"] = type, ["requestId"] = requestId, ["requestStatus"] = status };
        if (responseData is not null)
        {
            response["responseData"] = responseData;
        }

        await session.SendAsync(new JsonObject { ["op"] = ObsProtocol.OpCode.RequestResponse, ["d"] = response }, ct).ConfigureAwait(false);
    }

    private async Task SetSceneAsync(string scene)
    {
        lock (_gate)
        {
            if (!_scenes.Contains(scene))
            {
                throw new ArgumentException("No scene named " + scene, nameof(scene));
            }

            if (_current == scene)
            {
                return;
            }

            _current = scene;
        }

        await BroadcastSceneChangedAsync(scene, CancellationToken.None).ConfigureAwait(false);
    }

    private async Task BroadcastSceneChangedAsync(string scene, CancellationToken ct)
    {
        var message = new JsonObject
        {
            ["op"] = ObsProtocol.OpCode.Event,
            ["d"] = new JsonObject
            {
                ["eventType"] = "CurrentProgramSceneChanged",
                ["eventIntent"] = ObsProtocol.ScenesEventSubscription,
                ["eventData"] = new JsonObject { ["sceneName"] = scene, ["sceneUuid"] = SceneUuid(scene) },
            },
        };

        foreach (Session s in _sessions.Values)
        {
            if (s.Identified && (s.EventSubscriptions & ObsProtocol.ScenesEventSubscription) != 0)
            {
                try
                {
                    await s.SendAsync(message, ct).ConfigureAwait(false);
                }
                catch (WebSocketException)
                {
                }
            }
        }
    }

    private static string SceneUuid(string name)
    {
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(name));
        return new Guid(hash.AsSpan(0, 16)).ToString();
    }

    private static async Task<JsonElement?> ReceiveAsync(WebSocket socket, CancellationToken ct)
    {
        var buffer = new byte[8192];
        using var stream = new MemoryStream();
        while (true)
        {
            WebSocketReceiveResult result = await socket.ReceiveAsync(buffer, ct).ConfigureAwait(false);
            if (result.MessageType == WebSocketMessageType.Close)
            {
                if (socket.State == WebSocketState.CloseReceived)
                {
                    await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, ct).ConfigureAwait(false);
                }

                return null;
            }

            stream.Write(buffer, 0, result.Count);
            if (result.EndOfMessage)
            {
                using JsonDocument doc = JsonDocument.Parse(stream.ToArray());
                return doc.RootElement.Clone();
            }
        }
    }

    private sealed class Session(WebSocket socket) : IDisposable
    {
        private readonly SemaphoreSlim _sendLock = new(1, 1);

        public WebSocket Socket { get; } = socket;

        public bool Identified { get; set; }

        public int EventSubscriptions { get; set; }

        public async Task SendAsync(JsonObject message, CancellationToken ct)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(message.ToJsonString());
            await _sendLock.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                await Socket.SendAsync(bytes, WebSocketMessageType.Text, true, ct).ConfigureAwait(false);
            }
            finally
            {
                _sendLock.Release();
            }
        }

        public void Dispose() => _sendLock.Dispose();

        public async Task CloseAsync(int code, string reason, CancellationToken ct)
        {
            await _sendLock.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                await Socket.CloseAsync((WebSocketCloseStatus)code, reason, ct).ConfigureAwait(false);
            }
            finally
            {
                _sendLock.Release();
            }
        }
    }
}
