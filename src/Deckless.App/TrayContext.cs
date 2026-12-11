using System.Diagnostics;
using Deckless.Config;
using Deckless.Hotkeys;
using Deckless.Obs;

namespace Deckless.App;

/// <summary>The tray icon, its menu, the hotkeys and the OBS connection.</summary>
internal sealed class TrayContext : ApplicationContext
{
    private readonly string _configPath;
    private readonly SynchronizationContext _ui;
    private readonly NotifyIcon _icon;
    private readonly ToolStripMenuItem _statusItem;
    private readonly ToolStripMenuItem _scenesItem;
    private readonly ToolStripMenuItem _hotkeysItem;
    private readonly HotkeyWindow _hotkeys = new();
    private ObsConnection? _obs;
    private HotkeyDispatcher? _dispatcher;
    private IReadOnlyList<HotkeyBinding> _bindings = [];

    public TrayContext(string configPath)
    {
        _configPath = configPath;
        _ui = SynchronizationContext.Current ?? new WindowsFormsSynchronizationContext();

        _statusItem = new ToolStripMenuItem("Starting") { Enabled = false };
        _scenesItem = new ToolStripMenuItem("Switch scene");
        _scenesItem.DropDownOpening += async (_, _) => await FillScenesAsync();
        _scenesItem.DropDownItems.Add(new ToolStripMenuItem("(loading)") { Enabled = false });
        _hotkeysItem = new ToolStripMenuItem("Hotkeys");

        var menu = new ContextMenuStrip();
        menu.Items.Add(_statusItem);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(_scenesItem);
        menu.Items.Add(_hotkeysItem);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Open config file", null, (_, _) => OpenConfig());
        menu.Items.Add("Reload config", null, async (_, _) => await ReloadAsync());
        menu.Items.Add("Quit", null, async (_, _) => await QuitAsync());

        _icon = new NotifyIcon
        {
            Icon = SystemIcons.Application,
            Text = "Deckless",
            ContextMenuStrip = menu,
            Visible = true,
        };

        _hotkeys.Pressed += binding => _ = OnHotkeyAsync(binding);
        _ = ReloadAsync();
    }

    private async Task ReloadAsync()
    {
        if (!File.Exists(_configPath))
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_configPath)!);
            await File.WriteAllTextAsync(_configPath, DecklessConfig.Example().ToJson());
            Notify("Deckless made an example config. Edit it, then choose Reload config.", ToolTipIcon.Info);
        }

        DecklessConfig config;
        try
        {
            config = DecklessConfig.Load(_configPath);
        }
        catch (Exception ex) when (ex is IOException or System.Text.Json.JsonException)
        {
            Notify("Cannot read the config: " + ex.Message, ToolTipIcon.Error);
            return;
        }

        ValidationResult result = config.Validate();
        if (result.Errors.Count > 0)
        {
            Notify(string.Join(Environment.NewLine, result.Errors.Take(5)), ToolTipIcon.Warning);
        }

        _bindings = result.Bindings;
        IReadOnlyList<string> failures = _hotkeys.Register(_bindings);
        if (failures.Count > 0)
        {
            Notify("These hotkeys are taken by another program:" + Environment.NewLine + string.Join(Environment.NewLine, failures), ToolTipIcon.Warning);
        }

        _hotkeysItem.DropDownItems.Clear();
        foreach (HotkeyBinding b in _bindings)
        {
            _hotkeysItem.DropDownItems.Add(new ToolStripMenuItem(b.Describe()) { Enabled = false });
        }

        if (_obs is not null)
        {
            _dispatcher?.Dispose();
            await _obs.DisposeAsync();
            _obs = null;
        }

        if (result.ObsUri is null)
        {
            SetStatus("Config has no valid OBS address");
            return;
        }

        _obs = new ObsConnection(result.ObsUri, config.EffectivePassword());
        _dispatcher = new HotkeyDispatcher(_obs);
        _obs.StateChanged += state => _ui.Post(_ => _ = OnStateChangedAsync(state), null);
        _obs.Start();
    }

    private async Task OnStateChangedAsync(ObsConnectionState state)
    {
        ObsConnection? obs = _obs;
        if (obs is null)
        {
            return;
        }

        switch (state)
        {
            case ObsConnectionState.Connected:
                SetStatus($"Connected to OBS, {_hotkeys.RegisteredCount} hotkeys");
                try
                {
                    _dispatcher?.SeedCurrentScene(await obs.GetProgramSceneAsync());
                    IReadOnlyList<string> missing = HotkeyDispatcher.MissingScenes(_bindings, await obs.GetSceneNamesAsync());
                    if (missing.Count > 0)
                    {
                        Notify("OBS has no scene named: " + string.Join(", ", missing), ToolTipIcon.Warning);
                    }
                }
                catch (ObsException)
                {
                }

                break;
            case ObsConnectionState.Connecting:
                SetStatus("Connecting to OBS");
                break;
            case ObsConnectionState.AuthenticationFailed:
                SetStatus("OBS refused the password");
                Notify("OBS refused the password. Fix it in the config, then choose Reload config.", ToolTipIcon.Error);
                break;
            default:
                SetStatus("OBS not reachable, retrying" + (obs.LastError is null ? "" : ": " + obs.LastError));
                break;
        }
    }

    private async Task OnHotkeyAsync(HotkeyBinding binding)
    {
        HotkeyDispatcher? dispatcher = _dispatcher;
        if (dispatcher is null)
        {
            return;
        }

        try
        {
            await dispatcher.HandleAsync(binding);
        }
        catch (ObsException ex)
        {
            Notify($"{binding.Hotkey}: {ex.Message}", ToolTipIcon.Warning);
        }
    }

    private async Task FillScenesAsync()
    {
        _scenesItem.DropDownItems.Clear();
        ObsConnection? obs = _obs;
        try
        {
            if (obs is null)
            {
                throw new ObsNotConnectedException("Not connected to OBS.");
            }

            string current = await obs.GetProgramSceneAsync();
            foreach (string scene in await obs.GetSceneNamesAsync())
            {
                var item = new ToolStripMenuItem(scene) { Checked = scene == current };
                item.Click += async (_, _) =>
                {
                    try
                    {
                        await obs.SetProgramSceneAsync(scene);
                    }
                    catch (ObsException ex)
                    {
                        Notify(ex.Message, ToolTipIcon.Warning);
                    }
                };
                _scenesItem.DropDownItems.Add(item);
            }
        }
        catch (ObsException ex)
        {
            _scenesItem.DropDownItems.Add(new ToolStripMenuItem(ex.Message) { Enabled = false });
        }
    }

    private void OpenConfig()
    {
        using Process? _ = Process.Start(new ProcessStartInfo(_configPath) { UseShellExecute = true });
    }

    private async Task QuitAsync()
    {
        _icon.Visible = false;
        _hotkeys.Dispose();
        _dispatcher?.Dispose();
        if (_obs is not null)
        {
            await _obs.DisposeAsync();
        }

        ExitThread();
    }

    private void SetStatus(string text)
    {
        _statusItem.Text = text;
        // NotifyIcon.Text is limited to 127 characters.
        string tip = "Deckless: " + text;
        _icon.Text = tip.Length > 127 ? tip[..127] : tip;
    }

    private void Notify(string text, ToolTipIcon icon) => _icon.ShowBalloonTip(5000, "Deckless", text, icon);

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _icon.Dispose();
            _hotkeys.Dispose();
            _dispatcher?.Dispose();
        }

        base.Dispose(disposing);
    }
}
