using System.IO;
using System.Collections.Concurrent;
using System.Net.Sockets;
using System.Security.Authentication;

namespace LanShelf.Windows;

internal sealed class ShelfSession
{
    private readonly CancellationTokenSource lifetime = new();
    private readonly SynchronizationContext ui;
    private readonly Task[] tasks;
    private readonly LocalShelf local;
    private readonly Dictionary<string, (long Due, int Failures)> probes = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, byte> requested = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, long> lastSynced = new(StringComparer.Ordinal);
    private int announcement;
    private int paused;
    private readonly object syncGate = new();
    private readonly HashSet<CancellationTokenSource> running = [];
    private readonly ConcurrentDictionary<string,byte> failedSync = new();
    private readonly ConcurrentDictionary<string,byte> manual = new();
    internal void Reconnect(string pin) => manual[pin] = 1;
    private int onlineCount;
    private volatile HashSet<string> onlinePins = new(StringComparer.Ordinal);
    private volatile LanDevice[] devices = [];
    private int closed;
    private readonly long started = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    private readonly ConcurrentQueue<string> diagnostics = new();
    internal string[] Diagnostics => Shared.Settings.Value.LogLevel==0 ? [] : diagnostics.ToArray();
    private void Record(string category,int level=1)
    {
        if (Shared.Settings.Value.LogLevel<level) return;
        diagnostics.Enqueue($"{DateTime.Now:HH:mm:ss} {category}");
        while (diagnostics.Count>48) diagnostics.TryDequeue(out _);
    }

    internal ShelfSession(LocalShelf local)
    {
        this.local = local;
        ui = SynchronizationContext.Current ?? throw new InvalidOperationException("缺少桌面窗口同步上下文。");
        Trust = new PeerTrust(local.NetworkDirectory);
        Peer = new ValidationPeer(local.NetworkDirectory) { RequireCode = true };
        try
        {
            Shared = Peer.OpenSharedShelf(local, Trust);
        }
        catch
        {
            Peer.Dispose();
            throw;
        }
        ValidationPeer.Port = Shared.Settings.Value.Port;
        Shared.LocalChanged += Announce;
        tasks = [Task.Run(ListenAsync), Task.Run(DiscoverAsync), Task.Run(SyncPeersAsync)];
    }

    internal ValidationPeer Peer { get; }
    internal PeerTrust Trust { get; }
    internal SharedShelf Shared { get; }
    internal LanDevice[] Devices => devices;
    internal bool Paused => Volatile.Read(ref paused) != 0;
    internal int OnlineCount => Volatile.Read(ref onlineCount);
    internal bool IsOnline(string pin) => onlinePins.Contains(pin);
    internal event Action? DiscoveryChanged;
    internal event Action? TrustChanged;
    internal event Action<ShelfFile>? LegacyReceived;
    internal event Action<string>? Feedback;
    internal event Action<string>? Link;
    internal event Action<TransferProgress>? Progress;
    internal event Action<int>? OnlineChanged;

    private async Task ListenAsync()
    {
        try
        {
            await Peer.ListenWithShelfAsync(Trust, local, file => Post(() => LegacyReceived?.Invoke(file)),
                message => Post(() => Feedback?.Invoke(message)), lifetime.Token,
                () => Post(() => Link?.Invoke($"正在监听 TCP {ValidationPeer.Port}。")),
                () => Post(() => TrustChanged?.Invoke()), new Progress<TransferProgress>(Report), Shared,
                syncHint: pin => requested.TryAdd(pin, 0));
        }
        catch (OperationCanceledException) { }
        catch (SocketException error)
        {
            Post(() => Feedback?.Invoke($"无法监听端口 {ValidationPeer.Port}。{error.Message}"));
        }
    }

    private async Task DiscoverAsync()
    {
        try
        {
            await LanDiscovery.RunAsync(found =>
            {
                devices = found;
                Post(() => DiscoveryChanged?.Invoke());
            }, lifetime.Token, Peer.Fingerprint, Shared.Settings.Value.Name, Shared.Settings.Value.Adapter);
        }
        catch (OperationCanceledException) { }
        catch (SocketException)
        {
            Post(() => Feedback?.Invoke("无法启动自动发现。可输入对端的 IPv4 地址。"));
        }
    }

