using Deckless.Config;
using Deckless.FakeObs;
using Deckless.Hotkeys;
using Deckless.Obs;
using Xunit;

namespace Deckless.Tests;

public class DispatcherTests
{
    private static readonly string[] Scenes = ["Starting Soon", "Gameplay", "Be Right Back", "Ending"];

    private static HotkeyBinding Bind(string hotkey, HotkeyAction action, string? scene = null) =>
        new(0, Hotkey.Parse(hotkey), action, scene);

    [Fact]
    public async Task Scene_previous_and_next_bindings_drive_obs()
    {
        await using var server = new FakeObsServer(Scenes);
        await server.StartAsync();
        await using var obs = new ObsConnection(server.Uri, null);
        obs.Start();
        Assert.True(await obs.WaitConnectedAsync(TimeSpan.FromSeconds(5)));
        using var dispatcher = new HotkeyDispatcher(obs);
        dispatcher.SeedCurrentScene(await obs.GetProgramSceneAsync());

        Assert.Equal("Gameplay", await dispatcher.HandleAsync(Bind("Ctrl+Alt+2", HotkeyAction.Scene, "Gameplay")));
        Assert.Equal("Gameplay", server.CurrentScene);

        await WaitForAsync(() => dispatcher.PreviousScene == "Starting Soon");
        Assert.Equal("Starting Soon", await dispatcher.HandleAsync(Bind("Ctrl+Alt+Left", HotkeyAction.Previous)));
        Assert.Equal("Starting Soon", server.CurrentScene);

        Assert.Equal("Gameplay", await dispatcher.HandleAsync(Bind("Ctrl+Alt+Right", HotkeyAction.Next)));
        Assert.Equal("Be Right Back", await dispatcher.HandleAsync(Bind("Ctrl+Alt+Right", HotkeyAction.Next)));
        Assert.Equal("Ending", await dispatcher.HandleAsync(Bind("Ctrl+Alt+Right", HotkeyAction.Next)));
        Assert.Equal("Starting Soon", await dispatcher.HandleAsync(Bind("Ctrl+Alt+Right", HotkeyAction.Next)));
    }

    [Fact]
    public async Task Previous_follows_changes_made_inside_obs()
    {
        await using var server = new FakeObsServer(Scenes);
        await server.StartAsync();
        await using var obs = new ObsConnection(server.Uri, null);
        obs.Start();
        Assert.True(await obs.WaitConnectedAsync(TimeSpan.FromSeconds(5)));
        using var dispatcher = new HotkeyDispatcher(obs);
        dispatcher.SeedCurrentScene(await obs.GetProgramSceneAsync());

        await server.SwitchFromObsAsync("Be Right Back");
        await WaitForAsync(() => dispatcher.PreviousScene == "Starting Soon");
        await server.SwitchFromObsAsync("Ending");
        await WaitForAsync(() => dispatcher.PreviousScene == "Be Right Back");

        Assert.Equal("Be Right Back", await dispatcher.HandleAsync(Bind("F13", HotkeyAction.Previous)));
    }

    [Fact]
    public async Task Previous_with_no_history_is_an_error()
    {
        await using var server = new FakeObsServer(Scenes);
        await server.StartAsync();
        await using var obs = new ObsConnection(server.Uri, null);
        obs.Start();
        Assert.True(await obs.WaitConnectedAsync(TimeSpan.FromSeconds(5)));
        using var dispatcher = new HotkeyDispatcher(obs);
        await Assert.ThrowsAsync<ObsException>(() => dispatcher.HandleAsync(Bind("F13", HotkeyAction.Previous)));
    }

    [Fact]
    public void Missing_scenes_are_listed_once()
    {
        HotkeyBinding[] bindings =
        [
            Bind("F13", HotkeyAction.Scene, "Gameplay"),
            Bind("F14", HotkeyAction.Scene, "Intermission"),
            Bind("F15", HotkeyAction.Scene, "Intermission"),
            Bind("F16", HotkeyAction.Next),
        ];
        Assert.Equal(new[] { "Intermission" }, HotkeyDispatcher.MissingScenes(bindings, Scenes));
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
