using System.Diagnostics;
using System.Globalization;
using Deckless.Config;
using Deckless.FakeObs;
using Deckless.Hotkeys;
using Deckless.Obs;

// Measures Deckless against the fake OBS server on 127.0.0.1, in one process.
// Usage: Deckless.Bench [switches]   (default 2000)
int switches = args.Length > 0 ? int.Parse(args[0], CultureInfo.InvariantCulture) : 2000;
const int warmup = 200;
string[] scenes = ["Starting Soon", "Gameplay", "Be Right Back", "Ending"];

await using var server = new FakeObsServer(scenes, "bench-password");
await server.StartAsync();

Console.WriteLine($"machine: {Environment.ProcessorCount} logical CPUs, {System.Runtime.InteropServices.RuntimeInformation.OSDescription}, .NET {Environment.Version}");
Console.WriteLine($"fake OBS on {server.Uri}, password on, {switches} measured switches after {warmup} warm-up switches");
Console.WriteLine();

// 1. Connect + identify (with password).
var connectTimes = new List<double>();
for (int i = 0; i < 50; i++)
{
    long t0 = Stopwatch.GetTimestamp();
    await using var c = new ObsClient();
    await c.ConnectAsync(server.Uri, "bench-password");
    connectTimes.Add(Stopwatch.GetElapsedTime(t0).TotalMilliseconds);
}

Report("connect and identify (50 runs)", connectTimes);

// 2. SetCurrentProgramScene round trip.
await using var client = new ObsClient();
await client.ConnectAsync(server.Uri, "bench-password");
var roundTrips = new List<double>(switches);
for (int i = 0; i < warmup + switches; i++)
{
    string target = scenes[i % scenes.Length];
    long t0 = Stopwatch.GetTimestamp();
    await client.SetProgramSceneAsync(target);
    if (i >= warmup)
    {
        roundTrips.Add(Stopwatch.GetElapsedTime(t0).TotalMilliseconds);
    }
}

Report("SetCurrentProgramScene, request to answer", roundTrips);

// 3. Hotkey binding through the dispatcher and the reconnecting connection.
await using var connection = new ObsConnection(server.Uri, "bench-password");
connection.Start();
await connection.WaitConnectedAsync(TimeSpan.FromSeconds(5));
using var dispatcher = new HotkeyDispatcher(connection);
HotkeyBinding[] bindings = scenes.Select((s, i) => new HotkeyBinding(i, Hotkey.Parse($"Ctrl+Alt+{i + 1}"), HotkeyAction.Scene, s)).ToArray();
var dispatched = new List<double>(switches);
for (int i = 0; i < warmup + switches; i++)
{
    long t0 = Stopwatch.GetTimestamp();
    await dispatcher.HandleAsync(bindings[i % bindings.Length]);
    if (i >= warmup)
    {
        dispatched.Add(Stopwatch.GetElapsedTime(t0).TotalMilliseconds);
    }
}

Report("hotkey binding handled until OBS confirms", dispatched);

// 4. "next" needs two reads before the switch.
var next = new List<double>(switches / 4);
HotkeyBinding nextBinding = new(99, Hotkey.Parse("Ctrl+Alt+Right"), HotkeyAction.Next, null);
for (int i = 0; i < warmup + (switches / 4); i++)
{
    long t0 = Stopwatch.GetTimestamp();
    await dispatcher.HandleAsync(nextBinding);
    if (i >= warmup)
    {
        next.Add(Stopwatch.GetElapsedTime(t0).TotalMilliseconds);
    }
}

Report("\"next scene\" binding (2 reads + 1 switch)", next);

// 5. Scene change made in OBS until the client's event fires.
var eventTimes = new List<double>(switches);
long sentAt = 0;
var arrived = new SemaphoreSlim(0);
client.ProgramSceneChanged += _ =>
{
    eventTimes.Add(Stopwatch.GetElapsedTime(Interlocked.Read(ref sentAt)).TotalMilliseconds);
    arrived.Release();
};
string last = server.CurrentScene;
for (int i = 0; i < switches; i++)
{
    string target = scenes[(Array.IndexOf(scenes, last) + 1) % scenes.Length];
    Interlocked.Exchange(ref sentAt, Stopwatch.GetTimestamp());
    await server.SwitchFromObsAsync(target);
    // Two clients are connected (client and connection); wait for the one this handler is on.
    if (!await arrived.WaitAsync(TimeSpan.FromSeconds(5)))
    {
        throw new TimeoutException("event did not arrive");
    }

    last = target;
}

Report("scene changed in OBS until event arrives", eventTimes);

// 6. Reconnect after OBS drops every client, with the default 1 s first retry delay.
var reconnects = new List<double>();
for (int i = 0; i < 5; i++)
{
    int before = connection.ConnectCount;
    long t0 = Stopwatch.GetTimestamp();
    server.DropAllClients();
    while (connection.ConnectCount == before || connection.State != ObsConnectionState.Connected)
    {
        await Task.Delay(1);
    }

    reconnects.Add(Stopwatch.GetElapsedTime(t0).TotalMilliseconds);
}

Report("dropped until reconnected (5 runs, 1 s retry delay)", reconnects);
return 0;

static void Report(string name, List<double> ms)
{
    ms.Sort();
    double P(double p) => ms[Math.Min(ms.Count - 1, (int)Math.Ceiling(p * ms.Count) - 1)];
    Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
        $"{name,-52} n={ms.Count,-5} p50={P(0.50):0.000} ms  p95={P(0.95):0.000} ms  p99={P(0.99):0.000} ms  max={ms[^1]:0.000} ms"));
}
