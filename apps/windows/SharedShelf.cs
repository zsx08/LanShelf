using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace LanShelf.Windows;

internal sealed class SharedShelf
{
    internal const int PageSize = 64;
    internal const int MaxRows = 4096;
    private const long ClockGrace = 5 * 60_000;
    private const long DiskReserve = 64_000_000;
    private readonly object gate;
    private readonly string database;
    private readonly string blobs;
    private readonly string staging;
    private readonly X509Certificate2 identity;
    private readonly PeerTrust trust;
    private readonly string own;
    private readonly Func<long> clock;
    private readonly ShelfSettings settings;
    private volatile bool syncPaused;
    internal bool SyncPaused { get => syncPaused; set => syncPaused = value; }

    internal SharedShelf(string root, X509Certificate2 identity, PeerTrust trust, Func<long>? clock = null,
        long capacity = 2_000_000_000)
    {
        this.identity = identity;
        this.trust = trust;
        gate = trust.SyncRoot;
        this.clock = clock ?? (() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        own = identity.GetCertHashString(HashAlgorithmName.SHA256);
        database = Path.Combine(root, "shared.sqlite3");
        Directory.CreateDirectory(root);
        settings = new ShelfSettings(root, capacity);
        var cache = CacheLocation.Open(root,own,settings);
        blobs = Path.Combine(cache, "blobs");
        staging = Path.Combine(cache, "stage");
        Directory.CreateDirectory(blobs);
        Directory.CreateDirectory(staging);
        using var db = new ShelfDatabase(database);
        foreach (var path in Directory.EnumerateFiles(staging, "*.part"))
            File.Delete(path);
        Clean(db);
    }

    internal event Action? Changed;
    internal event Action? LocalChanged;
    internal ShelfSettings Settings => settings;
    internal record Page(string Cursor, (string Record, bool Available)[] Records);
    private record Row(string Id, string Record, string Hash, long Size, int State);
    private record Staged(string Path, long Size, string Hash);

    internal async Task<ShelfFile> ImportAsync(string path, CancellationToken token)
    {
        var name = Path.GetFileName(path);
        await using var input = LocalShelf.OpenRead(path);
        var ext = Path.GetExtension(name).ToLowerInvariant();
        var mime = ext switch
        {
            ".jpg" or ".jpeg" => "image/jpeg",
            ".png" => "image/png",
            ".webp" => "image/webp",
            ".gif" => "image/gif",
            ".pdf" => "application/pdf",
            _ => "application/octet-stream"
        };
        return await AddAsync(input, input.Length, name, mime.StartsWith("image/") ? "image" : "file", mime, token);
    }

    internal Task<ShelfFile> ImportTextAsync(string text, CancellationToken token)
    {
        var link = !text.Trim().Any(char.IsWhiteSpace) && Uri.TryCreate(text.Trim(), UriKind.Absolute, out var uri)
            && uri.Scheme is "http" or "https" && uri.Host.Length > 0;
        var bytes = ShelfRecord.Utf8.GetBytes(text);
        if (bytes.Length > 256 * 1024)
            throw new IOException("文本上限为 256 KB。");
        return AddTextAsync();

        async Task<ShelfFile> AddTextAsync()
        {
            using var input = new MemoryStream(bytes);
            return await AddAsync(input, bytes.Length, link ? "链接" : "文本", link ? "link" : "text",
                link ? "text/uri-list" : "text/plain", token);
        }
    }

    private async Task<ShelfFile> AddAsync(Stream stream, long size, string name, string kind,
        string mime, CancellationToken token)
    {
        LocalShelf.ValidateName(name);
        var staged = await StageAsync(stream, size, token);
        try
        {
            var audience = trust.List().Where(device => !device.Paused).Select(device => device.Fingerprint).Append(own).Distinct().ToArray();
            var now = clock();
            var data = new ShelfRecord.Metadata(Guid.NewGuid().ToString("N").ToUpperInvariant(), own, audience,
                kind, name, mime, size, staged.Hash, now, settings.Value.RetentionMinutes == 0 ? 253402300799999L : now + (long)settings.Value.RetentionMinutes * 60_000);
            var item = ShelfRecord.Read(ShelfRecord.Create(data, identity).Encode());
            lock (gate)
            {
                using var db = new ShelfDatabase(database);
                Put(db, item, staged);
            }
            Changed?.Invoke();
            LocalChanged?.Invoke();
            return Display(item, true);
        }
        finally
        {
            File.Delete(staged.Path);
        }
    }

    internal ShelfFile[] List()
    {
        lock (gate)
        {
            using var db = new ShelfDatabase(database);
            return db.Query("""
                SELECT s.id,s.record,s.hash,s.size,s.state,COALESCE(f.pinned,0)
                FROM shelf s LEFT JOIN shelf_flags f ON s.id=f.id
                WHERE s.state NOT IN (3,4) AND s.expires > ? AND COALESCE(f.hidden,0)=0
                ORDER BY s.created DESC,s.id
                """, N(clock())).Select(values =>
                {
                    var row = ParseRow(values);
                    return Display(ShelfRecord.Read(row.Record), row.State == 1 && HasBlob(row.Hash, row.Size))
                        with { Pinned = values[5] == "1" };
                }).ToArray();
        }
    }

    private ShelfFile Display(ShelfRecord.Checked item, bool available)
    {
        string? text = null;
        if (available && item.Data.Kind is ("text" or "link"))
        {
            using var reader = new StreamReader(Blob(item.Data.Hash), ShelfRecord.Utf8, detectEncodingFromByteOrderMarks: false);
            var prefix = new char[241];
            var count = reader.ReadBlock(prefix, 0, prefix.Length);
            text = count <= 240 ? new string(prefix, 0, count) : new string(prefix, 0, char.IsHighSurrogate(prefix[239]) ? 239 : 240) + "…";
        }
        return new ShelfFile(item.Data.Name, available ? Blob(item.Data.Hash) : "", item.Data.Size, item.Data.Hash)
        {
            OverLimit = item.Data.Size > Math.Min(settings.Value.FileLimit,settings.Value.Capacity),
            Created = item.Data.Created, Expires = item.Data.Expires, Origin = item.Data.Origin,
            Id = item.Id, Kind = item.Data.Kind, Text = text, IsRemote = item.Data.Origin != own
        };
    }

    internal void TogglePin(string id)
    {
        lock (gate)
        {
            using var db = new ShelfDatabase(database);
            if (Get(db, id) is not { State: 1 })
                return;
            db.Run("INSERT OR IGNORE INTO shelf_flags(id) VALUES(?)", id);
            db.Run("UPDATE shelf_flags SET pinned = 1-pinned WHERE id=?", id);
        }
        Changed?.Invoke();
    }

    internal void HideLocal(string id)
    {
        lock (gate)
        {
            using var db = new ShelfDatabase(database);
            if (Get(db, id) is not { State: 1 })
                return;
            db.Run("INSERT OR IGNORE INTO shelf_flags(id) VALUES(?)", id);
            db.Run("UPDATE shelf_flags SET hidden=1 WHERE id=?", id);
        }
        Changed?.Invoke();
    }

    internal void LocalCopy(string id, bool restore)
    {
        lock (gate)
        {
            using var db = new ShelfDatabase(database);
            var row = Get(db,id);
            if (row is null) return;
            if (restore)
                db.Run("UPDATE shelf SET state=0 WHERE id=? AND state=2",id);
            else if (row.State == 1 && db.Query("SELECT 1 FROM shelf_flags WHERE id=? AND pinned=1",id).Count == 0)
            {
                db.Run("UPDATE shelf SET state=2 WHERE id=?",id);
                RemoveUnused(db,row.Hash);
            }
        }
        Changed?.Invoke();
    }

    internal void RestoreHidden()
    {
        lock (gate)
        {
            using var db = new ShelfDatabase(database);
            db.Run("UPDATE shelf_flags SET hidden=0 WHERE hidden=1");
        }
        Changed?.Invoke();
    }

    internal string ReadText(string id)
    {
        lock (gate)
        {
            using var db = new ShelfDatabase(database);
            var row = Get(db, id);
            if (row is not { State: 1 } || !HasBlob(row.Hash, row.Size))
                throw new IOException("文本副本暂不可用。");
            var item = ShelfRecord.Read(row.Record);
            if (item.Data.Kind is not ("text" or "link") || item.Data.Expires <= clock())
                throw new IOException("文本副本暂不可用。");
            var bytes = File.ReadAllBytes(Blob(row.Hash));
            if (Convert.ToHexString(SHA256.HashData(bytes)) != row.Hash)
                throw new IOException("文本副本校验失败。");
            return ShelfRecord.Utf8.GetString(bytes);
        }
    }

    internal void Delete(string id)
    {
        lock (gate)
        {
            using var db = new ShelfDatabase(database);
            var row = Get(db, id);
            if (row is null || row.State == 3)
                return;
            var item = ShelfRecord.Read(row.Record);
            var deleted = item.Record.Remove(id, identity);
            db.Run("UPDATE shelf SET state=3,record=? WHERE id=?", deleted.Encode(), id);
            RemoveUnused(db, row.Hash);
        }
        Changed?.Invoke();
        LocalChanged?.Invoke();
    }

    internal void Maintain()
    {
        bool expired;
        lock (gate)
        {
            using var db = new ShelfDatabase(database);
            expired = Clean(db);
            expired |= MakeRoom(db, 0);
        }
        if (expired)
            Changed?.Invoke();
    }

    internal Page Catalog(string pin, string after)
    {
        RequireTrusted(pin);
        lock (gate)
        {
            if (SyncPaused)
                return new Page("", []);
            using var db = new ShelfDatabase(database);
            var rows = db.Query("SELECT id,record,hash,size,state FROM shelf WHERE id > ? AND state != 4 AND expires > ? ORDER BY id LIMIT 64",
                after, N(clock())).Select(ParseRow).ToArray();
            var visible = rows.Where(row => MayShare(ShelfRecord.Read(row.Record), pin))
                .Select(row => (row.Record, row.State == 1 && HasBlob(row.Hash, row.Size))).ToArray();
            return new Page(rows.Length == PageSize ? rows[^1].Id : "", visible);
        }
    }

    internal FileStream? OpenReplica(string id, string recipient)
    {
        RequireTrusted(recipient);
        lock (gate)
        {
            if (SyncPaused)
                return null;
            using var db = new ShelfDatabase(database);
            var row = Get(db, id);
            if (row is not { State: 1 } || !MayShare(ShelfRecord.Read(row.Record), recipient))
                return null;
            var path = Blob(row.Hash);
            return HasBlob(row.Hash, row.Size) ? new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete,
                128 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan) : null;
        }
    }

