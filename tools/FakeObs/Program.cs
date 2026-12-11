using Deckless.FakeObs;

// Usage: FakeObs [--port 4455] [--password secret] [--scenes "Starting Soon,Gameplay,Ending"]
int port = 4455;
string? password = null;
string scenes = "Starting Soon,Gameplay,Be Right Back,Ending";
for (int i = 0; i < args.Length - 1; i += 2)
{
    switch (args[i])
    {
        case "--port": port = int.Parse(args[i + 1], System.Globalization.CultureInfo.InvariantCulture); break;
        case "--password": password = args[i + 1]; break;
        case "--scenes": scenes = args[i + 1]; break;
        default: Console.Error.WriteLine("unknown option " + args[i]); return 2;
    }
}

await using var server = new FakeObsServer(scenes.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries), password);
await server.StartAsync(port);
Console.WriteLine($"fake OBS listening on {server.Uri} (password {(password is null ? "off" : "on")}, scene {server.CurrentScene})");

var done = new TaskCompletionSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; done.TrySetResult(); };
AppDomain.CurrentDomain.ProcessExit += (_, _) => done.TrySetResult();
string? last = null;
while (!done.Task.IsCompleted)
{
    await Task.WhenAny(done.Task, Task.Delay(100));
    string now = server.CurrentScene;
    if (now != last)
    {
        Console.WriteLine("program scene: " + now);
        last = now;
    }
}

return 0;
