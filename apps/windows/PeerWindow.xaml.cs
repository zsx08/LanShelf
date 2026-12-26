using Microsoft.Win32;
using System.IO;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Windows;
using System.Windows.Controls;

namespace LanShelf.Windows;

public partial class PeerWindow : Window
{
    private readonly Func<ShelfFile?> selected;
    private readonly ShelfSession session;
    private readonly ValidationPeer peer;
    private readonly PeerTrust trust;
    private readonly CancellationTokenSource active = new();
    private Task operation = Task.CompletedTask;
    private CancellationTokenSource? transfer;
    private (TrustedPeer Peer, ShelfFile File, Guid Id)? retry;

    internal PeerWindow(ShelfSession session, Func<ShelfFile?> selected)
    {
        this.session = session;
        this.selected = selected;
        trust = session.Trust;
        peer = session.Peer;
        InitializeComponent();
        peer.ConfirmCode = code => Dispatcher.InvokeAsync(() => IsVisible &&
            MessageBox.Show(this, $"两台设备都显示 {code} 吗？请仅在数字相同时确认。", "LanShelf 配对",
                MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) == MessageBoxResult.Yes).Task;
        Fingerprint.Text = peer.Fingerprint;
        RefreshTrusted();
        Discovered.ItemsSource = session.Devices;
        session.DiscoveryChanged += RefreshDiscovery;
        session.TrustChanged += TrustedChanged;
        session.Feedback += ShowFeedback;
        session.Link += ShowLink;
        session.Progress += ReportProgress;
        Closed += EndSession;
    }

    private void RefreshDiscovery() => Discovered.ItemsSource = session.Devices;
    private void TrustedChanged() => RefreshTrusted();
    private void ShowFeedback(string message) => Feedback.Text = message;
    private void ShowLink(string message) => LinkStatus.Text = message;

    private void UseDiscoveredAddress(object sender, SelectionChangedEventArgs e)
    {
        if (Discovered.SelectedItem is LanDevice device)
            RemoteIp.Text = device.Address.ToString();
    }

    private void RefreshTrusted(string? preferred = null)
    {
        preferred ??= (Trusted.SelectedItem as TrustedPeer)?.Fingerprint;
        var devices = trust.List();
        Trusted.ItemsSource = devices;
        Trusted.SelectedItem = devices.FirstOrDefault(device => device.Fingerprint == preferred)
            ?? devices.FirstOrDefault();
    }

    private void PickTrustedPeer(object sender, SelectionChangedEventArgs e)
    {
        var device = Trusted.SelectedItem as TrustedPeer;
        Send.IsEnabled = device is { Paused: false } && transfer is null;
        PauseDevice.IsEnabled = device is not null;
        PauseDevice.Content = device?.Paused == true ? "恢复设备" : "暂停设备";
        if (device is null)
            DeviceInfo.Text = "尚无可信设备";
        else
        {
            var visibility = device.Paused ? "已暂停" : session.IsOnline(device.Fingerprint) ? "在线" : "离线";
            var lastSeen = device.LastSeen?.ToLocalTime().ToString("g") ?? "暂无记录";
            var platform = string.IsNullOrEmpty(device.Platform) ? "类型未知" : device.Platform;
            DeviceInfo.Text = $"{visibility} · {platform} · {device.Address}\n最近连接 {lastSeen}\n{device.Fingerprint}";
        }
        Retry.IsEnabled = retry is { } prior && trust.IsTrusted(prior.Peer.Fingerprint) && transfer is null;
    }

    private void Reconnect(object sender,RoutedEventArgs e)
    {
        if (Trusted.SelectedItem is TrustedPeer { Paused:false } device && !session.Paused)
        {
            session.Reconnect(device.Fingerprint);
            Feedback.Text = "已请求重连，正在等待设备响应。";
        }
        else Feedback.Text = "请选中已启用的设备并恢复同步。";
    }

    private void PausePeer(object sender, RoutedEventArgs e)
    {
        if (Trusted.SelectedItem is not TrustedPeer device)
            return;
        try
        {
            trust.Update(device.Fingerprint, paused: !device.Paused);
            if (!device.Paused)
            {
                session.CancelSync();
                peer.CancelReceive();
                transfer?.Cancel();
            }
            RefreshTrusted(device.Fingerprint);
            Feedback.Text = device.Paused ? "已恢复设备同步。" : "已暂停此设备的连接和同步。";
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Feedback.Text = error.Message;
        }
    }