    private async Task SyncPeersAsync()
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(2));
        var nextCleanup = 0L;
        try
        {
            do
            {
                if (Environment.TickCount64 >= nextCleanup)
                {
                    nextCleanup = Environment.TickCount64 + 60_000;
                    try
                    {
                        Shared.Maintain();
                        local.CleanExports();
                    }
                    catch (IOException error) { Post(() => Feedback?.Invoke(error.Message)); }
                }
                var peers = Trust.List().Where(device => !device.Paused).ToArray();
                var pins = peers.Select(device => device.Fingerprint).ToHashSet();
                foreach (var removed in probes.Keys.Where(pin => !pins.Contains(pin)).ToArray())
                {
                    probes.Remove(removed);
                    requested.TryRemove(removed, out _);
                    lastSynced.TryRemove(removed,out _);
                    failedSync.TryRemove(removed,out _);
                }
                if (!Paused && Interlocked.Exchange(ref announcement, 0) != 0)
                {
                    await Task.WhenAll(peers.Where(device => lastSynced.ContainsKey(device.Fingerprint) &&
                        probes.GetValueOrDefault(device.Fingerprint).Failures == 0).Take(16).Select(NotifyAsync));
                }
                var settings = Shared.Settings.Value;
                var due = peers.Where(device => manual.ContainsKey(device.Fingerprint) ||
                    (settings.Reconnect || probes.GetValueOrDefault(device.Fingerprint).Failures == 0) &&
                    (probes.GetValueOrDefault(device.Fingerprint).Due <= Environment.TickCount64 ||
                    requested.ContainsKey(device.Fingerprint) &&
                        lastSynced.GetValueOrDefault(device.Fingerprint) + 3000 <= Environment.TickCount64)).OrderByDescending(d => manual.ContainsKey(d.Fingerprint))
                    .ThenBy(d => probes.GetValueOrDefault(d.Fingerprint).Due).Take(4).ToArray();
                foreach (var group in due.Chunk(settings.Parallel))
                {
                    var results = await Task.WhenAll(group.Select(async device =>
                    {
                        var force = manual.TryRemove(device.Fingerprint,out _);
                        if (force) failedSync.TryRemove(device.Fingerprint,out _);
                        requested.TryRemove(device.Fingerprint, out _);
                        var hint = devices.FirstOrDefault(found => found.Fingerprint == device.Fingerprint);
                        var online = await ProbeAsync(device, device.Address,force) ||
                            (hint is not null && hint.Address.ToString() != device.Address &&
                            await ProbeAsync(device, hint.Address.ToString(),force));
                        return (device,online);
                    }));
                    foreach (var (device,online) in results)
                    {
                        var failures = online ? 0 : Math.Min(probes.GetValueOrDefault(device.Fingerprint).Failures + 1, 4);
                        var delay = online ? 9_000 : Math.Min(60_000, 5_000 << failures);
                        probes[device.Fingerprint] = (Environment.TickCount64 + delay + Random.Shared.Next(1000), failures);
                    }
                }
                var visible = probes.Where(probe => probe.Value.Failures == 0).Select(probe => probe.Key)
                    .ToHashSet(StringComparer.Ordinal);
                var changed = !visible.SetEquals(onlinePins);
                onlinePins = visible;
                var count = visible.Count;
                if (Interlocked.Exchange(ref onlineCount, count) != count)
                    Post(() => OnlineChanged?.Invoke(count));
                if (changed)
                    Post(() => TrustChanged?.Invoke());
            } while (await timer.WaitForNextTickAsync(lifetime.Token));
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
    }

    private async Task<bool> ProbeAsync(TrustedPeer device, string ip,bool force)
    {
        try
        {
            var address = ValidationPeer.ParseAddress(ip);
            await Peer.CheckAsync(address, ValidationPeer.ParseFingerprint(device.Fingerprint), lifetime.Token);
            Trust.Observe(device.Fingerprint, address, devices.FirstOrDefault(found =>
                found.Fingerprint == device.Fingerprint && found.Address.Equals(address))?.Platform);
            if (address.ToString() != device.Address)
                Post(() => TrustChanged?.Invoke());
            Record("TLS 认证成功",2);
            if (!Paused && (force || Shared.Settings.Value.AutoReceive && (Shared.Settings.Value.Retry || !failedSync.ContainsKey(device.Fingerprint))))
            {
                using var run = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
                lock (syncGate)
                {
                    if (Paused)
                        return true;
                    running.Add(run);
                }
                try
                {
                    await Peer.SyncAsync(address, device.Fingerprint, Shared, run.Token,
                        progress: new Progress<TransferProgress>(Report),
                        createdSince: force || Shared.Settings.Value.CatchUp ? 0 : started);
                    failedSync.TryRemove(device.Fingerprint,out _);
                    lastSynced[device.Fingerprint] = Environment.TickCount64;
                    Post(() => Link?.Invoke($"已同步 {address} 的共享中转栏。"));
                }
                catch (Exception error) when (IsConnectionError(error))
                {
                    Record("同步未完成");
                    failedSync[device.Fingerprint]=1;
                    if (!lifetime.IsCancellationRequested)
                        Post(() => Link?.Invoke($"已连接 {address}。共享同步未完成，可手动重连。"));
                }
                finally
                {
                    lock (syncGate)
                        running.Remove(run);
                }
            }
            else
                Post(() => Link?.Invoke($"可信设备 {address} 在线。自动同步暂停，可手动重连。"));
            return true;
        }
        catch (Exception error) when (IsConnectionError(error))
        {
            Record("设备未连接");
            return false;
        }
    }

    internal bool TogglePause()
    {
        lock (syncGate)
        {
            var next = !Paused;
            Shared.SyncPaused = next;
            Volatile.Write(ref paused, next ? 1 : 0);
            if (next)
            {
                foreach (var sync in running) sync.Cancel();
                Peer.CancelReceive();
            }
            return next;
        }
    }

    internal void CancelSync()
    {
        lock (syncGate)
            foreach (var sync in running) sync.Cancel();
    }

    private void Announce() => Interlocked.Exchange(ref announcement, 1);

    private async Task NotifyAsync(TrustedPeer device)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        timeout.CancelAfter(TimeSpan.FromSeconds(2));
        try
        {
            await Peer.NotifySyncAsync(ValidationPeer.ParseAddress(device.Address), device.Fingerprint, timeout.Token);
        }
        catch (Exception error) when (IsConnectionError(error)) { }
    }

    internal async Task CloseAsync()
    {
        if (Interlocked.Exchange(ref closed, 1) != 0)
            return;
        lifetime.Cancel();
        Shared.LocalChanged -= Announce;
        Peer.CancelReceive();
        try { await Task.WhenAll(tasks); }
        finally
        {
            Peer.Dispose();
            lifetime.Dispose();
        }
    }

    private void Report(TransferProgress progress) => Post(() => Progress?.Invoke(progress));

    private void Post(Action action) => ui.Post(_ =>
    {
        if (Volatile.Read(ref closed) == 0)
            action();
    }, null);

    internal static bool IsConnectionError(Exception error) => error is FormatException or SocketException or
        IOException or OperationCanceledException or AuthenticationException or UnauthorizedAccessException or
        ObjectDisposedException or System.Text.DecoderFallbackException;
}
