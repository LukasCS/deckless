using Deckless.Config;
using Deckless.Hotkeys;
using Deckless.Obs;

// deckless-cli: the same OBS and config code as the tray app, usable from a terminal on any OS.
//   deckless-cli [--config path] check-config
//   deckless-cli [--config path] list
//   deckless-cli [--config path] current
//   deckless-cli [--config path] switch "<scene>"
//   deckless-cli [--config path] press "<hotkey>"
//   deckless-cli example-config
// Exit codes: 0 ok, 1 OBS error, 2 usage or config error, 3 wrong password.

var argList = args.ToList();
string configPath = DecklessConfig.DefaultPath();
int configIndex = argList.IndexOf("--config");
if (configIndex >= 0)
{
    if (configIndex + 1 >= argList.Count)
    {
        return Usage();
    }

    configPath = argList[configIndex + 1];
    argList.RemoveRange(configIndex, 2);
}

if (argList.Count == 0)
{
    return Usage();
}

string command = argList[0];
if (command == "example-config")
{
    Console.WriteLine(DecklessConfig.Example().ToJson());
    return 0;
}

DecklessConfig config;
try
{
    config = DecklessConfig.Load(configPath);
}
catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
{
    Console.Error.WriteLine($"cannot read {configPath}: {ex.Message}");
    return 2;
}

ValidationResult validation = config.Validate();
foreach (string error in validation.Errors)
{
    Console.Error.WriteLine("config: " + error);
}

if (command == "check-config")
{
    foreach (HotkeyBinding b in validation.Bindings)
    {
        Console.WriteLine(b.Describe());
    }

    return validation.IsValid ? 0 : 2;
}

if (validation.ObsUri is null)
{
    return 2;
}

await using var client = new ObsClient();
try
{
    await client.ConnectAsync(validation.ObsUri, config.EffectivePassword());
    switch (command)
    {
        case "list":
            ObsSceneList list = await client.GetSceneListAsync();
            foreach (string name in list.NamesTopToBottom)
            {
                Console.WriteLine((name == list.CurrentProgramScene ? "* " : "  ") + name);
            }

            IReadOnlyList<string> missing = HotkeyDispatcher.MissingScenes(validation.Bindings, list.NamesTopToBottom);
            foreach (string name in missing)
            {
                Console.Error.WriteLine($"warning: a binding points at \"{name}\", which OBS does not have");
            }

            return 0;
        case "current":
            Console.WriteLine(await client.GetProgramSceneAsync());
            return 0;
        case "switch" when argList.Count == 2:
            await client.SetProgramSceneAsync(argList[1]);
            Console.WriteLine("program scene: " + argList[1]);
            return 0;
        case "press" when argList.Count == 2:
            if (!Hotkey.TryParse(argList[1], out Hotkey? pressed, out string? hotkeyError))
            {
                Console.Error.WriteLine(hotkeyError);
                return 2;
            }

            HotkeyBinding? binding = validation.Bindings.FirstOrDefault(b => b.Hotkey == pressed.Value);
            if (binding is null)
            {
                Console.Error.WriteLine($"no binding uses {pressed}");
                return 2;
            }

            using (var dispatcher = new HotkeyDispatcher(new SingleClientSwitcher(client)))
            {
                dispatcher.SeedCurrentScene(await client.GetProgramSceneAsync());
                string target = await dispatcher.HandleAsync(binding);
                Console.WriteLine($"{binding.Hotkey} -> program scene: {target}");
            }

            return 0;
        default:
            return Usage();
    }
}
catch (ObsAuthenticationException ex)
{
    Console.Error.WriteLine(ex.Message);
    return 3;
}
catch (Exception ex) when (ex is ObsException or System.Net.WebSockets.WebSocketException or OperationCanceledException)
{
    Console.Error.WriteLine(ex.Message);
    return 1;
}

static int Usage()
{
    Console.Error.WriteLine("usage: deckless-cli [--config path] check-config | list | current | switch <scene> | press <hotkey> | example-config");
    return 2;
}

internal sealed class SingleClientSwitcher : ISceneSwitcher
{
    private readonly ObsClient _client;

    public SingleClientSwitcher(ObsClient client) => _client = client;

    public event Action<string>? ProgramSceneChanged
    {
        add => _client.ProgramSceneChanged += value;
        remove => _client.ProgramSceneChanged -= value;
    }

    public async Task<IReadOnlyList<string>> GetSceneNamesAsync(CancellationToken cancellationToken = default) =>
        (await _client.GetSceneListAsync(cancellationToken).ConfigureAwait(false)).NamesTopToBottom;

    public Task<string> GetProgramSceneAsync(CancellationToken cancellationToken = default) => _client.GetProgramSceneAsync(cancellationToken);

    public Task SetProgramSceneAsync(string sceneName, CancellationToken cancellationToken = default) => _client.SetProgramSceneAsync(sceneName, cancellationToken);
}
