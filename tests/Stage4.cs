using System.Drawing;
using System.IO;
using LanShelf.Windows;

internal static class Stage4
{
    internal static void DesktopFixture(bool fullscreen)
    {
        var app = new System.Windows.Application();
        var window = new System.Windows.Window
        {
            Title = fullscreen ? "LanShelf 全屏验收" : "LanShelf 普通窗口验收",
            WindowStyle = fullscreen ? System.Windows.WindowStyle.None : System.Windows.WindowStyle.SingleBorderWindow,
            ResizeMode = System.Windows.ResizeMode.NoResize,
            Topmost = true,
            Left = fullscreen ? 0 : 30,
            Top = fullscreen ? 0 : 80,
            Width = fullscreen ? System.Windows.SystemParameters.PrimaryScreenWidth : 540,
            Height = fullscreen ? System.Windows.SystemParameters.PrimaryScreenHeight : 260,
            Background = System.Windows.Media.Brushes.MidnightBlue,
            Content = new System.Windows.Controls.TextBlock
            {
                Text = fullscreen ? "LanShelf 全屏验收   Esc 退出" : "LanShelf 普通窗口验收   Esc 退出",
                Foreground = System.Windows.Media.Brushes.White,
                FontSize = 30,
                HorizontalAlignment = System.Windows.HorizontalAlignment.Center,
                VerticalAlignment = System.Windows.VerticalAlignment.Center
            }
        };
        var limit = new System.Windows.Threading.DispatcherTimer
            { Interval = TimeSpan.FromSeconds(fullscreen ? 10 : 28) };
        limit.Tick += (_, _) => window.Close();
        window.Loaded += (_, _) => limit.Start();
        window.KeyDown += (_, input) =>
        {
            if (input.Key == System.Windows.Input.Key.Escape)
                window.Close();
        };
        app.Run(window);
    }

    internal static async Task RunAsync(string root, string source, CancellationToken token)
    {
        Directory.CreateDirectory(root);
        CheckLayout(root);
        using var peer = new ValidationPeer();
        var local = new LocalShelf(root);
        var trust = new PeerTrust(local.NetworkDirectory);
        var shelf = peer.OpenSharedShelf(local, trust, capacity: 650_000);
        var original = await shelf.ImportAsync(source, token);
        var cache=Directory.CreateDirectory(Path.Combine(root,"new-store")).FullName;
        shelf.Settings.Save(shelf.Settings.Value with { CacheHome=cache });
        shelf=peer.OpenSharedShelf(local,trust);
        var moved=shelf.List().Single();
        Require(moved.Path.StartsWith(cache,StringComparison.Ordinal) && File.Exists(original.Path)
            && File.ReadAllBytes(moved.Path).SequenceEqual(File.ReadAllBytes(source)), "cache migration lost data");
        shelf.Settings.Save(shelf.Settings.Value with { CacheHome="" });
        shelf=peer.OpenSharedShelf(local,trust);
        Require(shelf.List().Single().Path==original.Path,"cache return failed");
        Console.WriteLine("PASS: verified cache relocation, backup and return to default");
        var same = await shelf.ImportAsync(source, token);
        shelf.TogglePin(original.Id!);
        Require(shelf.List().Single(file => file.Id == original.Id).Pinned && original.Path == same.Path,
            "pin is not reflected in the local view");
        shelf.LocalCopy(original.Id!,false);
        Require(shelf.List().Single(item=>item.Id==original.Id).Available,"local clear removed a pinned file");
        shelf.HideLocal(same.Id!);
        shelf = peer.OpenSharedShelf(local, trust, capacity: 650_000);
        Require(shelf.List().All(file => file.Id != same.Id) && File.Exists(original.Path), "local hide did not survive reopening");
        shelf.RestoreHidden();
        Require(shelf.List().Single(file => file.Id == same.Id).Available, "local hide lost the cached bytes");
        var other = Path.Combine(root, "another.bin");
        await File.WriteAllBytesAsync(other, new byte[390_001], token);
        try
        {
            await shelf.ImportAsync(other, token);
            throw new InvalidOperationException("quota unexpectedly evicted a pinned blob");
        }
        catch (IOException)
        {
            Require(File.Exists(original.Path), "quota failure removed protected bytes");
        }
        shelf.TogglePin(original.Id!);
        await shelf.ImportAsync(other, token);
        Require(!shelf.List().Single(file => file.Id == original.Id).Available,
            "quota did not evict an unpinned blob");
        Console.WriteLine("PASS: Windows layout at different DPI scales and monitor origins; settings round-trip, persistent local hide and pinned-cache quota");
    }

    private static void CheckLayout(string root)
    {
        var preferences = new DesktopPreferences(root);
        var defaults = preferences.Value;
        Require(defaults is { Mode: ShelfMode.Island, Theme: ShelfTheme.Dark, Opacity: 100, AutoHide: true,
            AfterDrop: DropAction.Keep, ExpandOnReceive: true, StartAtSignIn: true }, "initial Windows defaults changed");
        var work = new Rectangle(-1440, 120, 1440, 850);
        var layouts = Enum.GetValues<ShelfMode>().Select(mode =>
        {
            var layout = defaults with { Mode = mode, TrayX = 0.37, TrayY = 0.61 };
            foreach (var dpi in new[] { 1, 1.25, 1.5, 2.0 })
            {
                var tucked = DesktopLayout.Place(layout, work, dpi, false);
                var open = DesktopLayout.Place(layout, work, dpi, true);
                Require(work.Contains(open) && work.Contains(tucked), "shelf exceeded target work area");
                if (mode != ShelfMode.Tray)
                    Require(tucked.Width < open.Width && tucked.Height < open.Height, "compact shell did not shrink");
            }
            return DesktopLayout.Place(layout, work, 1.25, false);
        }).ToArray();
        Require(layouts.Distinct().Count() == layouts.Length, "different modes yielded the same compact placement");
        Require(DesktopLayout.Place(defaults with { Mode = ShelfMode.Left }, work, 1.5, true).Left ==
            DesktopLayout.Place(defaults with { Mode = ShelfMode.Left }, work, 1.5, false).Left, "left edge changed");
        Require(DesktopLayout.Place(defaults with { Mode = ShelfMode.Right }, work, 1.5, true).Right ==
            DesktopLayout.Place(defaults with { Mode = ShelfMode.Right }, work, 1.5, false).Right, "right edge changed");
        var bounds = new Rectangle(-1440, 120, 1440, 900);
        Require(DesktopLayout.FillsDisplay(bounds, bounds) && !DesktopLayout.FillsDisplay(work, bounds),
            "full-screen detection confused work area and full display");
        preferences.Save(defaults with { Theme = ShelfTheme.Light, Mode = ShelfMode.Right, Opacity = 83, Monitor = "secondary" });
        Require(new DesktopPreferences(root).Value is { Theme: ShelfTheme.Light, Mode: ShelfMode.Right, Opacity: 83,
            Monitor: "secondary" }, "display settings could not be read after reopening");
    }

    private static void Require(bool expression, string error)
    {
        if (!expression)
            throw new InvalidOperationException(error);
    }
}
