using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Drawing = System.Drawing;
using Forms = System.Windows.Forms;

namespace LanShelf.Windows;

public partial class ShelfWindow
{
    private DesktopPreferences preferences = null!;
    private bool isolatedProfile;
    private bool startInTray;
    private DesktopTray? desktopTray;
    private HwndSource? desktopSource;
    private readonly DispatcherTimer hoverTimer = new();
    private readonly DispatcherTimer hideTimer = new();
    private readonly DispatcherTimer desktopTimer = new() { Interval = TimeSpan.FromMilliseconds(650) };
    private bool expanded = true;
    private bool fullScreenHidden;
    private bool manuallyHidden;
    private bool externalDrag;
    private bool repositioning;
    private bool forcingShow;
    private bool quitting;
    private int unread;
    private int online;
    private Drawing.Rectangle? lastFrame;

    private DesktopOptions Layout => preferences.Value;
    private bool CanCollapse => Layout.AutoHide && !Layout.Pinned && Layout.Mode != ShelfMode.Tray;

    private void InitializeDesktop(string root, bool isolated, bool startup)
    {
        preferences = new DesktopPreferences(root);
        isolatedProfile = isolated;
        startInTray = startup;
        ShowInTaskbar = false;
        expanded = !CanCollapse;

        hoverTimer.Tick += (_, _) =>
        {
            hoverTimer.Stop();
            if (IsMouseOver || externalDrag)
                SetExpanded(true);
        };
        hideTimer.Tick += (_, _) =>
        {
            hideTimer.Stop();
            if (!IsMouseOver && !externalDrag && !busy && peer is null && !forcingShow && !MenuIsOpen)
                SetExpanded(!CanCollapse);
        };
        desktopTimer.Tick += (_, _) => CheckFullscreen();
        MouseEnter += (_, _) => PointerEntered();
        MouseLeave += (_, _) => ScheduleHide();
        SourceInitialized += (_, _) => StartDesktop();
        Closed += (_, _) => StopDesktop();
        Loaded += (_, _) =>
        {
            if (startInTray)
                Dispatcher.BeginInvoke(() => HideToTray(), DispatcherPriority.Loaded);
        };
        ApplyPalette();
        RefreshChrome();
    }

    private void StartDesktop()
    {
        desktopSource = HwndSource.FromHwnd(new WindowInteropHelper(this).Handle);
        desktopSource.AddHook(DesktopMessage);
        desktopTray = new DesktopTray(RevealShelf, ChooseMode, OpenDevices, ToggleSynchronization,
            EditSettings, CleanCache, Quit);
        RegisterKeys();
        PositionShelf(force: true);
        desktopTimer.Start();
    }

    private void StopDesktop()
    {
        desktopTimer.Stop();
        hideTimer.Stop();
        hoverTimer.Stop();
        desktopTray?.Dispose();
        if (desktopSource is { IsDisposed: false } source)
        {
            WindowsDesktop.Unregister(source.Handle, WindowsDesktop.ToggleHotkey);
            WindowsDesktop.Unregister(source.Handle, WindowsDesktop.ClipboardHotkey);
            source.RemoveHook(DesktopMessage);
        }
    }

    private IntPtr DesktopMessage(IntPtr window, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        switch (message)
        {
            case WindowsDesktop.DisplayChanged:
            case WindowsDesktop.DpiChanged:
                Dispatcher.BeginInvoke(() => PositionShelf(force: true), DispatcherPriority.Loaded);
                break;
            case WindowsDesktop.SettingChanged:
                Dispatcher.BeginInvoke(() =>
                {
                    if (Layout.Theme == ShelfTheme.System)
                        ApplyPalette();
                    PositionShelf(force: true);
                }, DispatcherPriority.Loaded);
                break;
            case WindowsDesktop.Hotkey:
                if (wParam == WindowsDesktop.ToggleHotkey)
                    RevealShelf();
                else if (wParam == WindowsDesktop.ClipboardHotkey)
                    AddClipboard();
                handled = true;
                break;
        }
        return IntPtr.Zero;
    }

    private void RegisterKeys()
    {
        if (desktopSource is null)
            return;
        var handle = desktopSource.Handle;
        WindowsDesktop.Unregister(handle, WindowsDesktop.ToggleHotkey);
        WindowsDesktop.Unregister(handle, WindowsDesktop.ClipboardHotkey);
        if (Layout.Hotkeys)
        {
            var toggle = WindowsDesktop.Register(handle, WindowsDesktop.ToggleHotkey, 0x20);
            var paste = WindowsDesktop.Register(handle, WindowsDesktop.ClipboardHotkey, 0x56);
            if (!toggle || !paste)
                Status.Text = "部分快捷键被其他应用占用。仍可通过系统托盘打开中转栏。";
        }
    }