    private void RenamePeer(object sender, RoutedEventArgs e)
    {
        if (Trusted.SelectedItem is not TrustedPeer device)
            return;
        var panel = new StackPanel { Margin = new Thickness(16), Width = 280 };
        var input = new TextBox { Text = device.Name, MaxLength = 64, ToolTip = "留空恢复默认名称" };
        System.Windows.Automation.AutomationProperties.SetName(input, "本地显示名称");
        panel.Children.Add(input);
        var save = new Button { Content = "保存名称", IsDefault = true, Margin = new Thickness(0, 8, 0, 0) };
        panel.Children.Add(save);
        var dialog = new Window { Owner = this, Title = "修改本地显示名称", Content = panel,
            SizeToContent = SizeToContent.WidthAndHeight, WindowStartupLocation = WindowStartupLocation.CenterOwner };
        save.Click += (_, _) => dialog.DialogResult = true;
        if (dialog.ShowDialog() != true)
            return;
        try
        {
            trust.Update(device.Fingerprint, input.Text);
            RefreshTrusted(device.Fingerprint);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Feedback.Text = error.Message;
        }
    }

    private string ReadApprovedFingerprint()
    {
        var pin = Convert.ToHexString(ValidationPeer.ParseFingerprint(RemoteFingerprint.Text));
        if (pin == peer.Fingerprint)
            throw new FormatException("请输入对端的指纹。");
        return pin;
    }

    private void ShowQr(object sender, RoutedEventArgs e)
    {
        var addresses = NetworkInterface.GetAllNetworkInterfaces()
            .Where(adapter => adapter.OperationalStatus == OperationalStatus.Up &&
                adapter.NetworkInterfaceType is NetworkInterfaceType.Wireless80211 or NetworkInterfaceType.Ethernet)
            .OrderByDescending(adapter => adapter.NetworkInterfaceType == NetworkInterfaceType.Wireless80211)
            .SelectMany(adapter => adapter.GetIPProperties().UnicastAddresses)
            .Where(address => address.Address.AddressFamily == AddressFamily.InterNetwork)
            .Select(address => address.Address).Distinct().ToArray();
        if (addresses.Length == 0)
        {
            Feedback.Text = "未发现可以用于配对的局域网 IPv4 地址。";
            return;
        }
        new PairingQrWindow(addresses, peer.Fingerprint) { Owner = this }.ShowDialog();
    }

    private async void ReadQr(object sender, RoutedEventArgs e)
    {
        var picker = new OpenFileDialog { Filter = "二维码图片|*.png;*.jpg;*.jpeg;*.bmp", CheckFileExists = true };
        if (picker.ShowDialog(this) != true)
            return;
        try
        {
            var invite = await Task.Run(() => PairingQr.Read(picker.FileName));
            if (active.IsCancellationRequested)
                return;
            if (invite.Fingerprint == peer.Fingerprint)
                throw new FormatException("这是本机的二维码，请读取对端的二维码。");
            RemoteIp.Text = invite.Address.ToString();
            RemoteFingerprint.Text = invite.Fingerprint;
            Feedback.Text = "已填入配对信息。核对二维码来源后，在两端确认配对。";
        }
        catch (Exception error) when (error is IOException or FormatException or UnauthorizedAccessException or
            NotSupportedException or ArgumentException)
        {
            Feedback.Text = $"无法读取配对二维码。{error.Message}";
        }
    }

    private void AllowPair(object sender, RoutedEventArgs e)
    {
        try
        {
            trust.Arm(ReadApprovedFingerprint());
            Feedback.Text = "已允许对端在两分钟内发起配对。";
        }
        catch (FormatException error)
        {
            Feedback.Text = error.Message;
        }
    }

    private async void PairDevice(object sender, RoutedEventArgs e)
    {
        if (transfer is not null)
            return;
        using var scope = BeginOperation();
        try
        {
            var address = ValidationPeer.ParseAddress(RemoteIp.Text);
            var pin = ReadApprovedFingerprint();
            trust.Arm(pin);
            Feedback.Text = "正在验证两端证书和配对授权…";
            operation = peer.PairAsync(address, pin, trust, scope.Token);
            await operation;
            RefreshTrusted(pin);
            Feedback.Text = "双端配对成功，已保存可信设备。";
        }
        catch (Exception error) when (IsConnectionError(error))
        {
            Feedback.Text = scope.IsCancellationRequested ? "配对已取消。" :
                "配对失败。请确认对端已允许本次配对，并核对地址和指纹。";
        }
        finally
        {
            EndOperation();
        }
    }

