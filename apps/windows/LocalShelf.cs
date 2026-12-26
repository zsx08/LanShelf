using System.Buffers;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;

namespace LanShelf.Windows;

public sealed record ShelfFile(string Name, string Path, long Size, string Sha256)
{
    public string? Id { get; init; }
    public string Kind { get; init; } = "file";
    public string? Text { get; init; }
    public long Expires { get; init; }
    public long Created { get; init; }
    public string Origin { get; init; } = "";
    public bool Pinned { get; init; }
    public bool OverLimit { get; init; }
    public bool IsRemote { get; init; }
    public bool Available => Path.Length != 0;
    public string DisplayName => Pinned ? $"固定 · {Name}" : Name;
    public string TypeLabel => Kind switch
    {
        "image" => "图像",
        "link" => "链接",
        "text" => "文本",
        _ => "文件"
    };
    public string Details => !Available ? OverLimit ? "超过本机单文件或缓存上限，请调整设置" : "副本暂不可用" : Text ??
        $"{Size.ToString("N0", CultureInfo.CurrentCulture)} 字节 · {(IsRemote ? Origin[..Math.Min(8,Origin.Length)] : "本机")}" +
        (Created > 0 ? $" · {DateTimeOffset.FromUnixTimeMilliseconds(Created).LocalDateTime:MM-dd HH:mm}" : "") +
        $" · SHA-256 {Sha256}";
}

public sealed class LocalShelf(string root)
{
    public const long FileLimit = 100_000_000;
    public static readonly TimeSpan Retention = TimeSpan.FromHours(24);
    private const int BufferSize = 128 * 1024;
    private readonly string items = Path.Combine(root, "items");
    private readonly string work = Path.Combine(root, "incoming");
    private readonly string exports = Path.Combine(root, "exports");
    internal string NetworkDirectory => Path.Combine(root, "network");
    internal string SharedDirectory => Path.Combine(root, "shared");

