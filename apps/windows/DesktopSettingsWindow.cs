using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;

namespace LanShelf.Windows;

internal sealed class DesktopSettingsWindow : Window
{
    internal DesktopOptions Desktop { get; private set; }
    internal ShelfSettings.Options Shared { get; private set; }
    internal bool ResetIdentity { get; private set; }
    internal bool StartupTouched { get; private set; }

    internal DesktopSettingsWindow(DesktopOptions desktop, ShelfSettings.Options shared, bool canRegister, ShelfFile[] items)
    {
        Desktop = desktop;
        Shared = shared;
        Title = "LanShelf 设置";
        Width = 505;
        Height = 580;
        MinWidth = 400;
        MinHeight = 440;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        var root = new DockPanel { Margin = new Thickness(16) };
        var footer = new DockPanel { Margin = new Thickness(0, 8, 0, 0) };
        DockPanel.SetDock(footer, Dock.Bottom);
        root.Children.Add(footer);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        DockPanel.SetDock(buttons, Dock.Right);
        footer.Children.Add(buttons);
        var cancel = new Button { Content = "取消", IsCancel = true, Padding = new Thickness(12, 6, 12, 6) };
        var save = new Button { Content = "保存", IsDefault = true, Padding = new Thickness(12, 6, 12, 6), Margin = new Thickness(8, 0, 0, 0) };
        buttons.Children.Add(cancel);
        buttons.Children.Add(save);
        var error = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 8, 0),
            Foreground = System.Windows.Media.Brushes.IndianRed };
        footer.Children.Add(error);

        var tabs = new TabControl();
        root.Children.Add(tabs);
        var display = AddTab(tabs, "悬浮栏");
        var mode = Choice(display, "显示模式", desktop.Mode,
            (ShelfMode.Island, "灵动岛"), (ShelfMode.Top, "顶部悬浮栏"), (ShelfMode.Left, "侧栏（左）"),
            (ShelfMode.Right, "侧栏（右）"), (ShelfMode.Tray, "桌面文件托盘"));
        var theme = Choice(display, "主题", desktop.Theme,
            (ShelfTheme.Dark, "深色"), (ShelfTheme.Light, "浅色"), (ShelfTheme.System, "跟随系统"));
        var screens = new List<(string, string)> { ("", "主显示器") };
        screens.AddRange(System.Windows.Forms.Screen.AllScreens.Select((screen, index) =>
            (screen.DeviceName, $"显示器 {index + 1} · {screen.Bounds.Width} × {screen.Bounds.Height}")));
        if (!screens.Any(screen => screen.Item1 == desktop.Monitor))
            screens.Add((desktop.Monitor, "已保存的显示器（当前断开）"));
        var monitor = Choice(display, "显示器", desktop.Monitor, screens.ToArray());
        var opacity = Number(display, "不透明度（25–100%）", desktop.Opacity);
        var expandDelay = Number(display, "悬停展开延迟（0–3000 毫秒）", desktop.ExpandDelay);
        var hideDelay = Number(display, "自动收起延迟（100–10000 毫秒）", desktop.HideDelay);
        var trayWidth = Number(display, "桌面文件托盘宽度（320–1080）", desktop.TrayWidth);
        var trayHeight = Number(display, "桌面文件托盘高度（220–900）", desktop.TrayHeight);
        var autoHide = Check(display, "自动收起悬浮栏", desktop.AutoHide);
        var expandReceive = Check(display, "收到文件时展开", desktop.ExpandOnReceive);
        var avoidFullscreen = Check(display, "避让全屏窗口", desktop.AvoidFullscreen);
        var lockTray = Check(display, "锁定文件托盘的位置", desktop.LockTray);
        var hotkeys = Check(display, "全局快捷键（Ctrl+Alt+空格打开，Ctrl+Alt+V 添加剪贴板）", desktop.Hotkeys);
        var startup = Check(display, "登录 Windows 时启动 LanShelf", desktop.StartAtSignIn);
        startup.IsEnabled = canRegister;
        var registered = canRegister && WindowsDesktop.StartupRegistered;
        bool confirmStartup = false;
        if (canRegister)
        {
            var startupState = new Button { Content = registered ? "已注册登录启动项" : "授权此程序随 Windows 登录启动",
                Margin = new Thickness(17, 4, 0, 8), HorizontalAlignment = HorizontalAlignment.Left,
                IsEnabled = !registered && startup.IsChecked == true };
            startup.Click += (_, _) =>
            {
                confirmStartup = registered && startup.IsChecked == false;
                startupState.IsEnabled = !registered && startup.IsChecked == true;
            };
            startupState.Click += (_, _) =>
            {
                confirmStartup = true;
                startupState.Content = "将于保存时注册登录启动项";
                startupState.IsEnabled = false;
            };
            display.Children.Add(startupState);
        }

        var english = Check(display, "中转栏英文提示 / English shelf hints", desktop.English);
        var notify = Check(display, "收到新内容时发送系统通知", desktop.Notify);
        var sync = AddTab(tabs, "同步与缓存");
        var available = items.Where(x => x.Available).ToArray();
        var soon = DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeMilliseconds();
        sync.Children.Add(new TextBlock { TextWrapping=TextWrapping.Wrap,
            Text=$"可见副本 {available.Length} 项 · 去重后 {available.DistinctBy(x=>x.Sha256).Sum(x=>x.Size)/1e6:F1} MB" +
            $" · 固定 {available.Where(x=>x.Pinned).DistinctBy(x=>x.Sha256).Sum(x=>x.Size)/1e6:F1} MB" +
            $" · 1 小时内到期 {items.Count(x=>x.Expires>0 && x.Expires<=soon)} 项" });
        var retention = Number(sync, "新条目保留时间（0 永久，1–43200 分钟）", shared.RetentionMinutes);
        var file = Number(sync, "本机单文件上限（1–1000 MB）", shared.FileLimit / 1_000_000);
        var cache = Number(sync, "共享缓存容量（1–32000 MB）", shared.Capacity / 1_000_000);
        var name = Field(sync, "局域网可见名称（重启生效）", new TextBox { Text=shared.Name, MaxLength=24 });
        var adapters = new List<(string,string)> { ("","全部以太网与无线网卡") };
        adapters.AddRange(System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces()
            .Where(n => n.SupportsMulticast && n.NetworkInterfaceType is System.Net.NetworkInformation.NetworkInterfaceType.Ethernet
                or System.Net.NetworkInformation.NetworkInterfaceType.Wireless80211).Select(n => (n.Id,n.Name)));
        var adapter = Choice(sync,"发现网卡（重启生效）",adapters.Any(n => n.Item1==shared.Adapter) ? shared.Adapter : "",adapters.ToArray());
        var receive = Check(sync,"自动接收新文件",shared.AutoReceive);
        var level = Choice(sync,"诊断记录（仅本次运行）",shared.LogLevel,(0,"关闭"),(1,"错误"),(2,"错误及连接事件"));
        var cacheHome=shared.CacheHome;
        var location=new TextBlock { TextWrapping=TextWrapping.Wrap,Text=cacheHome.Length==0 ? "默认私有缓存" : cacheHome };
        sync.Children.Add(location);
        var choose=new Button { Content="选择缓存位置（重启迁移，原目录留备份）" };
        sync.Children.Add(choose);
        choose.Click+=(_,_) =>
        {
            var picker=new Microsoft.Win32.OpenFolderDialog { Title="请选择只有你能访问的本地目录" };
            if (picker.ShowDialog(this)==true)
            {
                cacheHome=picker.FolderName;
                location.Text=cacheHome;
            }
        };
        var retry = Check(sync,"同步失败后重试",shared.Retry);
        var reconnect = Check(sync,"离线后自动重连",shared.Reconnect);
        var parallel = Number(sync,"并行连接设备数（1–4）",shared.Parallel);
        var port = Number(sync, "TCP 端口（1024–65535，所有设备设相同值后重启）", shared.Port);
        var catchUp = Check(sync, "自动补齐共享条目", shared.CatchUp);
        var drop = Choice(sync, "目标接受拖放后", desktop.AfterDrop,
            (DropAction.Keep, "继续保留"), (DropAction.HideHere, "仅从本机界面移除"),
            (DropAction.DeleteShared, "从共享中转栏删除"));
        var note = new TextBlock { Text = "共享删除会同步至其他授权设备。已导出的副本由目标应用读取。",
            TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 0) };
        sync.Children.Add(note);

        var reset = new Button { Content = "恢复界面和同步默认值", Margin = new Thickness(0,16,0,0) };
        sync.Children.Add(reset);
        reset.Click += (_, _) =>
        {
            if (MessageBox.Show(this,"恢复默认设置？不会更改可信设备、登录授权和已添加文件。","LanShelf",
                MessageBoxButton.YesNo) != MessageBoxResult.Yes) return;
            Desktop = new DesktopOptions { StartAtSignIn = desktop.StartAtSignIn };
            Shared = new(1440,LocalShelf.FileLimit,2_000_000_000,true);
            DialogResult = true;
        };
        if (canRegister)
        {
            var resetId = new Button { Content = "重置本机身份", Margin = new Thickness(0,10,0,0) };
            sync.Children.Add(resetId);
            resetId.Click += (_,_) =>
            {
                if (MessageBox.Show(this,"将退出并启用新身份和空中转栏，需要重新配对。原缓存将隔离保留，请先另存重要文件。",
                    "LanShelf",MessageBoxButton.YesNo,MessageBoxImage.Warning,MessageBoxResult.No)!=MessageBoxResult.Yes) return;
                ResetIdentity = true;
                DialogResult = true;
            };
        }
        save.Click += (_, _) =>
        {
            try
            {
                var behavior = (DropAction)((ComboBoxItem)drop.SelectedItem).Tag;
                if (behavior == DropAction.DeleteShared && desktop.AfterDrop != behavior &&
                    MessageBox.Show(this, "启用后，系统确认拖放成功会触发共享删除。继续启用？", "LanShelf",
                        MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
                    return;
                Desktop = desktop with
                {
                    English = english.IsChecked == true, Notify = notify.IsChecked == true,
                    Mode = (ShelfMode)((ComboBoxItem)mode.SelectedItem).Tag,
                    Theme = (ShelfTheme)((ComboBoxItem)theme.SelectedItem).Tag,
                    Monitor = (string)((ComboBoxItem)monitor.SelectedItem).Tag,
                    Opacity = ReadNumber(opacity, 25, 100),
                    ExpandDelay = ReadNumber(expandDelay, 0, 3000),
                    HideDelay = ReadNumber(hideDelay, 100, 10000),
                    TrayWidth = ReadNumber(trayWidth, 320, 1080),
                    TrayHeight = ReadNumber(trayHeight, 220, 900),
                    AutoHide = autoHide.IsChecked == true,
                    ExpandOnReceive = expandReceive.IsChecked == true,
                    AvoidFullscreen = avoidFullscreen.IsChecked == true,
                    LockTray = lockTray.IsChecked == true,
                    Hotkeys = hotkeys.IsChecked == true,
                    StartAtSignIn = startup.IsChecked == true,
                    AfterDrop = behavior
                };
                Shared = new(ReadNumber(retention, 0, 43200), ReadNumber(file, 1, 1000) * 1_000_000L,
                    ReadNumber(cache, 1, 32000) * 1_000_000L, catchUp.IsChecked == true, ReadNumber(port, 1024, 65535),
                    string.IsNullOrWhiteSpace(name.Text) ? "Windows" : name.Text.Trim(),(string)((ComboBoxItem)adapter.SelectedItem).Tag,
                    retry.IsChecked == true, reconnect.IsChecked == true, ReadNumber(parallel,1,4),cacheHome,(int)((ComboBoxItem)level.SelectedItem).Tag,receive.IsChecked==true);
                StartupTouched = canRegister && confirmStartup && registered != Desktop.StartAtSignIn;
                DialogResult = true;
            }
            catch (IOException failure)
            {
                error.Text = failure.Message;
            }
        };
        Content = root;
    }

    private static StackPanel AddTab(TabControl tabs, string title)
    {
        var panel = new StackPanel { Margin = new Thickness(16) };
        tabs.Items.Add(new TabItem { Header = title, Content = new ScrollViewer { Content = panel,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto } });
        return panel;
    }

    private static T Field<T>(StackPanel panel, string label, T input) where T : Control
    {
        panel.Children.Add(new Label { Content = label, Target = input, Padding = new Thickness(0, 8, 0, 4) });
        AutomationProperties.SetName(input, label);
        panel.Children.Add(input);
        return input;
    }

    private static ComboBox Choice<T>(StackPanel panel, string label, T selected, params (T Value, string Label)[] items)
    {
        var result = Field(panel, label, new ComboBox());
        foreach (var (value, title) in items)
        {
            var item = new ComboBoxItem { Content = title, Tag = value };
            result.Items.Add(item);
            if (EqualityComparer<T>.Default.Equals(selected, value))
                result.SelectedItem = item;
        }
        return result;
    }

    private static TextBox Number(StackPanel panel, string label, long initial) =>
        Field(panel, label, new TextBox { Text = initial.ToString(CultureInfo.CurrentCulture) });

    private static CheckBox Check(StackPanel panel, string title, bool value)
    {
        var result = new CheckBox { Content = title, IsChecked = value, Margin = new Thickness(0, 10, 0, 4) };
        panel.Children.Add(result);
        return result;
    }

    private static int ReadNumber(TextBox box, int minimum, int maximum)
    {
        if (!int.TryParse(box.Text, out var number) || number < minimum || number > maximum)
            throw new IOException($"{AutomationProperties.GetName(box)}请输入 {minimum} 到 {maximum} 的整数。");
        return number;
    }
}
