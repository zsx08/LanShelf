using Microsoft.Win32;
using System.Collections.ObjectModel;
using System.IO;
using System.Security.Cryptography;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace LanShelf.Windows;

public partial class ShelfWindow : Window
{
    private readonly LocalShelf shelf;
    private readonly ObservableCollection<ShelfFile> items = [];
    private readonly CancellationTokenSource lifetime = new();
    private PeerWindow? peer;
    private ShelfSession? session;
    private readonly List<ShelfFile> legacy = [];
    private readonly DispatcherTimer refresh = new() { Interval = TimeSpan.FromMilliseconds(250) };
    private (Point Start, ShelfFile Item)? gesture;
    private bool busy;
    private bool dragCancelled;
    private bool readyForNotifications;

    internal ShelfWindow(LocalShelf shelf, string root, bool isolated, bool startup)
    {
        this.shelf = shelf;
        InitializeComponent();
        Files.ItemsSource = items;
        InitializeDesktop(root, isolated, startup);
        Closing += (_, args) =>
        {
            if (!quitting)
            {
                args.Cancel = true;
                HideToTray();
            }
        };
        refresh.Tick += async (_, _) =>
        {
            refresh.Stop();
            await RefreshShared();
        };
        Loaded += Restore;
        Closed += async (_, _) =>
        {
            refresh.Stop();
            lifetime.Cancel();
            if (session is not null)
                await session.CloseAsync();
        };
    }