    internal void RequireTrusted(string pin)
    {
        if (!trust.IsTrusted(pin))
            throw new System.Security.Authentication.AuthenticationException("设备的信任已移除。");
    }

    internal bool Accept(ShelfRecord.Checked item, string relay, bool available)
    {
        if (SyncPaused || !MayShare(item, relay))
            return false;
        bool changed = false;
        bool missing = false;
        trust.CommitTrusted(relay, () =>
        {
            lock (gate)
            {
                using var db = new ShelfDatabase(database);
                var prior = Get(db, item.Id);
                if (SyncPaused || prior?.State is 3 or 4 || !MayShare(item, relay))
                    return;
                if (item.Record.Deleted)
                {
                    Insert(db, item, 3);
                    RemoveUnused(db, item.Data.Hash);
                    changed = true;
                    return;
                }
                if (prior is null || (prior.State == 1 && !HasBlob(prior.Hash, prior.Size)))
                {
                    var state = HasBlob(item.Data.Hash, item.Data.Size) ? 1 : 0;
                    Insert(db, item, state);
                    changed = true;
                    missing = state == 0 && available;
                }
                else
                    missing = prior.State == 0 && available;
            }
        });
        if (changed)
            Changed?.Invoke();
        return missing && item.Data.Size <= Math.Min(settings.Value.FileLimit, settings.Value.Capacity);
    }

