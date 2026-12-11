using Deckless.Config;
using Xunit;

namespace Deckless.Tests;

public class ConfigTests
{
    [Fact]
    public void Example_config_is_valid_and_round_trips()
    {
        DecklessConfig example = DecklessConfig.Example();
        DecklessConfig again = DecklessConfig.Parse(example.ToJson());
        ValidationResult result = again.Validate();
        Assert.True(result.IsValid, string.Join("; ", result.Errors));
        Assert.Equal(6, result.Bindings.Count);
        Assert.Equal(new Uri("ws://127.0.0.1:4455"), result.ObsUri);
    }

    [Fact]
    public void Reports_every_problem_and_keeps_the_good_bindings()
    {
        const string json = """
            {
              // comments and trailing commas are allowed
              "obs": { "url": "http://localhost:4455" },
              "bindings": [
                { "hotkey": "Ctrl+Alt+1", "action": "scene", "scene": "Gameplay" },
                { "hotkey": "alt+ctrl+1", "action": "scene", "scene": "Ending" },
                { "hotkey": "Q", "action": "scene", "scene": "Ending" },
                { "hotkey": "Ctrl+Alt+2", "action": "scene" },
                { "hotkey": "Ctrl+Alt+3", "action": "jump" },
                { "hotkey": "Ctrl+Alt+4", "action": "Previous" },
              ],
            }
            """;
        ValidationResult result = DecklessConfig.Parse(json).Validate();
        Assert.Null(result.ObsUri);
        Assert.Equal(5, result.Errors.Count);
        Assert.Contains(result.Errors, e => e.Contains("ws://", StringComparison.Ordinal));
        Assert.Contains(result.Errors, e => e.Contains("already used by bindings[0]", StringComparison.Ordinal));
        Assert.Contains(result.Errors, e => e.Contains("needs a scene name", StringComparison.Ordinal));
        Assert.Contains(result.Errors, e => e.Contains("\"jump\"", StringComparison.Ordinal));
        Assert.Equal(new[] { 0, 5 }, result.Bindings.Select(b => b.Id));
        Assert.Equal(HotkeyAction.Previous, result.Bindings[1].Action);
    }

    [Fact]
    public void Too_many_bindings_is_an_error()
    {
        var config = new DecklessConfig();
        for (int i = 0; i < DecklessConfig.MaxBindings + 1; i++)
        {
            config.Bindings.Add(new BindingSettings { Hotkey = "F13", Action = "next" });
        }

        ValidationResult result = config.Validate();
        Assert.Contains(result.Errors, e => e.Contains("the most Deckless registers is 64", StringComparison.Ordinal));
    }

    [Fact]
    public void Environment_password_wins_over_the_file()
    {
        var config = new DecklessConfig { Obs = new ObsSettings { Password = "from-file" } };
        string? before = Environment.GetEnvironmentVariable(DecklessConfig.PasswordEnvironmentVariable);
        try
        {
            Environment.SetEnvironmentVariable(DecklessConfig.PasswordEnvironmentVariable, null);
            Assert.Equal("from-file", config.EffectivePassword());
            Environment.SetEnvironmentVariable(DecklessConfig.PasswordEnvironmentVariable, "from-env");
            Assert.Equal("from-env", config.EffectivePassword());
            config.Obs.Password = "";
            Environment.SetEnvironmentVariable(DecklessConfig.PasswordEnvironmentVariable, null);
            Assert.Null(config.EffectivePassword());
        }
        finally
        {
            Environment.SetEnvironmentVariable(DecklessConfig.PasswordEnvironmentVariable, before);
        }
    }
}
