using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using LanShelf.Windows;

internal static class Stage3
{
    internal static async Task RunAsync(string root, string path, CancellationToken token)
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        long Clock() => now;
        await using var origin = new Node(Path.Combine(root, "origin"), Clock);
        await using var replica = new Node(Path.Combine(root, "replica"), Clock);
        await using var offline = new Node(Path.Combine(root, "offline"), Clock, 650_000);

        await Task.WhenAll(origin.Start(token), replica.Start(token), offline.Start(token));
        await Pair(origin, replica, token);
        await origin.Peer.NotifySyncAsync(IPAddress.Loopback, replica.Peer.Fingerprint, token, replica.Port);
        Require(await replica.Hint.Task.WaitAsync(token) == origin.Peer.Fingerprint, "sync hint did not preserve authenticated sender");
        await Pair(replica, offline, token);
        var privateItem = await origin.Shelf.ImportTextAsync("此前只授权给副本节点", token);
        await replica.Pull(origin, token);
        Require(replica.Shelf.List().Any(item => item.Id == privateItem.Id), "authorized item did not replicate");
        await offline.Pull(replica, token);
        Require(offline.Shelf.List().Length == 0, "transitive trust opened access");
        await Pair(origin, offline, token);
        await offline.Pull(replica, token);
        Require(offline.Shelf.List().Length == 0, "pairing retroactively expanded a signed audience");
        await offline.Stop();

        var first = await origin.Shelf.ImportAsync(path, token);
        var duplicate = await origin.Shelf.ImportAsync(path, token);
        Require(first.Id != duplicate.Id && first.Path == duplicate.Path, "duplicate content did not share one physical blob");
        var link = await origin.Shelf.ImportTextAsync("https://example.invalid/测试", token);
        Require(link.Kind == "link", "link did not retain its content type");
        await replica.Pull(origin, token);
        Require(replica.Shelf.List().Count(item => item.Sha256 == first.Sha256 && item.Available) == 2,
            "replica did not preserve both operations");
        await origin.Stop();