    internal async Task ReceiveAsync(ShelfRecord.Checked item, string relay, Stream input, CancellationToken token,
        IProgress<TransferProgress>? progress = null)
    {
        var staged = await StageAsync(input, item.Data.Size, token, progress);
        try
        {
            if (staged.Hash != item.Data.Hash)
                throw new IOException("同步副本的 SHA-256 校验失败。");
            if (item.Data.Kind is "text" or "link")
            {
                try { ShelfRecord.Utf8.GetCharCount(File.ReadAllBytes(staged.Path)); }
                catch (DecoderFallbackException error) { throw new IOException("同步文本编码无效。", error); }
            }
            token.ThrowIfCancellationRequested();
            trust.CommitTrusted(relay, () =>
            {
                lock (gate)
                {
                    using var db = new ShelfDatabase(database);
                    if (!SyncPaused && MayShare(item, relay) && Get(db, item.Id) is { State: 0 })
                        Put(db, item, staged);
                }
            });
            Changed?.Invoke();
        }
        finally
        {
            File.Delete(staged.Path);
        }
    }

    private bool MayShare(ShelfRecord.Checked item, string peer)
    {
        var now = clock();
        return item.Data.Expires > now && item.Data.Created <= now + ClockGrace &&
            item.Data.Audience.Contains(own) && item.Data.Audience.Contains(peer) &&
            (item.Data.Origin == own || trust.IsTrusted(item.Data.Origin));
    }