    private void PositionShelf(bool force = false)
    {
        if (repositioning || desktopSource is not { IsDisposed: false } source || quitting)
            return;
        var screen = WindowsDesktop.SelectScreen(Layout.Monitor);
        var scale = WindowsDesktop.Scale(screen);
        var frame = DesktopLayout.Place(Layout, screen.WorkingArea, scale, expanded);
        if (!force && lastFrame == frame)
            return;
        repositioning = true;
        try
        {
            Width = frame.Width / scale;
            Height = frame.Height / scale;
            WindowsDesktop.Place(source.Handle, frame);
            lastFrame = frame;
        }
        finally
        {
            repositioning = false;
        }
    }

    private void CheckFullscreen()
    {
        if (externalDrag && !WindowsDesktop.DragButtonDown())
        {
            externalDrag = false;
            ScheduleHide();
        }
        if (quitting || manuallyHidden || busy || externalDrag || forcingShow || peer is not null || MenuIsOpen)
            return;
        var blocked = Layout.AvoidFullscreen && WindowsDesktop.ForegroundFills(WindowsDesktop.SelectScreen(Layout.Monitor));
        if (blocked == fullScreenHidden)
            return;
        fullScreenHidden = blocked;
        if (blocked)
        {
            hoverTimer.Stop();
            hideTimer.Stop();
            Hide();
        }
        else
        {
            Show();
            PositionShelf(force: true);
            ScheduleHide();
        }
    }

    private void SetExpanded(bool open)
    {
        if (!open && (!CanCollapse || busy || externalDrag || forcingShow))
            return;
        if (expanded == open)
            return;
        expanded = open;
        RefreshChrome();
        PositionShelf();
        if (open && !externalDrag && SystemParameters.ClientAreaAnimation)
            Body.BeginAnimation(OpacityProperty,new System.Windows.Media.Animation.DoubleAnimation(0.35,1,
                TimeSpan.FromMilliseconds(120)) { FillBehavior=System.Windows.Media.Animation.FillBehavior.Stop });
    }

