namespace Deckless.Obs;

/// <summary>What the hotkey dispatcher needs from OBS. ObsConnection implements it; tests can fake it.</summary>
public interface ISceneSwitcher
{
    event Action<string>? ProgramSceneChanged;

    Task<IReadOnlyList<string>> GetSceneNamesAsync(CancellationToken cancellationToken = default);

    Task<string> GetProgramSceneAsync(CancellationToken cancellationToken = default);

    Task SetProgramSceneAsync(string sceneName, CancellationToken cancellationToken = default);
}
