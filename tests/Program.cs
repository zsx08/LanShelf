using LanShelf.Windows;
using System.IO;
using System.Net;
using System.Security.Authentication;
using System.Security.Cryptography;

if (args is ["--fullscreen-fixture" or "--windowed-fixture"])
{
    var thread = new Thread(() => Stage4.DesktopFixture(args[0] == "--fullscreen-fixture"));
    thread.SetApartmentState(ApartmentState.STA);
    thread.Start();
    thread.Join();
    return;
}

if (args is ["--emulator-pair", var adbPath, var serial, var adbServer])
{
    await EmulatorPair.Run(adbPath,serial,int.Parse(adbServer));
    return;
}

if (args is ["--qr", var operation, var path])
{
    PairingQrCheck.Run(operation, path);
    return;
}

if (args is ["--android-bridge", var exchangeDirectory, var androidPin, var forwardPort])
{
    await AndroidBridge.RunAsync(exchangeDirectory, androidPin, IPAddress.Loopback, int.Parse(forwardPort));
    return;
}

if (args is ["--android-shelf", var shelfExchange, var shelfPin, var shelfAndroid, var shelfWindows])
{
    await AndroidShelfBridge.RunAsync(shelfExchange, shelfPin, ValidationPeer.ParseAddress(shelfAndroid),
        ValidationPeer.ParseAddress(shelfWindows));
    return;
}

if (args is ["--pair-desktop-profile", var desktopRoot, var desktopPin, var desktopAndroid])
{
    await AndroidShelfBridge.PairDesktopAsync(desktopRoot, desktopPin, ValidationPeer.ParseAddress(desktopAndroid));
    return;
}

if (args is ["--android-lan", var lanExchange, var lanPin, var lanAddress])
{
    await AndroidBridge.RunAsync(lanExchange, lanPin, ValidationPeer.ParseAddress(lanAddress), ValidationPeer.Port);
    return;
}

if (args is ["--android-validate", var deviceExchange, var devicePin, var deviceAddress, var localAddress])
{
    await AndroidBridge.RunAsync(deviceExchange, devicePin, ValidationPeer.ParseAddress(deviceAddress),
        ValidationPeer.Port, ValidationPeer.ParseAddress(localAddress));
    return;
}

if (args is ["--android-bridge-validate", var usbExchange, var usbPin, var usbPort])
{
    await AndroidBridge.RunAsync(usbExchange, usbPin, IPAddress.Loopback, int.Parse(usbPort),
        IPAddress.Loopback);
    return;
}

if (args is ["--discover", var seconds])
{
    using var discoveryWindow = new CancellationTokenSource(TimeSpan.FromSeconds(int.Parse(seconds)));
    var androidFound = false;
    try
    {
        await LanDiscovery.RunAsync(devices =>
        {
            if (devices.Any(device => device.Platform == "Android"))
            {
                androidFound = true;
                discoveryWindow.Cancel();
            }
        }, discoveryWindow.Token);
    }
    catch (OperationCanceledException) when (discoveryWindow.IsCancellationRequested) { }
    Console.WriteLine(androidFound ? "Android discovery packet received." : "No Android discovery packet received.");
    return;
}

