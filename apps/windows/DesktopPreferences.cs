using System.IO;
using System.Text.Json;

namespace LanShelf.Windows;

internal enum ShelfMode { Island, Top, Left, Right, Tray }
internal enum ShelfTheme { Dark, Light, System }
internal enum DropAction { Keep, HideHere, DeleteShared }

internal sealed record DesktopOptions
{
    public ShelfMode Mode { get; init; } = ShelfMode.Island;
    public ShelfTheme Theme { get; init; } = ShelfTheme.Dark;
    public DropAction AfterDrop { get; init; } = DropAction.Keep;
    public string Monitor { get; init; } = "";
    public int Opacity { get; init; } = 100;
    public bool English { get; init; }
    public bool Notify { get; init; } = true;
    public bool AutoHide { get; init; } = true;
    public bool ExpandOnReceive { get; init; } = true;
    public bool AvoidFullscreen { get; init; } = true;
    public bool Pinned { get; init; }
    public bool LockTray { get; init; }
    public bool StartAtSignIn { get; init; } = true;
    public int ExpandDelay { get; init; } = 120;
    public int HideDelay { get; init; } = 700;
    public int TrayWidth { get; init; } = 420;
    public int TrayHeight { get; init; } = 400;
    public double TrayX { get; init; } = 1;
    public double TrayY { get; init; } = 1;
    public bool Hotkeys { get; init; } = true;
    public string[] HiddenLegacy { get; init; } = [];

    internal DesktopOptions Normalize() => this with
    {
        Mode = Enum.IsDefined(Mode) ? Mode : ShelfMode.Island,
        Theme = Enum.IsDefined(Theme) ? Theme : ShelfTheme.Dark,
        AfterDrop = Enum.IsDefined(AfterDrop) ? AfterDrop : DropAction.Keep,
        Monitor = Monitor ?? "",
        Opacity = Math.Clamp(Opacity, 25, 100),
        ExpandDelay = Math.Clamp(ExpandDelay, 0, 3000),
        HideDelay = Math.Clamp(HideDelay, 100, 10000),
        TrayWidth = Math.Clamp(TrayWidth, 320, 1080),
        TrayHeight = Math.Clamp(TrayHeight, 220, 900),
        TrayX = double.IsFinite(TrayX) ? Math.Clamp(TrayX, 0, 1) : 1,
        TrayY = double.IsFinite(TrayY) ? Math.Clamp(TrayY, 0, 1) : 1,
        HiddenLegacy = (HiddenLegacy ?? []).Where(path => !string.IsNullOrEmpty(path)).Take(4096).ToArray()
    };
}

internal sealed class DesktopPreferences
{
    private readonly string path;
    internal DesktopOptions Value { get; private set; }
    internal DesktopPreferences(string root)
    {
        path = Path.Combine(root, "desktop.json");
        try
        {
            if (new FileInfo(path) is { Exists: true, Length: <= 4_000_000 })
                Value = (JsonSerializer.Deserialize<DesktopOptions>(File.ReadAllText(path)) ?? new()).Normalize();
            else
                Value = new();
        }
        catch (JsonException)
        {
            Value = new();
        }
    }

    internal void Save(DesktopOptions value)
    {
        value = value.Normalize();
        var temp = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllText(temp, JsonSerializer.Serialize(value));
            File.Move(temp, path, overwrite: true);
            Value = value;
        }
        finally
        {
            File.Delete(temp);
        }
    }
}