    private void Put(ShelfDatabase db, ShelfRecord.Checked item, Staged staged)
    {
        Clean(db, removeOrphans: false);
        var path = Blob(item.Data.Hash);
        if (!HasBlob(item.Data.Hash, staged.Size))
            MakeRoom(db, staged.Size);
        // A verified import also repairs same-length corruption in an existing blob.
        File.Move(staged.Path, path, overwrite: true);
        Insert(db, item, 1);
    }

    private bool MakeRoom(ShelfDatabase db, long size)
    {
        var used = long.Parse(db.Query("SELECT COALESCE(SUM(size),0) FROM (SELECT MAX(size) AS size FROM shelf WHERE state=1 GROUP BY hash)")[0][0], CultureInfo.InvariantCulture);
        var capacity = settings.Value.Capacity;
        if (size > capacity)
            throw new IOException("本地共享缓存空间不足。");
        if (used + size <= capacity)
            return false;
        var candidates = db.Query("""
            SELECT s.hash,MAX(s.size) FROM shelf s
            LEFT JOIN shelf_flags f ON s.id=f.id WHERE s.state=1
            GROUP BY s.hash HAVING MAX(COALESCE(f.pinned,0))=0
            ORDER BY MAX(s.created),s.hash
            """);
        if (size > 0 && used + size - candidates.Sum(row => long.Parse(row[1], CultureInfo.InvariantCulture)) > capacity)
            throw new IOException("固定副本占用过多空间，请取消固定或提高缓存容量。");
        foreach (var row in candidates)
        {
            if (used + size <= capacity)
                break;
            db.Run("UPDATE shelf SET state=2 WHERE hash=? AND state=1", row[0]);
            RemoveUnused(db, row[0]);
            used -= long.Parse(row[1], CultureInfo.InvariantCulture);
        }
        return candidates.Count > 0;
    }

