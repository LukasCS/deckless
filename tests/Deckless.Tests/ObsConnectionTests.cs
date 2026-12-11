using Deckless.FakeObs;
using Deckless.Obs;
using Xunit;

namespace Deckless.Tests;

public class ObsConnectionTests
{
    private static readonly string[] Scenes = ["Main", "Chat"];

    [Fact]
    public async Task Reconnects_after_obs_drops_the_connection()
    {
        await using var server = new FakeObsServer(Scenes);
        await server.StartAsync();
        await using var connection = new ObsConnection(server.Uri, null) { ReconnectDelay = TimeSpan.FromMilliseconds(50) };
        connection.Start();
        Assert.True(await connection.WaitConnectedAsync(TimeSpan.FromSeconds(5)));

        server.DropAllClients();
        await WaitForAsync(() => connection.ConnectCount == 2 && connection.State == ObsConnectionState.Connected);

        await connection.SetProgramSceneAsync("Chat");
        Assert.Equal("Chat", server.CurrentScene);
    }

    [Fact]
    public async Task Keeps_retrying_until_obs_starts()
    {
        int port;
        await using (var probe = new FakeObsServer(Scenes))
        {
            await probe.StartAsync();
            port = probe.Port;
        }

        await using var connection = new ObsConnection(new Uri($"ws://127.0.0.1:{port}"), null) { ReconnectDelay = TimeSpan.FromMilliseconds(50), MaxReconnectDelay = TimeSpan.FromMilliseconds(200) };
        connection.Start();
        await Task.Delay(400);
        Assert.NotEqual(ObsConnectionState.Connected, connection.State);
        await Assert.ThrowsAsync<ObsNotConnectedException>(() => connection.SetProgramSceneAsync("Chat"));

        await using var server = new FakeObsServer(Scenes);
        await server.StartAsync(port);
        Assert.True(await connection.WaitConnectedAsync(TimeSpan.FromSeconds(5)));
        await connection.SetProgramSceneAsync("Chat");
        Assert.Equal("Chat", server.CurrentScene);
    }

    [Fact]
    public async Task Stops_retrying_after_a_wrong_password()
    {
        await using var server = new FakeObsServer(Scenes, "right");
        await server.StartAsync();
        await using var connection = new ObsConnection(server.Uri, "wrong") { ReconnectDelay = TimeSpan.FromMilliseconds(20) };
        connection.Start();
        await WaitForAsync(() => connection.State == ObsConnectionState.AuthenticationFailed);
        await Task.Delay(300);
        Assert.Equal(1, server.FailedAuthentications);
        Assert.Equal("OBS refused the password.", connection.LastError);
    }

    private static async Task WaitForAsync(Func<bool> condition)
    {
        DateTime end = DateTime.UtcNow.AddSeconds(5);
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < end, "condition not reached within 5 s");
            await Task.Delay(10);
        }
    }
}
