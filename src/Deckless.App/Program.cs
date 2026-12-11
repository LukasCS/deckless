using Deckless.Config;

namespace Deckless.App;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        // One copy at a time: a second copy could not register the same hotkeys.
        using var mutex = new Mutex(initiallyOwned: true, @"Local\Deckless.Tray", out bool first);
        if (!first)
        {
            return 1;
        }

        string configPath = args.Length == 2 && args[0] == "--config" ? args[1] : DecklessConfig.DefaultPath();
        Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        using var context = new TrayContext(configPath);
        Application.Run(context);
        return 0;
    }
}