    private bool Clean(ShelfDatabase db, bool removeOrphans = true)
    {
        var now = N(clock());
        var expired = db.Query("SELECT DISTINCT hash FROM shelf WHERE expires <= ? AND state NOT IN (3,4)", now);
        db.Run("UPDATE shelf SET state=4 WHERE expires <= ? AND state NOT IN (3,4)", now);
        db.Run("DELETE FROM shelf WHERE expires <= ?", N(clock() - ClockGrace));
        db.Run("DELETE FROM shelf_flags WHERE id NOT IN (SELECT id FROM shelf)");
        foreach (var row in expired)
            RemoveUnused(db, row[0]);
        if (removeOrphans)
            foreach (var blob in Directory.EnumerateFiles(blobs))
                if (ShelfRecord.IsHex(Path.GetFileName(blob), 64))
                    RemoveUnused(db, Path.GetFileName(blob));
        return expired.Count > 0;
    }

    private void RemoveUnused(ShelfDatabase db, string hash)
    {
        if (db.Query("SELECT 1 FROM shelf WHERE hash=? AND state=1 LIMIT 1", hash).Count == 0)
            File.Delete(Blob(hash));
    }

    private static void Insert(ShelfDatabase db, ShelfRecord.Checked item, int state)
    {
        if (Get(db, item.Id) is null &&
            int.Parse(db.Query("SELECT COUNT(*) FROM shelf")[0][0], CultureInfo.InvariantCulture) >= MaxRows)
            throw new IOException("本地共享中转栏条目已达上限。");
        db.Run("INSERT OR REPLACE INTO shelf(id,record,hash,size,created,expires,state) VALUES(?,?,?,?,?,?,?)",
            item.Id, item.Record.Encode(), item.Data.Hash, N(item.Data.Size), N(item.Data.Created), N(item.Data.Expires), N(state));
    }

    private static Row? Get(ShelfDatabase db, string id) => db.Query(
        "SELECT id,record,hash,size,state FROM shelf WHERE id=?", id).Select(ParseRow).SingleOrDefault();

    private static Row ParseRow(string[] row) => new(row[0], row[1], row[2],
        long.Parse(row[3], CultureInfo.InvariantCulture), int.Parse(row[4], CultureInfo.InvariantCulture));

    private string Blob(string hash) => Path.Combine(blobs, hash);
    private bool HasBlob(string hash, long size)
    {
        var file = new FileInfo(Blob(hash));
        return file.Exists && (file.Attributes & FileAttributes.ReparsePoint) == 0 && file.Length == size;
    }
    private static string N(long n) => n.ToString(CultureInfo.InvariantCulture);

    private async Task<Staged> StageAsync(Stream input, long size, CancellationToken token,
        IProgress<TransferProgress>? progress = null)
    {
        var settings = this.settings.Value;
        if (size < 0 || size > settings.FileLimit)
            throw new IOException($"文件超过本机上限（{settings.FileLimit:N0} 字节）。");
        if (size > settings.Capacity || new DriveInfo(Path.GetPathRoot(staging)!).AvailableFreeSpace < size + DiskReserve)
            throw new IOException("本地缓存或磁盘空间不足。");
        var path = Path.Combine(staging, Guid.NewGuid().ToString("N") + ".part");
        try
        {
            await using var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                128 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var started = System.Diagnostics.Stopwatch.StartNew();
            var buffer = new byte[128 * 1024];
            long received = 0;
            while (received < size)
            {
                var count = await input.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, size - received)), token);
                if (count == 0)
                    throw new EndOfStreamException("同步副本未完整接收。");
                await output.WriteAsync(buffer.AsMemory(0, count), token);
                hash.AppendData(buffer, 0, count);
                received += count;
                progress?.Report(new TransferProgress(received, size, started.Elapsed));
            }
            await output.FlushAsync(token);
            output.Flush(flushToDisk: true);
            return new Staged(path, size, Convert.ToHexString(hash.GetHashAndReset()));
        }
        catch
        {
            File.Delete(path);
            throw;
        }
    }
}