        await offline.Start(token);
        using (var interrupted = CancellationTokenSource.CreateLinkedTokenSource(token))
        {
            try
            {
                await offline.Pull(replica, interrupted.Token, new InlineProgress(value =>
                {
                    if (value.Bytes >= 128 * 1024 && value.Bytes < value.Total)
                        interrupted.Cancel();
                }));
                throw new InvalidOperationException("a cancelled sync completed");
            }
            catch (OperationCanceledException) when (interrupted.IsCancellationRequested) { }
        }
        Require(offline.Shelf.List().Where(item => item.Sha256 == first.Sha256).All(item => !item.Available),
            "a cancelled receive published a partial payload");
        await offline.Pull(replica, token);
        var received = offline.Shelf.List().Single(item => item.Id == first.Id);
        Require(received.Available && Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(received.Path))) == first.Sha256,
            "replica catch-up did not preserve original bytes");
        Require(offline.Shelf.List().Single(item => item.Id == link.Id).Text == "https://example.invalid/测试",
            "link changed during sync");
        Require(offline.Shelf.ReadText(link.Id!) == "https://example.invalid/测试", "link clipboard content differs");
        Require(offline.Shelf.List().Select(item => item.Id).ToHashSet().SetEquals(new[] { first.Id, duplicate.Id, link.Id }),
            "the three nodes did not converge on exactly the authorized shared IDs");

        offline.Shelf.Delete(first.Id!);
        replica.Shelf.Delete(first.Id!);
        await replica.Pull(offline, token);
        await offline.Pull(replica, token);
        await origin.Start(token);
        await origin.Pull(replica, token);
        foreach (var node in new[] { origin, replica, offline })
        {
            var rows = node.Shelf.List();
            Require(rows.All(item => item.Id != first.Id), "a deleted entry reappeared");
            Require(rows.Single(item => item.Id == duplicate.Id).Available, "deletion removed a distinct same-content entry");
        }

        var largePath = Path.Combine(root, "network-interruption.bin");
        await using (var input = File.Create(largePath))
            input.SetLength(24_000_000);
        var large = await replica.Shelf.ImportAsync(largePath, token);
        bool interruptedSocket = false;
        try
        {
            await origin.Pull(replica, token, new InlineProgress(value =>
            {
                if (!interruptedSocket && value.Total == large.Size && value.Bytes < value.Total)
                {
                    interruptedSocket = true;
                    replica.Peer.CancelReceive();
                }
            }));
            throw new InvalidOperationException("a disconnected TLS stream published its file");
        }
        catch (IOException) when (interruptedSocket) { }
        Require(!origin.Shelf.List().Single(item => item.Id == large.Id).Available,
            "the shelf marked an interrupted transfer available");
        await origin.Pull(replica, token);
        var recovered = origin.Shelf.List().Single(item => item.Id == large.Id);
        await using (var content = LocalShelf.OpenRead(recovered.Path))
            Require(Convert.ToHexString(await SHA256.HashDataAsync(content, token)) == large.Sha256,
                "TLS disconnect recovery changed the payload");
        var exported = (await new LocalShelf(Path.Combine(root, "delayed-export")).ExportAsync([recovered], token)).Single();
        origin.Shelf.Delete(large.Id!);
        replica.Shelf.Delete(large.Id!);
        await using (var externalReader = File.OpenRead(exported))
            Require(Convert.ToHexString(await SHA256.HashDataAsync(externalReader, token)) == large.Sha256,
                "a later reader lost access to the exported file after shared deletion");
        Console.WriteLine("PASS: interrupted real TLS socket reports failure, retries intact, delayed export remains readable after shared deletion");

        var additional = Path.Combine(root, "additional.bin");
        await File.WriteAllBytesAsync(additional, new byte[400_000], token);
        now += 1000;
        var newer = await origin.Shelf.ImportAsync(additional, token);
        await replica.Pull(origin, token);
        await offline.Pull(replica, token);
        Require(offline.Shelf.List().Single(item => item.Id == newer.Id).Available, "quota rejected a file which fit");
        Require(!offline.Shelf.List().Single(item => item.Id == duplicate.Id).Available, "quota did not evict the oldest blob");
        await offline.Pull(replica, token);
        Require(!offline.Shelf.List().Single(item => item.Id == duplicate.Id).Available, "eviction caused immediate redownload");
        offline.Shelf.Settings.Save(new(100, 900_000, 650_000, false));
        await offline.Reopen(token);
        Require(offline.Shelf.List().Single(item => item.Id == newer.Id).Available &&
            !offline.Shelf.Settings.Value.CatchUp && offline.Shelf.Settings.Value.RetentionMinutes == 100,
            "restart did not recover cache and settings");

        now += 86_400_000;
        origin.Shelf.Maintain();
        replica.Shelf.Maintain();
        offline.Shelf.Maintain();
        await offline.Pull(replica, token);
        Require(offline.Shelf.List().Length == 0 && !File.Exists(received.Path),
            "expired bytes survived cleanup or were restored");

        await using (var untrusted = new Node(Path.Combine(root, "unknown"), Clock))
        {
            await Reject(() => untrusted.Peer.SyncAsync(IPAddress.Loopback, replica.Peer.Fingerprint, untrusted.Shelf,
                token, replica.Port));
            await Reject(() => untrusted.Peer.NotifySyncAsync(IPAddress.Loopback, replica.Peer.Fingerprint, token, replica.Port));
        }
        origin.Shelf.Settings.Save(new(0, 100_000_000, 2_000_000_000, true, 49222));
        var durable = await origin.Shelf.ImportTextAsync("persistent",token);
        await replica.Pull(origin,token);
        now += 40L * 86_400_000;
        await origin.Reopen(token);
        Require(origin.Shelf.Settings.Value.Port==49222 && origin.Shelf.ReadText(durable.Id!)=="persistent"
            && replica.Shelf.ReadText(durable.Id!)=="persistent","permanent retention or custom port lost");
        replica.Shelf.Delete(durable.Id!);
        await origin.Pull(replica,token);
        Require(origin.Shelf.List().All(item=>item.Id!=durable.Id),"permanent entry could not be deleted");
        Console.WriteLine("PASS: permanent retention after 40-day clock advance, deletion and custom port persistence");
        replica.Trust.Revoke(offline.Peer.Fingerprint);
        await Reject(() => offline.Pull(replica, token));
        Console.WriteLine("PASS: three real TLS nodes, audience authorization, offline alternate replica, typed content, retry, deduplication, convergent deletion, expiry, quota and restart");
    }

    internal static async Task Stress(string root, CancellationToken token)
    {
        long Clock() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        await using var a = new Node(Path.Combine(root,"a"),Clock);
        await using var b = new Node(Path.Combine(root,"b"),Clock);
        await using var c = new Node(Path.Combine(root,"c"),Clock);
        await Task.WhenAll(a.Start(token),b.Start(token),c.Start(token));
        await Pair(a,b,token);
        await Pair(a,c,token);
        await Pair(b,c,token);
        var path = Path.Combine(root,"batch.bin");
        await File.WriteAllBytesAsync(path, RandomNumberGenerator.GetBytes(1_000_000),token);
        var timer = System.Diagnostics.Stopwatch.StartNew();
        var first = await a.Shelf.ImportAsync(path,token);
        await Task.WhenAll(b.Pull(a,token),c.Pull(a,token));
        Require(new[]{b,c}.All(n => n.Shelf.List().Single().Sha256 == first.Sha256), "concurrent receive failed");
        Console.WriteLine($"PASS: 1 MB to two loopback peers including import and queries {timer.ElapsedMilliseconds} ms");
        await File.WriteAllBytesAsync(first.Path,new byte[1_000_000],token);
        try
        {
            await new LocalShelf(root).ExportAsync([first],token);
            throw new InvalidOperationException("corrupt blob exported");
        }
        catch (IOException) { }
        await a.Shelf.ImportAsync(path,token);
        Require(Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(first.Path,token))) == first.Sha256,
            "reimport did not repair corruption");
        for (var i=0; i<12; i++)
            await Task.WhenAll(a.Shelf.ImportTextAsync($"alpha {i}",token), b.Shelf.ImportTextAsync($"beta {i}",token));
        await Task.WhenAll(a.Pull(b,token),b.Pull(a,token));
        await c.Pull(a,token);
        var ids=a.Shelf.List().Select(x=>x.Id).ToHashSet();
        Require(ids.Count==26 && new[]{b,c}.All(n=>ids.SetEquals(n.Shelf.List().Where(x=>x.Available).Select(x=>x.Id))),
            "batch convergence failed");
        c.Shelf.LocalCopy(first.Id!,false);
        await c.Pull(a,token);
        Require(!c.Shelf.List().Single(x=>x.Id==first.Id).Available,"cleared item was fetched again");
        c.Shelf.LocalCopy(first.Id!,true);
        await c.Pull(a,token);
        Require(c.Shelf.List().Single(x=>x.Id==first.Id).Available,"manual recovery failed");
        var partial=Path.Combine(root,"c","shared","stage","orphan.part");
        await File.WriteAllTextAsync(partial,"unfinished",token);
        await c.Reopen(token);
        Require(!File.Exists(partial) && c.Shelf.List().Length==26,"restart cleanup failed");
        await using (var file = File.Create(path)) file.SetLength(100_000_000);
        timer.Restart();
        var large=await a.Shelf.ImportAsync(path,token);
        await c.Pull(a,token);
        var copy=c.Shelf.List().Single(x=>x.Id==large.Id);
        await using var stream=File.OpenRead(copy.Path);
        Require(Convert.ToHexString(await SHA256.HashDataAsync(stream,token))==large.Sha256,"large transfer failed");
        Console.WriteLine($"PASS: concurrent writers, 26 entries, orphan cleanup, corruption rejection and repair, 100 MB TLS {timer.ElapsedMilliseconds} ms");
    }

    private static async Task Pair(Node first, Node second, CancellationToken token)
    {
        first.Trust.Arm(second.Peer.Fingerprint);
        second.Trust.Arm(first.Peer.Fingerprint);
        await first.Peer.PairAsync(IPAddress.Loopback, second.Peer.Fingerprint, first.Trust, token, second.Port);
    }

    private static async Task Reject(Func<Task> run)
    {
        try { await run(); }
        catch (Exception error) when (error is AuthenticationException or IOException or SocketException) { return; }
        throw new InvalidOperationException("an unauthorized sync succeeded");
    }

    private static void Require(bool expression, string failure)
    {
        if (!expression)
            throw new InvalidOperationException(failure);
    }

    private sealed class InlineProgress(Action<TransferProgress> report) : IProgress<TransferProgress>
    {
        public void Report(TransferProgress value) => report(value);
    }

    private sealed class Node : IAsyncDisposable
    {
        private readonly string identityDirectory;
        private readonly LocalShelf local;
        private readonly Func<long> clock;
        private readonly long capacity;
        private Task? listener;
        private CancellationTokenSource? stopped;
        internal ValidationPeer Peer { get; private set; }
        internal PeerTrust Trust { get; private set; }
        internal SharedShelf Shelf { get; private set; }
        internal int Port { get; }
        internal TaskCompletionSource<string> Hint { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal Node(string root, Func<long> clock, long capacity = 2_000_000_000)
        {
            this.clock = clock;
            this.capacity = capacity;
            local = new LocalShelf(root);
            identityDirectory = local.NetworkDirectory;
            Peer = new ValidationPeer(identityDirectory);
            Trust = new PeerTrust(identityDirectory);
            Shelf = Peer.OpenSharedShelf(local, Trust, clock, capacity);
            var probe = new TcpListener(IPAddress.Loopback, 0);
            probe.Start();
            Port = ((IPEndPoint)probe.LocalEndpoint).Port;
            probe.Stop();
        }

        internal Task Start(CancellationToken token)
        {
            stopped = CancellationTokenSource.CreateLinkedTokenSource(token);
            var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            listener = Peer.ListenWithShelfAsync(Trust, local, _ => { }, _ => { }, stopped.Token,
                () => ready.SetResult(), () => { }, null, Shelf, Port, pin => Hint.TrySetResult(pin));
            return Task.WhenAny(ready.Task, listener).Unwrap();
        }

        internal Task Pull(Node remote, CancellationToken token, IProgress<TransferProgress>? progress = null) =>
            Peer.SyncAsync(IPAddress.Loopback, remote.Peer.Fingerprint, Shelf, token, remote.Port, progress);

        internal async Task Reopen(CancellationToken token)
        {
            await Stop();
            Peer.Dispose();
            Peer = new ValidationPeer(identityDirectory);
            Trust = new PeerTrust(identityDirectory);
            Shelf = Peer.OpenSharedShelf(local, Trust, clock, capacity);
            await Start(token);
        }

        internal async Task Stop()
        {
            if (listener is null || stopped is null)
                return;
            stopped.Cancel();
            try { await listener; }
            catch (OperationCanceledException) when (stopped.IsCancellationRequested) { }
            stopped.Dispose();
            stopped = null;
            listener = null;
        }

        public async ValueTask DisposeAsync()
        {
            await Stop();
            Peer.Dispose();
            using var key = CngKey.Open(DeviceIdentity.KeyName(identityDirectory));
            key.Delete();
        }
    }
}
