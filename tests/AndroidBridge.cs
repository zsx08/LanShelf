using LanShelf.Windows;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.Authentication;

internal static class AndroidBridge
{
    // The same physical-device test runs on a direct address or an ADB port bridge.
    public static async Task RunAsync(string exchange, string pin, IPAddress address, int port,
        IPAddress? localAddress = null)
    {
        if (port is < 1024 or > 65535)
            throw new ArgumentOutOfRangeException(nameof(port));

        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(10));
        var networkDirectory = Path.Combine(exchange, "network");
        using var client = new ValidationPeer(networkDirectory);
        var trust = new PeerTrust(networkDirectory);
        var token = timeout.Token;
        var fingerprint = ValidationPeer.ParseFingerprint(pin);
        var approved = Convert.ToHexString(fingerprint);
        var shelf = new LocalShelf(Path.Combine(exchange, "windows"));
        var sample = Path.Combine(exchange, "windows-to-android.bin");
        await File.WriteAllBytesAsync(sample,
            Enumerable.Range(0, 200_003).Select(index => unchecked((byte)(index * 23))).ToArray(), token);
        var file = await shelf.ImportAsync(sample, token);
        if (localAddress is not null)
            PairingQrCheck.Write(new PairingInvite(localAddress, client.Fingerprint), Path.Combine(exchange, "windows-pair.png"));
        var received = new TaskCompletionSource<ShelfFile>(TaskCreationOptions.RunContinuationsAsynchronously);
        var listener = client.ListenAsync(trust, shelf, item => received.TrySetResult(item),
            message => Console.WriteLine(message), token, () =>
            {
                File.WriteAllText(Path.Combine(exchange, "fingerprint"), client.Fingerprint);
            }, () => { });
        var discovery = IPAddress.IsLoopback(address) ? Task.CompletedTask :
            LanDiscovery.RunAsync(devices =>
            {
                File.WriteAllLines(Path.Combine(exchange, "discovered.txt"), devices.Select(device => device.Label));
            }, token, client.Fingerprint);

        try
        {
            await WaitForRequest("send.request");
            trust.Arm(approved);
            await client.PairAsync(address, approved, trust, token, port);
            await client.SendAsync(address, fingerprint, file, token, port);
            await File.WriteAllTextAsync(Path.Combine(exchange, "sent.sha256"), file.Sha256, token);
            Console.WriteLine("Windows → Android: pinned TLS peer acknowledged validated file.");

            var incoming = await received.Task.WaitAsync(token);
            await File.WriteAllTextAsync(Path.Combine(exchange, "received.sha256"), incoming.Sha256, token);
            Console.WriteLine("Android → Windows: file length and SHA-256 verified.");
            if (localAddress is not null)
            {
                await WaitForRequest("restart.request");
                await client.CheckAsync(address, fingerprint, token, port);
                await File.WriteAllTextAsync(Path.Combine(exchange, "restart.pass"), "Trusted peer authenticated after restart.", token);
                Console.WriteLine("Android restart: original key and retained trust authenticated.");

                await WaitForRequest("revoked.request");
                using var reachability = new TcpClient(AddressFamily.InterNetwork);
                await reachability.ConnectAsync(address, port, token);
                reachability.Close();
                try
                {
                    await client.CheckAsync(address, fingerprint, token, port);
                }
                catch (Exception error) when (error is IOException or AuthenticationException)
                {
                    await File.WriteAllTextAsync(Path.Combine(exchange, "revoked.pass"), "Reachable peer rejected the revoked certificate.", token);
                    Console.WriteLine("Android revocation: TCP was reachable and certificate authentication was refused.");
                    return;
                }
                throw new InvalidOperationException("Android still allowed the revoked peer to authenticate.");
            }
        }

        finally
        {
            await timeout.CancelAsync();
            try
            {
                await Task.WhenAll(listener, discovery);
            }
            catch (OperationCanceledException) { }
        }

        async Task WaitForRequest(string name)
        {
            while (!File.Exists(Path.Combine(exchange, name)))
            {
                if (listener.IsCompleted)
                    await listener;
                await Task.Delay(250, token);
            }
        }
    }
}
