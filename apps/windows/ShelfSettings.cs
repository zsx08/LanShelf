using System.IO;
using System.Text.Json;

namespace LanShelf.Windows;

internal sealed class ShelfSettings
{
    internal sealed record Options(int RetentionMinutes, long FileLimit, long Capacity, bool CatchUp, int Port = 48234,
        string Name = "Windows", string Adapter = "", bool Retry = true, bool Reconnect = true, int Parallel = 1,
        string CacheHome = "", int LogLevel = 1, bool AutoReceive = true);
    internal string? Warning { get; set; }
    private readonly string path;
    private volatile Options value;
    internal Options Value => value;

    internal ShelfSettings(string directory, long capacity)
    {
        path = Path.Combine(directory, "settings.json");
        value = File.Exists(path)
            ? Validate(JsonSerializer.Deserialize<Options>(File.ReadAllText(path)) ?? throw new IOException("设置为空。"))
            : new Options(1440, LocalShelf.FileLimit, capacity, true);
    }

    internal void Save(Options options)
    {
        var next = Validate(options);
        var temp = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllText(temp, JsonSerializer.Serialize(next));
            File.Move(temp, path, overwrite: true);
            value = next;
        }
        finally
        {
            File.Delete(temp);
        }
    }

    private static Options Validate(Options options)
    {
        if (options.LogLevel is < 0 or > 2 || options.Parallel is < 1 or > 4 || options.Port is < 1024 or > 65535 || options.RetentionMinutes is < 0 or > 43200 || options.FileLimit is < 1 or > ShelfRecord.MaximumFileSize
            || options.Capacity is < 1 or > 32_000_000_000)
            throw new IOException("请输入 0–43200 分钟、1–1000 MB 单文件上限及 1–32000 MB 缓存上限。");
        return options;
    }
}