    private async void SendFile(object sender, RoutedEventArgs e)
    {
        if (Trusted.SelectedItem is not TrustedPeer device || selected() is not { } file)
        {
            Feedback.Text = "请选中可信设备和一个中转栏文件。";
            return;
        }
        if (file.Id is not null)
        {
            Feedback.Text = "共享条目会自动同步给添加时授权的设备。";
            return;
        }
        await SendAsync(device, file, Guid.NewGuid());
    }

    private async void RetryFile(object sender, RoutedEventArgs e)
    {
        if (retry is { } previous &&
            trust.List().FirstOrDefault(device => device.Fingerprint == previous.Peer.Fingerprint) is { } current)
            await SendAsync(current, previous.File, previous.Id);
    }

    private async Task SendAsync(TrustedPeer device, ShelfFile file, Guid id)
    {
        if (transfer is not null || !trust.IsTrusted(device.Fingerprint))
            return;
        using var scope = BeginOperation();
        try
        {
            retry = null;
            Progress.Value = 0;
            Feedback.Text = "正在连接并发送…";
            operation = peer.SendAsync(ValidationPeer.ParseAddress(device.Address),
                ValidationPeer.ParseFingerprint(device.Fingerprint), file, scope.Token,
                progress: new Progress<TransferProgress>(ReportProgress), transferId: id);
            await operation;
            Feedback.Text = "对端已确认接收并校验。";
        }
        catch (Exception error) when (IsConnectionError(error))
        {
            if (trust.IsTrusted(device.Fingerprint))
                retry = (device, file, id);
            Feedback.Text = scope.IsCancellationRequested ? "发送已取消。" :
                "发送失败。可在设备重新在线后重试。";
        }
        finally
        {
            EndOperation();
        }
    }

    private CancellationTokenSource BeginOperation()
    {
        transfer = CancellationTokenSource.CreateLinkedTokenSource(active.Token);
        Pair.IsEnabled = Send.IsEnabled = Retry.IsEnabled = false;
        return transfer;
    }

    private void EndOperation()
    {
        transfer = null;
        Pair.IsEnabled = true;
        Send.IsEnabled = Trusted.SelectedItem is TrustedPeer { Paused: false };
        Retry.IsEnabled = retry is { } previous && trust.IsTrusted(previous.Peer.Fingerprint);
    }

    private void ReportProgress(TransferProgress report)
    {
        Progress.Value = report.Total == 0 ? 1 : (double)report.Bytes / report.Total;
        if (report.Bytes == report.Total)
            return;
        var speed = report.Bytes / Math.Max(report.Elapsed.TotalSeconds, 0.001) / 1024;
        Feedback.Text = $"{report.Bytes:N0} / {report.Total:N0} 字节 · {speed:N0} KiB/s";
    }

    private void CancelTransfer(object sender, RoutedEventArgs e)
    {
        trust.ClearPending();
        transfer?.Cancel();
        session.CancelSync();
        peer.CancelReceive();
        Feedback.Text = "已请求取消传输。";
    }

    private void RevokePeer(object sender, RoutedEventArgs e)
    {
        if (Trusted.SelectedItem is not TrustedPeer device)
            return;
        try
        {
            trust.Revoke(device.Fingerprint);
            transfer?.Cancel();
            session.CancelSync();
            peer.CancelReceive();
            RefreshTrusted();
            Feedback.Text = "已移除信任并中止活动连接。对端已保存的副本仍由对端保留。";
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Feedback.Text = "无法保存可信设备变更。";
        }
    }

    private async void EndSession(object? sender, EventArgs e)
    {
        trust.ClearPending();
        peer.ConfirmCode = null;
        active.Cancel();
        session.DiscoveryChanged -= RefreshDiscovery;
        session.TrustChanged -= TrustedChanged;
        session.Feedback -= ShowFeedback;
        session.Link -= ShowLink;
        session.Progress -= ReportProgress;
        try
        {
            await operation;
        }
        catch (Exception error) when (IsConnectionError(error)) { }
        finally
        {
            active.Dispose();
        }
    }

    private static bool IsConnectionError(Exception error) => error is FormatException or SocketException or
        IOException or OperationCanceledException or AuthenticationException or UnauthorizedAccessException or
        ObjectDisposedException;
}
