using System.Text.Json;
using System.Text.Json.Serialization;
using Deckless.Hotkeys;

namespace Deckless.Config;

public sealed class ObsSettings
{
    public string Url { get; set; } = "ws://127.0.0.1:4455";

    /// <summary>The obs-websocket password. The DECKLESS_OBS_PASSWORD environment variable wins over it.</summary>
    public string? Password { get; set; }
}

public sealed class BindingSettings
{
    public string Hotkey { get; set; } = "";

    /// <summary>"scene", "previous" or "next".</summary>
    public string Action { get; set; } = "scene";

    public string? Scene { get; set; }
}

public sealed class DecklessConfig
{
    public const string PasswordEnvironmentVariable = "DECKLESS_OBS_PASSWORD";
    public const int MaxBindings = 64;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public ObsSettings Obs { get; set; } = new();

#pragma warning disable CA2227 // The JSON reader sets this list.
    public List<BindingSettings> Bindings { get; set; } = [];
#pragma warning restore CA2227

    public static DecklessConfig Parse(string json) =>
        JsonSerializer.Deserialize<DecklessConfig>(json, JsonOptions) ?? new DecklessConfig();

    public static DecklessConfig Load(string path) => Parse(File.ReadAllText(path));

    public string ToJson() => JsonSerializer.Serialize(this, JsonOptions);

    /// <summary>Default location: %APPDATA%\Deckless\deckless.json on Windows, ~/.config/Deckless elsewhere.</summary>
    public static string DefaultPath() =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Deckless", "deckless.json");

    public static DecklessConfig Example() => new()
    {
        Obs = new ObsSettings { Url = "ws://127.0.0.1:4455", Password = "" },
        Bindings =
        [
            new BindingSettings { Hotkey = "Ctrl+Alt+1", Action = "scene", Scene = "Starting Soon" },
            new BindingSettings { Hotkey = "Ctrl+Alt+2", Action = "scene", Scene = "Gameplay" },
            new BindingSettings { Hotkey = "Ctrl+Alt+3", Action = "scene", Scene = "Be Right Back" },
            new BindingSettings { Hotkey = "Ctrl+Alt+4", Action = "scene", Scene = "Ending" },
            new BindingSettings { Hotkey = "Ctrl+Alt+Left", Action = "previous" },
            new BindingSettings { Hotkey = "Ctrl+Alt+Right", Action = "next" },
        ],
    };

    public string? EffectivePassword()
    {
        string? fromEnv = Environment.GetEnvironmentVariable(PasswordEnvironmentVariable);
        return !string.IsNullOrEmpty(fromEnv) ? fromEnv : (string.IsNullOrEmpty(Obs.Password) ? null : Obs.Password);
    }

    /// <summary>Checks the file and returns the bindings that are usable plus one message per problem.</summary>
    public ValidationResult Validate()
    {
        var errors = new List<string>();
        var bindings = new List<HotkeyBinding>();

        if (!Uri.TryCreate(Obs.Url, UriKind.Absolute, out Uri? uri) || (uri.Scheme != "ws" && uri.Scheme != "wss"))
        {
            errors.Add($"obs.url \"{Obs.Url}\" must start with ws:// or wss://");
            uri = null;
        }

        if (Bindings.Count > MaxBindings)
        {
            errors.Add($"there are {Bindings.Count} bindings; the most Deckless registers is {MaxBindings}");
        }

        var seen = new Dictionary<Hotkey, int>();
        for (int i = 0; i < Math.Min(Bindings.Count, MaxBindings); i++)
        {
            BindingSettings b = Bindings[i];
            string where = $"bindings[{i}]";
            if (!Hotkey.TryParse(b.Hotkey, out Hotkey? hotkey, out string? hotkeyError))
            {
                errors.Add($"{where}: {hotkeyError}");
                continue;
            }

            if (seen.TryGetValue(hotkey.Value, out int first))
            {
                errors.Add($"{where}: {hotkey} is already used by bindings[{first}]");
                continue;
            }

            HotkeyAction? action = (b.Action ?? "").Trim().ToUpperInvariant() switch
            {
                "SCENE" => HotkeyAction.Scene,
                "PREVIOUS" => HotkeyAction.Previous,
                "NEXT" => HotkeyAction.Next,
                _ => null,
            };
            if (action is null)
            {
                errors.Add($"{where}: action \"{b.Action}\" is not scene, previous or next");
                continue;
            }

            if (action == HotkeyAction.Scene && string.IsNullOrWhiteSpace(b.Scene))
            {
                errors.Add($"{where}: action scene needs a scene name");
                continue;
            }

            seen[hotkey.Value] = i;
            bindings.Add(new HotkeyBinding(i, hotkey.Value, action.Value, action == HotkeyAction.Scene ? b.Scene!.Trim() : null));
        }

        return new ValidationResult(uri, bindings, errors);
    }
}

public enum HotkeyAction
{
    Scene,
    Previous,
    Next,
}

public sealed record HotkeyBinding(int Id, Hotkey Hotkey, HotkeyAction Action, string? Scene)
{
    public string Describe() => Action switch
    {
        HotkeyAction.Scene => $"{Hotkey} → {Scene}",
        HotkeyAction.Previous => $"{Hotkey} → previous scene",
        _ => $"{Hotkey} → next scene",
    };
}

public sealed record ValidationResult(Uri? ObsUri, IReadOnlyList<HotkeyBinding> Bindings, IReadOnlyList<string> Errors)
{
    public bool IsValid => Errors.Count == 0;
}
