using Deckless.FakeObs;
using Deckless.Obs;
using Xunit;

namespace Deckless.Tests;

public sealed class ObsClientTests : IAsyncLifetime
{
    private static readonly string[] Scenes = ["Starting Soon", "Gameplay", "Be Right Back", "Ending"];
    private readonly FakeObsServer _server = new(Scenes, "hunter2");

    public Task InitializeAsync() => _server.StartAsync();

    public async Task DisposeAsync() => await _server.DisposeAsync();

    [Fact]
    public async Task Connects_with_the_right_password_and_lists_scenes_top_to_bottom()
    {
        await using var client = new ObsClient();
        await client.ConnectAsync(_server.Uri, "hunter2");
        Assert.True(client.IsConnected);
        Assert.Equal("5.x-fake", client.ObsWebSocketVersion);

        ObsSceneList list = await client.GetSceneListAsync();
        Assert.Equal(Scenes, list.NamesTopToBottom);
        Assert.Equal("Starting Soon", list.CurrentProgramScene);
    }

    [Fact]
    public async Task Wrong_password_is_reported_as_an_authentication_failure()
    {
        await using var client = new ObsClient();
        await Assert.ThrowsAsync<ObsAuthenticationException>(() => client.ConnectAsync(_server.Uri, "wrong"));
        Assert.Equal(1, _server.FailedAuthentications);
    }

    [Fact]
    public async Task Missing_password_fails_before_sending_identify()
    {
        await using var client = new ObsClient();
        ObsAuthenticationException ex = await Assert.ThrowsAsync<ObsAuthenticationException>(() => client.ConnectAsync(_server.Uri, null));
        Assert.Contains("none is configured", ex.Message, StringComparison.Ordinal);
        Assert.Equal(0, _server.FailedAuthentications);
    }

    [Fact]
    public async Task Switching_scenes_changes_obs_and_raises_the_event()
    {
        await using var client = new ObsClient();
        var events = new List<string>();
        client.ProgramSceneChanged += events.Add;
        await client.ConnectAsync(_server.Uri, "hunter2");

        await client.SetProgramSceneAsync("Gameplay");
        Assert.Equal("Gameplay", _server.CurrentScene);
        Assert.Equal("Gameplay", await client.GetProgramSceneAsync());
        Assert.Equal(new[] { "Gameplay" }, events);
        Assert.Contains("SetCurrentProgramScene Gameplay", _server.RequestLog);
    }

    [Fact]
    public async Task Scene_changes_made_inside_obs_arrive_as_events()
    {
        await using var client = new ObsClient();
        var got = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        client.ProgramSceneChanged += s => got.TrySetResult(s);
        await client.ConnectAsync(_server.Uri, "hunter2");

        await _server.SwitchFromObsAsync("Ending");
        Assert.Equal("Ending", await got.Task.WaitAsync(TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public async Task Unknown_scene_gives_obs_error_600()
    {
        await using var client = new ObsClient();
        await client.ConnectAsync(_server.Uri, "hunter2");
        ObsRequestException ex = await Assert.ThrowsAsync<ObsRequestException>(() => client.SetProgramSceneAsync("Nope"));
        Assert.Equal(ObsProtocol.RequestStatus.ResourceNotFound, ex.Code);
        Assert.Equal("Starting Soon", _server.CurrentScene);
    }

    [Fact]
    public async Task A_request_with_no_answer_times_out()
    {
        await using var client = new ObsClient(TimeSpan.FromMilliseconds(300));
        await client.ConnectAsync(_server.Uri, "hunter2");
        _server.IgnoreRequests = true;
        ObsException ex = await Assert.ThrowsAsync<ObsException>(() => client.GetProgramSceneAsync());
        Assert.Contains("did not answer", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Answers_are_matched_to_requests_when_many_are_in_flight()
    {
        await using var client = new ObsClient();
        await client.ConnectAsync(_server.Uri, "hunter2");
        _server.ResponseDelay = TimeSpan.FromMilliseconds(5);

        Task<ObsSceneList>[] lists = Enumerable.Range(0, 50).Select(_ => client.GetSceneListAsync()).ToArray();
        Task<string>[] currents = Enumerable.Range(0, 50).Select(_ => client.GetProgramSceneAsync()).ToArray();
        await Task.WhenAll(Task.WhenAll(lists), Task.WhenAll(currents));
        Assert.All(lists, t => Assert.Equal(4, t.Result.Scenes.Count));
        Assert.All(currents, t => Assert.Equal("Starting Soon", t.Result));
    }

    [Fact]
    public async Task Pending_requests_fail_when_the_connection_drops()
    {
        await using var client = new ObsClient(TimeSpan.FromSeconds(10));
        var closed = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        client.Closed += r => closed.TrySetResult(r);
        await client.ConnectAsync(_server.Uri, "hunter2");
        _server.IgnoreRequests = true;

        Task pending = client.GetProgramSceneAsync();
        await Task.Delay(100);
        _server.DropAllClients();

        await Assert.ThrowsAsync<ObsNotConnectedException>(() => pending.WaitAsync(TimeSpan.FromSeconds(5)));
        await closed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(client.IsConnected);
        await Assert.ThrowsAsync<ObsNotConnectedException>(() => client.GetProgramSceneAsync());
    }
}
