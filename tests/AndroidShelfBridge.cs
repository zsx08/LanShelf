using LanShelf.Windows;
using System.IO;
using System.Net;
using System.Security.Cryptography;

internal static class AndroidShelfBridge
{
    internal static async Task PairDesktopAsync(string root, string phone, IPAddress android)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        var local = new LocalShelf(root);
        using var desktop = new ValidationPeer(local.NetworkDirectory);
        var trust = new PeerTrust(local.NetworkDirectory);
        File.WriteAllText(Path.Combine(root, "desktop.fingerprint"), desktop.Fingerprint);
        var request = Path.Combine(root, "desktop-pair.request");
        while (!File.Exists(request))
            await Task.Delay(200, timeout.Token);
        trust.Arm(phone);
        await desktop.PairAsync(android, phone, trust, timeout.Token);
        File.WriteAllText(Path.Combine(root, "desktop-pair.pass"), "Paired via direct Android TLS.");
    }

    internal static async Task RunAsync(string root, string phone, IPAddress android, IPAddress windows)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(15));
        var token = timeout.Token;
        var local = new LocalShelf(Path.Combine(root, "origin"));
        var thirdLocal = new LocalShelf(Path.Combine(root, "offline"));
        using var origin = new ValidationPeer(local.NetworkDirectory);
        using var offline = new ValidationPeer(thirdLocal.NetworkDirectory);
        var originTrust = new PeerTrust(local.NetworkDirectory);
        var offlineTrust = new PeerTrust(thirdLocal.NetworkDirectory);
        var shelf = origin.OpenSharedShelf(local, originTrust);
        var third = offline.OpenSharedShelf(thirdLocal, offlineTrust);

        PairingQrCheck.Write(new PairingInvite(windows, origin.Fingerprint), Path.Combine(root, "origin.png"));
        PairingQrCheck.Write(new PairingInvite(windows, offline.Fingerprint), Path.Combine(root, "offline.png"));
        using var originStop = CancellationTokenSource.CreateLinkedTokenSource(token);
        var listener = Start(origin, originTrust, local, shelf, originStop.Token);
        Write("fingerprint-origin", origin.Fingerprint);
        Write("fingerprint-offline", offline.Fingerprint);
        try
        {
            await Wait("origin.request");
            originTrust.Arm(phone);
            await origin.PairAsync(android, phone, originTrust, token);
            Write("origin.paired");
            await Wait("offline.request");
            offlineTrust.Arm(phone);
            await offline.PairAsync(android, phone, offlineTrust, token);
            offlineTrust.Arm(origin.Fingerprint);
            originTrust.Arm(offline.Fingerprint);
            await offline.PairAsync(IPAddress.Loopback, origin.Fingerprint, offlineTrust, token);
            Write("offline.paired");

            var fixture = Path.Combine(root, "阶段3-Windows-热点.bin");
            var bytes = Enumerable.Range(0, 227_333).Select(index => unchecked((byte)(index * 31 + 4))).ToArray();
            await File.WriteAllBytesAsync(fixture, bytes, token);
            var source = await shelf.ImportAsync(fixture, token);
            Write("origin.sha256", source.Sha256);
            Console.WriteLine("Windows origin added an authenticated shelf entry.");

            await Wait("phone-share.request");
            var phoneFile = await PullUntil(origin, shelf, item => item.Name == "fixture.bin" && item.Available);
            Write("android.sha256", Hash(phoneFile.Path));
            Console.WriteLine("Android system share replicated to Windows.");
            await Wait("relay.request");
            await Stop(originStop, listener);
            var replica = await PullUntil(offline, third, item => item.Id == source.Id && item.Available);
            if (Hash(replica.Path) != source.Sha256 || replica.Size != bytes.Length)
                throw new IOException("Android relay returned different bytes.");
            Write("relay.pass", Hash(replica.Path));
            Console.WriteLine("Windows origin offline; a different Windows identity recovered the original bytes directly from Android.");

            using var replicaStop = CancellationTokenSource.CreateLinkedTokenSource(token);
            var replicaListener = Start(offline, offlineTrust, thirdLocal, third, replicaStop.Token);
            try
            {
                third.Delete(replica.Id!);
                Write("delete.requested");
                while (true)
                {
                    await origin.SyncAsync(android, phone, shelf, token);
                    if (shelf.List().All(item => item.Id != source.Id))
                        break;
                    await Task.Delay(1400, token);
                }
                Write("delete.pass");
                Console.WriteLine("Android carried a signed deletion from the third node back to the original Windows node.");
            }
            finally
            {
                await Stop(replicaStop, replicaListener);
            }
        }
        finally
        {
            await Stop(originStop, listener);
        }

        Task Start(ValidationPeer peer, PeerTrust trust, LocalShelf files, SharedShelf shared, CancellationToken ct) =>
            peer.ListenWithShelfAsync(trust, files, _ => { }, _ => { }, ct, () => { }, () => { }, null, shared);

        async Task Wait(string name)
        {
            while (!File.Exists(Path.Combine(root, name)))
            {
                if (listener.IsFaulted)
                    await listener;
                await Task.Delay(250, token);
            }
        }

        async Task<ShelfFile> PullUntil(ValidationPeer peer, SharedShelf store, Func<ShelfFile, bool> select)
        {
            while (true)
            {
                await peer.SyncAsync(android, phone, store, token);
                if (store.List().FirstOrDefault(select) is { } result)
                    return result;
                await Task.Delay(1000, token);
            }
        }

        void Write(string name, string content = "PASS") => File.WriteAllText(Path.Combine(root, name), content);
    }

    private static string Hash(string file) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(file)));

    private static async Task Stop(CancellationTokenSource scope, Task listener)
    {
        await scope.CancelAsync();
        try { await listener; }
        catch (OperationCanceledException) when (scope.IsCancellationRequested) { }
    }
}
