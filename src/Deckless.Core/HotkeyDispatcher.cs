using Deckless.Config;
using Deckless.Obs;

namespace Deckless.Hotkeys;

/// <summary>Turns a pressed binding into an OBS request and remembers recent scenes for "previous".</summary>
public sealed class HotkeyDispatcher : IDisposable
{
    private readonly ISceneSwitcher _obs;
    private readonly object _gate = new();
    private string? _current;
    private string? _previous;

    public HotkeyDispatcher(ISceneSwitcher obs)
    {
        _obs = obs ?? throw new ArgumentNullException(nameof(obs));
        _obs.ProgramSceneChanged += OnProgramSceneChanged;
    }

    /// <summary>The scene before the current one, from OBS's own scene-change events.</summary>
    public string? PreviousScene
    {
        get
        {
            lock (_gate)
            {
                return _previous;
            }
        }
    }

    /// <summary>Tells the dispatcher which scene is live when it connects, before any change event.</summary>
    public void SeedCurrentScene(string scene)
    {
        lock (_gate)
        {
            _current ??= scene;
        }
    }

    public async Task<string> HandleAsync(HotkeyBinding binding, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(binding);
        string target = binding.Action switch
        {
            HotkeyAction.Scene => binding.Scene!,
            HotkeyAction.Previous => PreviousScene ?? throw new ObsException("There is no previous scene yet."),
            _ => await NextSceneAsync(cancellationToken).ConfigureAwait(false),
        };

        await _obs.SetProgramSceneAsync(target, cancellationToken).ConfigureAwait(false);
        return target;
    }

    /// <summary>Names of scenes that bindings point at but OBS does not have.</summary>
    public static IReadOnlyList<string> MissingScenes(IEnumerable<HotkeyBinding> bindings, IReadOnlyCollection<string> obsScenes)
    {
        var have = new HashSet<string>(obsScenes, StringComparer.Ordinal);
        return bindings.Where(b => b.Action == HotkeyAction.Scene && !have.Contains(b.Scene!))
            .Select(b => b.Scene!).Distinct(StringComparer.Ordinal).ToList();
    }

    public void Dispose() => _obs.ProgramSceneChanged -= OnProgramSceneChanged;

    private async Task<string> NextSceneAsync(CancellationToken ct)
    {
        IReadOnlyList<string> scenes = await _obs.GetSceneNamesAsync(ct).ConfigureAwait(false);
        if (scenes.Count == 0)
        {
            throw new ObsException("OBS has no scenes.");
        }

        string current = await _obs.GetProgramSceneAsync(ct).ConfigureAwait(false);
        int index = -1;
        for (int i = 0; i < scenes.Count; i++)
        {
            if (string.Equals(scenes[i], current, StringComparison.Ordinal))
            {
                index = i;
                break;
            }
        }

        return scenes[(index + 1) % scenes.Count];
    }

    private void OnProgramSceneChanged(string scene)
    {
        lock (_gate)
        {
            if (string.Equals(scene, _current, StringComparison.Ordinal))
            {
                return;
            }

            if (_current is not null)
            {
                _previous = _current;
            }

            _current = scene;
        }
    }
}