    private async void Restore(object sender, RoutedEventArgs e)
    {
        busy = true;
        try
        {
            session = new ShelfSession(shelf);
            session.Feedback += message => Status.Text = message;
            session.Progress += value =>
            {
                if (busy || value.Bytes == value.Total) return;
                var speed = value.Bytes/Math.Max(0.001,value.Elapsed.TotalSeconds)/1024;
                Status.Text = $"正在传输 {value.Bytes:N0} / {value.Total:N0} 字节 · {speed:N0} KiB/s";
            };
            session.Link += message => { if (!busy) Status.Text = message; };
            session.OnlineChanged += count =>
            {
                online = count;
                RefreshChrome();
            };
            session.Shared.Changed += () => Dispatcher.BeginInvoke(() =>
            {
                if (!lifetime.IsCancellationRequested)
                    refresh.Start();
            });
            session.LegacyReceived += file =>
            {
                legacy.Insert(0, file);
                refresh.Start();
                Status.Text = "已接收并校验局域网文件。";
            };
            legacy.AddRange(await shelf.LoadAsync(lifetime.Token));
            await RefreshShared();
            if (session.Shared.Settings.Warning is { } warning) Status.Text=warning;
            readyForNotifications = true;
        }
        catch (OperationCanceledException) { }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or CryptographicException or System.Text.Json.JsonException)
        {
            Status.Text = $"读取中转栏失败。{error.Message}";
        }
        finally
        {
            busy = false;
            ScheduleHide();
        }
    }

    private async Task RefreshShared()
    {
        if (session is null || lifetime.IsCancellationRequested)
            return;
        try
        {
            var shared = await Task.Run(session.Shared.List, lifetime.Token);
            var visibleLegacy = legacy.Where(file => !Layout.HiddenLegacy.Contains(file.Path, StringComparer.OrdinalIgnoreCase));
            if (lifetime.IsCancellationRequested || items.SequenceEqual(shared.Concat(visibleLegacy)))
                return;
            var selected = Files.SelectedItems.Cast<ShelfFile>().Select(file => file.Id ?? file.Path).ToHashSet();
            TrackNewItems(shared);
            items.Clear();
            foreach (var item in shared.Concat(visibleLegacy))
            {
                items.Add(item);
                if (selected.Contains(item.Id ?? item.Path))
                    Files.SelectedItems.Add(item);
            }
            RefreshChrome();
        }
        catch (OperationCanceledException) { }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Status.Text = error.Message;
        }
    }

    private void Diagnostics(object sender, RoutedEventArgs e)
    {
        if (session is null) return;
        var networks = System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces()
            .Count(n => n.OperationalStatus == System.Net.NetworkInformation.OperationalStatus.Up &&
                n.NetworkInterfaceType != System.Net.NetworkInformation.NetworkInterfaceType.Loopback);
        var visible = items.Where(x => x.Available).DistinctBy(x => x.Sha256).ToArray();
        var summary = $"LanShelf {typeof(App).Assembly.GetName().Version} · Windows {Environment.OSVersion.Version}\n" +
            $"网络接口 {networks} · 发现 {session.Devices.Length} · 在线 {online} · 暂停 {session.Paused}\n" +
            $"可见副本 {visible.Length} · {visible.Sum(x => x.Size) / 1000000.0:F1} MB · 固定 {items.Count(x => x.Pinned)} 项";
        var guide = Layout.English
            ? "Pair before adding files. Verify fingerprints on both screens. Allow on one device and connect on the other. Check Wi-Fi, client isolation and firewall."
            : "同一局域网内，在两端打开可信设备，互读二维码或核对完整指纹。一端允许本次配对，另一端发起配对。配对后新添加的内容才会共享。\n\n连接失败时，检查访客网络隔离、VPN 和专用网络防火墙。发现失败可手动输入对方 IPv4。";
        if (MessageBox.Show(this, $"{guide}\nTCP {ValidationPeer.Port} · UDP 48235\n\n{summary}\n\n导出脱敏统计及所选级别的事件记录？",
                "LanShelf", MessageBoxButton.YesNo) != MessageBoxResult.Yes) return;
        var save = new SaveFileDialog { FileName = "LanShelf-diagnostics.txt", Filter = "Text|*.txt" };
        if (save.ShowDialog(this) == true)
            try { File.WriteAllLines(save.FileName, new[]{summary}.Concat(session.Diagnostics)); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            { Status.Text = error.Message; }
    }

    private void OnDragOver(object sender, DragEventArgs e)
    {
        var canAccept = !busy && e.Data.GetDataPresent(DataFormats.FileDrop, autoConvert: false);
        e.Effects = canAccept ? e.AllowedEffects & DragDropEffects.Copy : DragDropEffects.None;
        if (canAccept)
        {
            externalDrag = true;
            SetExpanded(true);
        }
        e.Handled = true;
    }

    private async void OnDrop(object sender, DragEventArgs e)
    {
        OnDragOver(sender, e);
        externalDrag = false;
        if (e.Effects == DragDropEffects.Copy &&
            e.Data.GetData(DataFormats.FileDrop, autoConvert: false) is string[] paths)
            await Import(paths);
        ScheduleHide();
    }

    private async void ChooseFiles(object sender, RoutedEventArgs e)
    {
        if (busy)
            return;
        var picker = new OpenFileDialog { Multiselect = true, CheckFileExists = true };
        if (picker.ShowDialog(this) == true)
            await Import(picker.FileNames);
    }

    private async Task Import(string[] paths)
    {
        if (session is null)
            return;
        busy = true;
        Status.Text = "正在复制到本地中转栏…";
        var imported = 0;
        var failed = 0;
        string? lastFailure = null;
        try
        {
            foreach (var path in paths)
            {
                try
                {
                    await session.Shared.ImportAsync(path, lifetime.Token);
                    imported++;
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    failed++;
                    lastFailure = error.Message;
                }
            }
            Status.Text = failed == 0 ? $"已添加 {imported} 个文件" :
                $"已添加 {imported} 个，失败 {failed} 个。{lastFailure}";
        }
        catch (OperationCanceledException) { }
        finally
        {
            busy = false;
            ScheduleHide();
        }
    }

    private void RememberDragStart(object sender, MouseButtonEventArgs e)
    {
        gesture = null;
        if (e.OriginalSource is DependencyObject source &&
            ItemsControl.ContainerFromElement(Files, source) is ListBoxItem { Content: ShelfFile file })
        {
            gesture = (e.GetPosition(Files), file);
            if (Files.SelectedItems.Count > 1 && Files.SelectedItems.Contains(file) &&
                Keyboard.Modifiers == ModifierKeys.None)
                e.Handled = true;
        }
    }

    private async void StartFileDrag(object sender, MouseEventArgs e)
    {
        if (busy || gesture is not { } ready || e.LeftButton != MouseButtonState.Pressed)
            return;
        var delta = e.GetPosition(Files) - ready.Start;
        if (Math.Abs(delta.X) < SystemParameters.MinimumHorizontalDragDistance &&
            Math.Abs(delta.Y) < SystemParameters.MinimumVerticalDragDistance)
            return;

        gesture = null;
        busy = true;
        dragCancelled = false;
        Status.Text = "正在准备已校验的拖出副本…";
        try
        {
            var selected = Files.SelectedItems.Contains(ready.Item)
                ? Files.SelectedItems.Cast<ShelfFile>().ToArray() : [ready.Item];
            if (selected.Any(item => !item.Available))
                throw new IOException("有条目的副本暂不可用。");
            if (selected.Any(item => item.Kind is "text" or "link"))
            {
                if (selected is not [{ Text: { }, Id: { } id }] || session is null)
                    throw new IOException("请单独拖出一个文本或链接。");
                var text = session.Shared.ReadText(id);
                var resultText = DragDrop.DoDragDrop(Files, new DataObject(DataFormats.UnicodeText, text), DragDropEffects.Copy);
                Status.Text = resultText == DragDropEffects.Copy ? "目标已接收文本" :
                    dragCancelled ? "拖出已取消" : "目标未接收文本";
                if (resultText == DragDropEffects.Copy)
                    await ApplyAfterDrop(selected);
                return;
            }
            var paths = await shelf.ExportAsync(selected, lifetime.Token);
            if (Mouse.LeftButton != MouseButtonState.Pressed)
            {
                Status.Text = "拖出已取消";
                return;
            }
            var data = new DataObject(DataFormats.FileDrop, paths, autoConvert: false);
            var result = DragDrop.DoDragDrop(Files, data, DragDropEffects.Copy);
            Status.Text = result == DragDropEffects.Copy ? "目标已接收拖放" :
                dragCancelled ? "拖出已取消" : "目标未接收文件";
            if (result == DragDropEffects.Copy)
                await ApplyAfterDrop(selected);
        }
        catch (OperationCanceledException) { }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Status.Text = $"无法拖出。{error.Message}";
        }
        finally
        {
            busy = false;
            ScheduleHide();
        }
    }

    protected override void OnQueryContinueDrag(QueryContinueDragEventArgs e)
    {
        if (e.EscapePressed)
            dragCancelled = true;
        base.OnQueryContinueDrag(e);
    }

    private void CloseWindow(object sender, RoutedEventArgs e) => HideToTray();
    private void QuitClick(object sender, RoutedEventArgs e) => Quit();

    private async void AddText(object sender, RoutedEventArgs e)
    {
        if (session is null || busy)
            return;
        var input = new TextBox { MinWidth = 370, MinHeight = 100, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap };
        if (!EditDialog("添加文本或链接", [input]) || string.IsNullOrEmpty(input.Text))
            return;
        try
        {
            await session.Shared.ImportTextAsync(input.Text, lifetime.Token);
            Status.Text = "已添加到共享中转栏。";
        }
        catch (OperationCanceledException) { }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Status.Text = error.Message;
        }
    }

    private async void DeleteShared(object sender, RoutedEventArgs e)
    {
        if (session is not { } active)
            return;
        var selected = Files.SelectedItems.Cast<ShelfFile>().Select(item => item.Id).OfType<string>().ToArray();
        if (selected.Length == 0 || MessageBox.Show(this, "从所有共享设备移除所选条目？", "LanShelf",
                MessageBoxButton.YesNo) != MessageBoxResult.Yes)
            return;
        try
        {
            await Task.Run(() =>
            {
                foreach (var id in selected)
                    active.Shared.Delete(id);
            });
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or CryptographicException)
        {
            Status.Text = error.Message;
        }
    }

    private void EditSettings(object sender, RoutedEventArgs e) => EditSettings();

    private void EditSettings()
    {
        if (session is null)
            return;
        RevealShelf();
        forcingShow = true;
        try
        {
            var settings = new DesktopSettingsWindow(Layout, session.Shared.Settings.Value, !isolatedProfile, items.ToArray())
            {
                Owner = this, Topmost = true
            };
            if (settings.ShowDialog()!=true) return;
            if (settings.ResetIdentity && !isolatedProfile)
            {
                var basePath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"LanShelf","Validation");
                var next = Path.Combine(basePath,Guid.NewGuid().ToString("N")+".tmp");
                File.WriteAllText(next,Guid.NewGuid().ToString("N"));
                File.Move(next,Path.Combine(basePath,"profile.id"),true);
                Quit();
                return;
            }
            if (!SaveLayout(settings.Desktop))
                return;
            session.Shared.Settings.Save(settings.Shared);
            Status.Text = "已保存设置，网络配置在重启后生效。";
            ApplyPalette();
            RefreshChrome();
            RegisterKeys();
            PositionShelf(force: true);
            if (settings.StartupTouched)
                WindowsDesktop.SetStartup(settings.Desktop.StartAtSignIn);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            Status.Text = error.Message;
        }
        finally
        {
            forcingShow = false;
            ScheduleHide();
        }
    }

    private bool EditDialog(string title, UIElement[] content)
    {
        var panel = new StackPanel { Margin = new Thickness(16) };
        foreach (var element in content)
            panel.Children.Add(element);
        var save = new Button { Content = "确认", IsDefault = true, Margin = new Thickness(0, 12, 0, 0) };
        panel.Children.Add(save);
        var dialog = new Window { Title = title, Owner = this, Content = panel, SizeToContent = SizeToContent.WidthAndHeight,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, ResizeMode = ResizeMode.NoResize, Topmost = true };
        save.Click += (_, _) => dialog.DialogResult = true;
        return dialog.ShowDialog() == true;
    }

    private void ShowPeer(object sender, RoutedEventArgs e)
    {
        if (peer is not null)
        {
            peer.Activate();
            return;
        }
        if (session is null)
            return;
        peer = new PeerWindow(session, () => Files.SelectedItem as ShelfFile) { Owner = this };
        peer.Closed += (_, _) =>
        {
            peer = null;
            ScheduleHide();
        };
        peer.Show();
    }
}