var root = Path.Combine(Path.GetTempPath(), $"LanShelf-Test-{Guid.NewGuid():N}");
Directory.CreateDirectory(root);
try
{
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(180));
    var token = timeout.Token;
    var source = Path.Combine(root, "样本.bin");
    var bytes = Enumerable.Range(0, 500_003).Select(value => unchecked((byte)(value * 17))).ToArray();
    var digest = Convert.ToHexString(SHA256.HashData(bytes));
    await File.WriteAllBytesAsync(source, bytes, token);

    var sourceShelf = new LocalShelf(Path.Combine(root, "source"));
    var example = await sourceShelf.ImportAsync(source, token);
    var duplicate = await sourceShelf.ImportAsync(source, token);
    Assert(example.Sha256 == digest, "imported SHA-256 differs");
    Assert((await File.ReadAllBytesAsync(source, token)).SequenceEqual(bytes), "source changed");
    Assert(example.Path != duplicate.Path, "duplicate user operations collapsed");
    var exports = await sourceShelf.ExportAsync([example, duplicate], token);
    Assert(exports.Distinct().Count() == 2, "export paths collided");
    Assert(exports.All(path => File.ReadAllBytes(path).SequenceEqual(bytes)), "export content differs");
    Assert((await sourceShelf.LoadAsync(token)).Length == 2, "restart restoration differs");
    Console.WriteLine("PASS: local import, duplicate entries, export bytes, shelf reload");

    var incomplete = new LocalShelf(Path.Combine(root, "incomplete"));
    await Reject<IOException>(() =>
        incomplete.ImportStreamAsync("..\\escape.bin", new MemoryStream(bytes), bytes.Length, digest, token));
    await Reject<IOException>(() =>
        incomplete.ImportStreamAsync("NUL.txt", new MemoryStream(bytes), bytes.Length, digest, token));
    await Reject<IOException>(() =>
        incomplete.ImportStreamAsync("big.bin", Stream.Null, LocalShelf.FileLimit + 1, digest, token));
    await Reject<EndOfStreamException>(() =>
        incomplete.ImportStreamAsync("truncated.bin", new MemoryStream(bytes), bytes.Length + 1, digest, token));
    await Reject<IOException>(() =>
        incomplete.ImportStreamAsync("corrupted.bin", new MemoryStream(bytes), bytes.Length, new string('A', 64), token));
    Assert((await incomplete.LoadAsync(token)).Length == 0, "rejected file was published");
    Console.WriteLine("PASS: invalid name, Windows reserved name, excessive file length, truncated and corrupt files");

    // Avoid contending with a running desktop installation during loopback checks.
    using (var reservation = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0))
    {
        reservation.Start();
        ValidationPeer.Port = ((IPEndPoint)reservation.LocalEndpoint).Port;
    }
    using var peerA = new ValidationPeer();
    using var peerB = new ValidationPeer();
    using var unapproved = new ValidationPeer();
    var pinA = ValidationPeer.ParseFingerprint(peerA.Fingerprint);
    var pinB = ValidationPeer.ParseFingerprint(peerB.Fingerprint);
    var targetShelf = new LocalShelf(Path.Combine(root, "target"));
    var pinMismatchReported = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    using (var scope = CancellationTokenSource.CreateLinkedTokenSource(token))
    {
        var accepted = new TaskCompletionSource<ShelfFile>(TaskCreationOptions.RunContinuationsAsynchronously);
        var listening = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var loop = peerB.ListenAsync(pinA, targetShelf, item => accepted.TrySetResult(item),
            _ => pinMismatchReported.TrySetResult(), scope.Token, () => listening.TrySetResult());
        await Task.WhenAny(listening.Task,loop).Unwrap().WaitAsync(token);
        await Reject<Exception>(() => unapproved.SendAsync(IPAddress.Loopback, pinB, example, token),
            error => error is IOException or AuthenticationException);
        await pinMismatchReported.Task.WaitAsync(token);
        Assert((await targetShelf.LoadAsync(token)).Length == 0, "unapproved peer wrote an entry");
        await peerA.SendAsync(IPAddress.Loopback, pinB, example, token);
        var received = await accepted.Task.WaitAsync(token);
        Assert(received.Name == example.Name && received.Sha256 == digest, "TLS metadata differs");
        Assert((await File.ReadAllBytesAsync(received.Path, token)).SequenceEqual(bytes), "TLS bytes differ");
        scope.Cancel();
        await WaitForStop(loop);
        Console.WriteLine("PASS: TLS 1.3 transfer A→B and rejection of an unapproved client certificate");

        using var reverseScope = CancellationTokenSource.CreateLinkedTokenSource(token);
        var reverse = new LocalShelf(Path.Combine(root, "reverse"));
        var returned = new TaskCompletionSource<ShelfFile>(TaskCreationOptions.RunContinuationsAsynchronously);
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reverseLoop = peerA.ListenAsync(pinB, reverse, item => returned.TrySetResult(item),
            failure => returned.TrySetException(new IOException(failure)), reverseScope.Token, () => ready.TrySetResult());
        await Task.WhenAny(ready.Task,reverseLoop).Unwrap().WaitAsync(token);
        await peerB.SendAsync(IPAddress.Loopback, pinA, received, token);
        var result = await returned.Task.WaitAsync(token);
        Assert(result.Sha256 == digest, "reverse transfer SHA-256 differs");
        Assert((await File.ReadAllBytesAsync(result.Path, token)).SequenceEqual(bytes), "reverse bytes differ");
        reverseScope.Cancel();
        await WaitForStop(reverseLoop);
        Console.WriteLine("PASS: TLS 1.3 transfer B→A and exact SHA-256");
    }
    await Stage2.RunAsync(Path.Combine(root, "stage2"), example, token);
    await Stage3.RunAsync(Path.Combine(root, "stage3"), source, token);
    await Stage3.Stress(Path.Combine(root, "stage7"), token);
    await Stage4.RunAsync(Path.Combine(root, "stage4"), source, token);
}
finally
{
    Directory.Delete(root, recursive: true);
}

static void Assert(bool condition, string message)
{
    if (!condition)
        throw new InvalidOperationException(message);
}

static async Task Reject<T>(Func<Task> action, Func<T, bool>? filter = null) where T : Exception
{
    try
    {
        await action();
    }
    catch (T error) when (filter?.Invoke(error) ?? true)
    {
        return;
    }
    throw new InvalidOperationException($"Expected {typeof(T).Name}");
}

static async Task WaitForStop(Task listener)
{
    try
    {
        await listener;
    }
    catch (OperationCanceledException) { }
}
