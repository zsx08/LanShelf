using System.IO;
using System.Net;
using System.Security.Authentication;
using System.Text.Json;

namespace LanShelf.Windows;

public sealed record TrustedPeer(string Fingerprint, string Address)
{
    public string Name { get; init; } = "";
    public string Platform { get; init; } = "";
    public bool Paused { get; init; }
    public DateTimeOffset? LastSeen { get; init; }
    public string Label => $"{(string.IsNullOrEmpty(Name) ? Address : Name)} · {Fingerprint[..12]}{(Paused ? " · 已暂停" : "")}";
}

public sealed class PeerTrust
{
    private readonly object gate = new();
    internal object SyncRoot => gate;
    private readonly string path;
    private Dictionary<string, TrustedPeer> known;
    private (string Pin, long Deadline)? pending;

    public PeerTrust(string directory)
    {
        Directory.CreateDirectory(directory);
        path = Path.Combine(directory, "trusted-peers.json");
        known = File.Exists(path) ? Load(path) : new(StringComparer.Ordinal);
    }

    public TrustedPeer[] List()
    {
        lock (gate)
            return known.Values.OrderBy(device => device.Address).ToArray();
    }

    public void Arm(string fingerprint)
    {
        lock (gate)
            pending = (fingerprint, Environment.TickCount64 + 120_000);
    }

    internal bool Pending(string fingerprint)
    {
        lock (gate) return IsPending(fingerprint);
    }

    public bool MayAuthenticate(string fingerprint)
    {
        lock (gate)
            return known.TryGetValue(fingerprint, out var device) ? !device.Paused : IsPending(fingerprint);
    }

    public bool IsTrusted(string fingerprint)
    {
        lock (gate)
            return known.TryGetValue(fingerprint, out var device) && !device.Paused;
    }

    public void ClearPending()
    {
        lock (gate)
            pending = null;
    }

    internal void CommitTrusted(string fingerprint, Action publish)
    {
        lock (gate)
        {
            if (!IsTrusted(fingerprint))
                throw new AuthenticationException("设备的信任已移除。");
            publish();
        }
    }

    public void Confirm(string fingerprint, IPAddress address)
    {
        lock (gate)
        {
            if (!MayAuthenticate(fingerprint))
                throw new AuthenticationException("这台设备没有待确认的配对授权。");
            SaveAddress(fingerprint, address);
            if (IsPending(fingerprint))
                pending = null;
        }
    }

    public void Observe(string fingerprint, IPAddress address, string? platform = null)
    {
        lock (gate)
        {
            if (IsTrusted(fingerprint))
                SaveAddress(fingerprint, address, platform);
        }
    }

    internal void Update(string fingerprint, string? name = null, bool? paused = null)
    {
        lock (gate)
        {
            if (!known.TryGetValue(fingerprint, out var prior))
                return;
            if (name is not null && (name.Length > 64 || name.Any(char.IsControl)))
                throw new IOException("设备显示名称最多 64 个字符。");
            var device = prior with { Name = name?.Trim() ?? prior.Name, Paused = paused ?? prior.Paused };
            var update = new Dictionary<string, TrustedPeer>(known) { [fingerprint] = device };
            Persist(update);
        }
    }

    public void Revoke(string fingerprint)
    {
        lock (gate)
        {
            if (pending?.Pin == fingerprint)
                pending = null;
            if (!known.ContainsKey(fingerprint))
                return;
            var update = new Dictionary<string, TrustedPeer>(known);
            update.Remove(fingerprint);
            Persist(update);
        }
    }

    private bool IsPending(string fingerprint) =>
        pending is { } approval && approval.Pin == fingerprint && Environment.TickCount64 < approval.Deadline;

    private void SaveAddress(string fingerprint, IPAddress address, string? platform = null)
    {
        var host = address.ToString();
        known.TryGetValue(fingerprint, out var previous);
        var now = DateTimeOffset.UtcNow;
        var kind = platform ?? previous?.Platform ?? "";
        if (previous?.Address == host && previous.Platform == kind && previous.LastSeen is { } seen &&
            now >= seen && now - seen < TimeSpan.FromMinutes(1))
            return;
        if (!known.ContainsKey(fingerprint) && known.Count >= 128)
            throw new IOException("可信设备已达上限。");
        var device = (previous ?? new TrustedPeer(fingerprint, host)) with { Address = host, Platform = kind, LastSeen = now };
        var update = new Dictionary<string, TrustedPeer>(known) { [fingerprint] = device };
        Persist(update);
    }

    private void Persist(Dictionary<string, TrustedPeer> update)
    {
        var temporary = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllText(temporary, JsonSerializer.Serialize(update.Values));
            File.Move(temporary, path, overwrite: true);
            known = update;
        }
        finally
        {
            File.Delete(temporary);
        }
    }

    private static Dictionary<string, TrustedPeer> Load(string path)
    {
        using var input = File.OpenRead(path);
        if (input.Length > 64 * 1024)
            throw new IOException("可信设备文件过大。");
        var devices = JsonSerializer.Deserialize<TrustedPeer[]>(input) ??
            throw new IOException("无法读取可信设备文件。");
        try
        {
            return devices.ToDictionary(device => Convert.ToHexString(ValidationPeer.ParseFingerprint(device.Fingerprint)),
                device => device, StringComparer.Ordinal);
        }
        catch (Exception error) when (error is ArgumentException or FormatException)
        {
            throw new IOException("可信设备文件包含无效记录。", error);
        }
    }
}