    public async Task<ShelfFile[]> LoadAsync(CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(items);
        var files = new List<ShelfFile>();
        foreach (var dir in Directory.EnumerateDirectories(items))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var directory = new DirectoryInfo(dir);
            if ((directory.Attributes & FileAttributes.ReparsePoint) != 0 ||
                DateTime.UtcNow - directory.CreationTimeUtc >= Retention)
                continue;
            var metadata = Path.Combine(dir, "hash");
            if (!File.Exists(metadata))
                continue;
            var path = Directory.EnumerateFiles(Path.Combine(dir, "file")).SingleOrDefault();
            if (path is null)
                continue;
            await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            var hash = Convert.ToHexString(await SHA256.HashDataAsync(stream, cancellationToken));
            if (hash.Equals(await File.ReadAllTextAsync(metadata, cancellationToken), StringComparison.Ordinal))
                files.Add(new ShelfFile(Path.GetFileName(path), path, stream.Length, hash));
        }
        return files.OrderByDescending(file => File.GetCreationTimeUtc(file.Path)).ToArray();
    }

    public async Task<ShelfFile> ImportAsync(string source, CancellationToken cancellationToken)
    {
        var name = Path.GetFileName(source);
        await using var input = OpenRead(source);
        return await ImportStreamAsync(name, input, input.Length, null, cancellationToken);
    }

    public async Task<ShelfFile> ImportStreamAsync(string name, Stream input, long size, string? expectedHash,
        CancellationToken cancellationToken, Action<long>? progress = null, string? transferKey = null,
        Action<Action>? authorizePublish = null)
    {
        ValidateNetworkMetadata(name, size);
        var id = transferKey ?? Guid.NewGuid().ToString("N");
        var staging = Path.Combine(work, Guid.NewGuid().ToString("N"));
        var destination = Path.Combine(items, id);
        Directory.CreateDirectory(items);
        Directory.CreateDirectory(Path.Combine(staging, "file"));
        var file = Path.Combine(staging, "file", name);
        try
        {
            var info = await CopyAsync(input, file, size, cancellationToken, progress);
            if (expectedHash is not null && info.Sha256 != expectedHash)
                throw new IOException("收到的文件校验失败。");
            await File.WriteAllTextAsync(Path.Combine(staging, "hash"), info.Sha256, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            if (authorizePublish is null)
                Directory.Move(staging, destination);
            else
                authorizePublish(() => Directory.Move(staging, destination));
            return info with { Path = Path.Combine(destination, "file", name) };
        }
        finally
        {
            if (Directory.Exists(staging))
                Directory.Delete(staging, recursive: true);
        }
    }

    internal async Task<bool> AlreadyReceivedAsync(string transferKey, string name, long size, string hash,
        CancellationToken token)
    {
        ValidateNetworkMetadata(name, size);
        var directory = Path.Combine(items, transferKey);
        if (!Directory.Exists(directory))
            return false;
        var path = Path.Combine(directory, "file", name);
        if (DateTime.UtcNow - Directory.GetCreationTimeUtc(directory) >= Retention ||
            !File.Exists(path) ||
            await File.ReadAllTextAsync(Path.Combine(directory, "hash"), token) != hash)
            throw new IOException("同一传输编号的已接收条目不匹配或已过期。");
        await using var input = OpenRead(path);
        if (input.Length != size || Convert.ToHexString(await SHA256.HashDataAsync(input, token)) != hash)
            throw new IOException("原接收副本的校验失败。");
        return true;
    }

    internal static void ValidateNetworkMetadata(string name, long size)
    {
        if (size < 0 || size > FileLimit)
            throw new IOException("单文件上限为 100 MB。");
        ValidateName(name);
    }

    internal static void ValidateName(string name)
    {
        if (name.Length == 0 || name.Length > 240 || name != Path.GetFileName(name) ||
            name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || name.EndsWith('.') || name.EndsWith(' '))
            throw new IOException("文件名无效。");
        var stem = name.Split('.')[0].TrimEnd().ToUpperInvariant();
        if (stem is "CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$" ||
            stem.Length == 4 && (stem.StartsWith("COM") || stem.StartsWith("LPT")) &&
            "0123456789¹²³".Contains(stem[3]))
            throw new IOException("文件名为 Windows 保留名称。");
    }

    public async Task<string[]> ExportAsync(IEnumerable<ShelfFile> files, CancellationToken cancellationToken)
    {
        var directory = Path.Combine(exports, Guid.NewGuid().ToString("N"));
        var paths = new List<string>();
        try
        {
            foreach (var file in files)
            {
                var folder = Path.Combine(directory, paths.Count.ToString(CultureInfo.InvariantCulture));
                Directory.CreateDirectory(folder);
                var target = Path.Combine(folder, file.Name);
                await using var input = new FileStream(file.Path, FileMode.Open, FileAccess.Read,
                    FileShare.Read | FileShare.Delete, BufferSize, FileOptions.Asynchronous | FileOptions.SequentialScan);
                var exported = await CopyAsync(input, target, input.Length, cancellationToken,
                    maximum: file.Id is null ? FileLimit : ShelfRecord.MaximumFileSize);
                if (exported.Sha256 != file.Sha256 || exported.Size != file.Size)
                    throw new IOException("缓存校验失败，请重新导入。");
                paths.Add(target);
            }
            return paths.ToArray();
        }
        catch
        {
            if (Directory.Exists(directory))
                Directory.Delete(directory, recursive: true);
            throw;
        }
    }

    internal static FileStream OpenRead(string path) => new(path, FileMode.Open, FileAccess.Read, FileShare.Read,
        BufferSize, FileOptions.Asynchronous | FileOptions.SequentialScan);

    internal void CleanExports()
    {
        if (!Directory.Exists(exports))
            return;
        foreach (var path in Directory.EnumerateDirectories(exports))
        {
            var directory = new DirectoryInfo(path);
            if (!Guid.TryParseExact(directory.Name, "N", out _) ||
                (directory.Attributes & FileAttributes.ReparsePoint) != 0 ||
                DateTime.UtcNow - directory.CreationTimeUtc < Retention)
                continue;
            try { directory.Delete(recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    private static async Task<ShelfFile> CopyAsync(Stream input, string target, long size,
        CancellationToken cancellationToken, Action<long>? progress = null, long maximum = FileLimit)
    {
        if (size > maximum)
            throw new IOException("单文件上限为 100 MB。");
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        await using var output = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None,
            BufferSize, FileOptions.Asynchronous | FileOptions.SequentialScan);
        var buffer = ArrayPool<byte>.Shared.Rent(BufferSize);
        long total = 0;
        try
        {
            while (total < size)
            {
                var count = await input.ReadAsync(buffer.AsMemory(0, (int)Math.Min(size - total, BufferSize)),
                    cancellationToken);
                if (count == 0)
                    throw new EndOfStreamException("文件未完整接收。");
                total += count;
                await output.WriteAsync(buffer.AsMemory(0, count), cancellationToken);
                hash.AppendData(buffer, 0, count);
                progress?.Invoke(total);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
        }
        return new ShelfFile(Path.GetFileName(target), target, total, Convert.ToHexString(hash.GetHashAndReset()));
    }
}
