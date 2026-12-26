using System.Drawing;
using System.Runtime.InteropServices;
using Forms = System.Windows.Forms;

namespace LanShelf.Windows;

internal sealed class DesktopTray : IDisposable
{
    private readonly Forms.NotifyIcon icon;
    private readonly Icon glyph;
    private readonly Forms.ToolStripMenuItem pause;
    private readonly Forms.ContextMenuStrip menu;

    internal DesktopTray(Action open, Action<ShelfMode> mode, Action devices, Func<bool> togglePause,
        Action settings, Action clean, Action exit)
    {
        glyph = CreateIcon();
        menu = new Forms.ContextMenuStrip();
        Add(menu.Items, "打开中转栏", open);
        var modes = new Forms.ToolStripMenuItem("切换显示模式");
        menu.Items.Add(modes);
        Add(modes.DropDownItems, "灵动岛", () => mode(ShelfMode.Island));
        Add(modes.DropDownItems, "顶部悬浮栏", () => mode(ShelfMode.Top));
        Add(modes.DropDownItems, "左侧悬浮栏", () => mode(ShelfMode.Left));
        Add(modes.DropDownItems, "右侧悬浮栏", () => mode(ShelfMode.Right));
        Add(modes.DropDownItems, "桌面文件托盘", () => mode(ShelfMode.Tray));
        Add(menu.Items, "可信设备", devices);
        pause = new Forms.ToolStripMenuItem("暂停同步");
        pause.Click += (_, _) => SetPause(togglePause());
        menu.Items.Add(pause);
        Add(menu.Items, "设置", settings);
        Add(menu.Items, "清理到期缓存", clean);
        menu.Items.Add(new Forms.ToolStripSeparator());
        Add(menu.Items, "退出 LanShelf", exit);
        icon = new Forms.NotifyIcon { Icon = glyph, Text = "LanShelf", ContextMenuStrip = menu, Visible = true };
        icon.MouseDoubleClick += (_, args) =>
        {
            if (args.Button == Forms.MouseButtons.Left)
                open();
        };
    }

    internal void Notify(int count) => icon.ShowBalloonTip(3000, "LanShelf", $"已收到 {count} 项内容", Forms.ToolTipIcon.Info);

    internal void SetPause(bool paused) => pause.Text = paused ? "继续同步" : "暂停同步";

    private static void Add(Forms.ToolStripItemCollection items, string label, Action action)
    {
        var item = new Forms.ToolStripMenuItem(label);
        item.Click += (_, _) => action();
        items.Add(item);
    }

    private static Icon CreateIcon()
    {
        using var image = new Bitmap(32, 32);
        using var canvas = Graphics.FromImage(image);
        using var accent = new SolidBrush(Color.FromArgb(103, 228, 188));
        canvas.FillEllipse(accent, 1, 1, 30, 30);
        using var ink = new Pen(Color.FromArgb(21, 35, 39), 2);
        canvas.DrawLine(ink, 8, 19, 24, 19);
        canvas.DrawLine(ink, 8, 23, 24, 23);
        canvas.DrawLine(ink, 16, 7, 16, 16);
        canvas.DrawLine(ink, 12, 13, 16, 17);
        canvas.DrawLine(ink, 20, 13, 16, 17);
        var handle = image.GetHicon();
        try { return (Icon)Icon.FromHandle(handle).Clone(); }
        finally { DestroyIcon(handle); }
    }

    public void Dispose()
    {
        icon.Visible = false;
        icon.Dispose();
        menu.Dispose();
        glyph.Dispose();
    }

    [DllImport("user32.dll")] private static extern bool DestroyIcon(IntPtr icon);
}
