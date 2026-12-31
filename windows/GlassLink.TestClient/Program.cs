// Interop test for the Glass Link protocol: runs the C# implementation against the Mac app.
//
//   dotnet run -- pair <host:port> <data-dir> <file-to-send>   pair with a Mac (Mac side must auto-accept), then exchange data
//   dotnet run -- listen <port> <data-dir>                    wait for a Mac to pair with us
//
// Exits 0 when pairing, a clip in each direction, status in each direction and (when given) a file all succeed.
using GlassLink;

if (args.Length < 3) { Console.Error.WriteLine("usage: pair <host:port> <dir> [file] | listen <port> <dir>"); return 2; }
var mode = args[0];
var dataDir = args[2];
var downloads = Path.Combine(dataDir, "received");
var gotClip = new TaskCompletionSource();
var gotStatus = new TaskCompletionSource();
var gotFile = new TaskCompletionSource();
var ready = new TaskCompletionSource<string>();

var service = new LinkService(new LinkOptions
{
    Os = "windows",
    DeviceName = "C# test client",
    DataDirectory = dataDir,
    ReceivedFilesDirectory = downloads,
    Status = new FakeStatus(),
    LinkPort = mode == "listen" ? int.Parse(args[1]) : 47852,
    BeaconPort = 47813,
    AutoAcceptPairing = true,
    Log = m =>
    {
        Console.WriteLine($"[c#] {m}");
        if (m.StartsWith("first status")) gotStatus.TrySetResult();
        if (m.StartsWith("file received")) gotFile.TrySetResult();
        if (m.StartsWith("ready with")) ready.TrySetResult(m);
    },
});
service.ClipReceived += _ => gotClip.TrySetResult();
service.Start();
if (mode == "pair") service.Pair(args[1]);

var timeout = Task.Delay(TimeSpan.FromSeconds(20));
if (await Task.WhenAny(ready.Task, timeout) == timeout) { Console.WriteLine("FAIL: never became ready"); return 1; }
var peer = service.Devices.First();
Console.WriteLine($"[c#] clip result: {service.SendClip("hello from C# ✓ \"quoted\"", null)}");
var filesOk = true;
if (mode == "pair" && args.Length > 3)
{
    await service.SendFiles([args[3]], peer.Id);
    filesOk = service.Transfers.First().State == TransferState.Done;
    Console.WriteLine($"[c#] file sent: {(filesOk ? "delivered" : service.Transfers.First().Error)}");
}
var all = Task.WhenAll(gotClip.Task, gotStatus.Task, mode == "listen" ? gotFile.Task : Task.CompletedTask);
if (await Task.WhenAny(all, Task.Delay(TimeSpan.FromSeconds(15))) != all) { Console.WriteLine("FAIL: missing clip/status/file from the Mac"); return 1; }
await Task.Delay(500);
service.Dispose();
Console.WriteLine(filesOk ? "PASS" : "FAIL: file");
return filesOk ? 0 : 1;

sealed class FakeStatus : IStatusProvider
{
    public PeerStatus Sample() => new(0.42, 6e9, 16e9, 0.8, true, null, null, null, 1000, 200, DateTime.UtcNow);
}