    private void RefreshChrome()
    {
        Body.Visibility = expanded ? Visibility.Visible : Visibility.Collapsed;
        Compact.Visibility = expanded ? Visibility.Collapsed : Visibility.Visible;
        Chrome.CornerRadius = new CornerRadius(expanded ? 18 : Layout.Mode == ShelfMode.Island ? 21 : 12);
        Chrome.Padding = expanded ? new Thickness(15) : new Thickness(0);
        Opacity = Layout.Opacity / 100.0;
        Topmost = Layout.Mode != ShelfMode.Tray;
        ShowInTaskbar = Layout.Mode == ShelfMode.Tray;
        var vertical = Layout.Mode is ShelfMode.Left or ShelfMode.Right;
        CompactTitle.Text = vertical ? "LS" : "LanShelf";
        CompactContent.Orientation = vertical ? Orientation.Vertical : Orientation.Horizontal;
        PinButton.Content = Layout.English ? (Layout.Pinned ? "Unpin" : "Pin") : (Layout.Pinned ? "取消固定" : "固定");
        AddButton.Content = Layout.English ? "Add" : "添加";
        EmptyMessage.Text = Layout.English ? "Pair via ⋯, then drop files here" : "先在「⋯ → 可信设备」配对，再拖入文件";
        Connected.Text = session?.Paused == true ? "同步已暂停" : online > 0 ? $"{online} 台在线" : "设备离线";
        if (Layout.English)
            Connected.Text = session?.Paused == true ? "Paused" : online > 0 ? $"{online} online" : "Offline";
        CompactStatus.Text = unread > 0 ? (vertical ? $"+{unread}" : $"+{unread} 新条目") : vertical ? $"{online}" : Connected.Text;
        EmptyMessage.Visibility = expanded && items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ApplyPalette()
    {
        var light = Layout.Theme == ShelfTheme.Light ||
            Layout.Theme == ShelfTheme.System && WindowsDesktop.SystemPrefersLight();
        SetColor("PanelBrush", light ? "F6F8F9" : "1B2228");
        SetColor("SurfaceBrush", light ? "FFFFFF" : "222B33");
        SetColor("BorderBrush", light ? "C9D6D9" : "3C4C56");
        SetColor("InkBrush", light ? "17262C" : "EEF5F7");
        SetColor("DimBrush", light ? "4A6069" : "AFC1C9");
        SetColor("AccentBrush", light ? "006653" : "6BE4BB");
    }

    private void SetColor(string key, string rgb)
    {
        var color = new SolidColorBrush(Color.FromRgb(Convert.ToByte(rgb[..2], 16), Convert.ToByte(rgb[2..4], 16),
            Convert.ToByte(rgb[4..], 16)));
        color.Freeze();
        Resources[key] = color;
    }

    private void PointerEntered()
    {
        hideTimer.Stop();
        unread = 0;
        RefreshChrome();
        if (expanded)
            return;
        if (Layout.ExpandDelay == 0)
            SetExpanded(true);
        else
        {
            hoverTimer.Interval = TimeSpan.FromMilliseconds(Layout.ExpandDelay);
            hoverTimer.Start();
        }
    }

    private void ScheduleHide()
    {
        hoverTimer.Stop();
        if (!CanCollapse)
            return;
        hideTimer.Stop();
        hideTimer.Interval = TimeSpan.FromMilliseconds(Layout.HideDelay);
        hideTimer.Start();
    }

    private void RevealShelf()
    {
        manuallyHidden = false;
        fullScreenHidden = false;
        if (!IsVisible)
            Show();
        unread = 0;
        SetExpanded(true);
        RefreshChrome();
        PositionShelf(force: true);
        ScheduleHide();
    }

    private void OpenDevices()
    {
        RevealShelf();
        ShowPeer(this, new RoutedEventArgs());
    }

    private void HideToTray()
    {
        manuallyHidden = true;
        externalDrag = false;
        hoverTimer.Stop();
        hideTimer.Stop();
        Hide();
    }

    private void ChooseMode(ShelfMode mode)
    {
        if (SaveLayout(Layout with { Mode = mode }))
            RevealShelf();
    }

    private bool SaveLayout(DesktopOptions options)
    {
        try
        {
            preferences.Save(options);
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Status.Text = $"无法保存界面设置。{error.Message}";
            return false;
        }
    }

    private void PinShelf(object sender, RoutedEventArgs e)
    {
        if (SaveLayout(Layout with { Pinned = !Layout.Pinned }))
        {
            RefreshChrome();
            ScheduleHide();
        }
    }

    private void ExpandShelf(object sender, RoutedEventArgs e) => RevealShelf();

    private void MenuClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button { ContextMenu: { } menu } button)
        {
            menu.PlacementTarget = button;
            menu.IsOpen = true;
        }
    }

    private bool MenuIsOpen => MenuButton.ContextMenu?.IsOpen == true || Files.ContextMenu?.IsOpen == true;
    private void MenuClosed(object sender, RoutedEventArgs e) => ScheduleHide();

    private void DragHeader(object sender, MouseButtonEventArgs e)
    {
        if (Layout.Mode != ShelfMode.Tray || Layout.LockTray || e.LeftButton != MouseButtonState.Pressed)
            return;
        try
        {
            DragMove();
            var position = PointToScreen(new System.Windows.Point(0, 0));
            var screen = Forms.Screen.FromPoint(new Drawing.Point((int)position.X + (int)ActualWidth / 2,
                (int)position.Y + (int)ActualHeight / 2));
            var scale = WindowsDesktop.Scale(screen);
            var area = screen.WorkingArea;
            var left = DesktopLayout.Place(Layout with { TrayX = 0, TrayY = 0 }, area, scale, true);
            var right = DesktopLayout.Place(Layout with { TrayX = 1, TrayY = 1 }, area, scale, true);
            SaveLayout(Layout with
            {
                Monitor = screen.DeviceName,
                TrayX = Math.Clamp((position.X - left.Left) / Math.Max(1, right.Left - left.Left), 0, 1),
                TrayY = Math.Clamp((position.Y - left.Top) / Math.Max(1, right.Top - left.Top), 0, 1)
            });
            PositionShelf(force: true);
        }
        catch (InvalidOperationException) { }
    }

    private async void Quit()
    {
        if (quitting)
            return;
        quitting = true;
        lifetime.Cancel();
        peer?.Close();
        try
        {
            if (session is not null)
                await session.CloseAsync();
        }
        finally
        {
            Close();
        }
    }

    private bool ToggleSynchronization()
    {
        if (session is null)
            return false;
        var paused = session.TogglePause();
        desktopTray?.SetPause(paused);
        RefreshChrome();
        Status.Text = paused ? "已暂停自动同步。" : "已恢复自动同步。";
        return paused;
    }

    private void OnDragLeave(object sender, DragEventArgs e)
    {
        var pointer = e.GetPosition(this);
        if (pointer.X >= 1 && pointer.Y >= 1 && pointer.X < ActualWidth - 1 && pointer.Y < ActualHeight - 1)
            return;
        externalDrag = false;
        ScheduleHide();
    }

    private void TrackNewItems(ShelfFile[] shared)
    {
        if (!readyForNotifications)
            return;
        var existing = items.Where(item => item.Available && item.Id is not null).Select(item => item.Id).ToHashSet();
        var arrivals = shared.Count(item => item.IsRemote && item.Available && !existing.Contains(item.Id));
        if (arrivals == 0)
            return;
        unread += arrivals;
        if (Layout.Notify) desktopTray?.Notify(arrivals);
        if (Layout.ExpandOnReceive && !manuallyHidden && !fullScreenHidden)
        {
            SetExpanded(true);
            ScheduleHide();
        }
    }
}
