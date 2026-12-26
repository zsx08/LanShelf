using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;

namespace LanShelf.Windows;

internal sealed record LanDevice(IPAddress Address, string Platform, string? Fingerprint, string Name = "")
{
    public string Label => $"{Name} · {Address} · {Platform}";
}

internal static class LanDiscovery
{
    private const int Port = 48235;
    private static readonly IPAddress Group = IPAddress.Parse("239.255.82.34");
    private static readonly IPEndPoint Destination = new(Group, Port);

    public static async Task RunAsync(Action<LanDevice[]> update, CancellationToken cancellationToken,
        string? fingerprint = null, string name = "Windows", string adapter = "")
    {
        var id = fingerprint ?? Guid.NewGuid().ToString("N");
        var alias = Convert.ToBase64String(Encoding.UTF8.GetBytes(name));
        var beacon = Encoding.ASCII.GetBytes(fingerprint is null ? $"LSV1 {id} Windows" :
            $"LSV3 {id} Windows {ValidationPeer.Port} LS3 {alias}");
        var devices = new Dictionary<string, (LanDevice Device, long Seen)>();
        using var socket = new UdpClient(AddressFamily.InterNetwork);
        socket.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
        socket.Client.Bind(new IPEndPoint(IPAddress.Any, Port));
        socket.Client.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastTimeToLive, 1);
        var joined = new HashSet<IPAddress>();
        var displayed = Array.Empty<LanDevice>();
        while (!cancellationToken.IsCancellationRequested)
        {
            foreach (var address in LocalAddresses(adapter))
            {
                try
                {
                    if (!joined.Contains(address))
                    {
                        socket.JoinMulticastGroup(Group, address);
                        joined.Add(address);
                    }
                    socket.Client.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastInterface,
                        address.GetAddressBytes());
                    await socket.SendAsync(beacon, Destination, cancellationToken);
                }
                catch (SocketException)
                {
                    joined.Remove(address);
                }
            }

            using var interval = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            interval.CancelAfter(TimeSpan.FromSeconds(4));
            try
            {
                while (true)
                {
                    var candidate = await socket.ReceiveAsync(interval.Token);
                    if (candidate.Buffer.Length is < 45 or > 210)
                        continue;
                    var parts = Encoding.ASCII.GetString(candidate.Buffer).Split(' ');
                    var label = "";
                    if (parts is ["LSV3", _, _, var tcp, "LS3", var encoded] && tcp == ValidationPeer.Port.ToString(System.Globalization.CultureInfo.InvariantCulture))
                    {
                        try { label = Encoding.UTF8.GetString(Convert.FromBase64String(encoded)); }
                        catch (FormatException) { continue; }
                        if (label.Length is < 1 or > 24 || label.Any(char.IsControl)) continue;
                        parts = ["LSV2",parts[1],parts[2]];
                    }
                    if (parts is not [var version, var session, var platform] ||
                        platform is not ("Windows" or "Android"))
                        continue;
                    string? pin = null;
                    if (version == "LSV2" && session.Length == 64 && session.All(Uri.IsHexDigit))
                        pin = session.ToUpperInvariant();
                    else if (version != "LSV1" || !Guid.TryParseExact(session, "N", out _))
                        continue;
                    if ((pin ?? session) == id)
                        continue;
                    if (devices.Count < 64 || devices.ContainsKey(session))
                        devices[session] = (new LanDevice(candidate.RemoteEndPoint.Address, platform, pin,label),
                            Environment.TickCount64);
                }
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { }

            foreach (var session in devices.Where(pair => Environment.TickCount64 - pair.Value.Seen >= 14_000)
                .Select(pair => pair.Key).ToArray())
                devices.Remove(session);
            var discovered = devices.Values.Select(device => device.Device).Distinct().OrderBy(device => device.Label)
                .ThenBy(device => device.Fingerprint).ToArray();
            if (!displayed.SequenceEqual(discovered))
            {
                displayed = discovered;
                update(discovered);
            }
        }
    }

    private static IEnumerable<IPAddress> LocalAddresses(string selected) =>
        NetworkInterface.GetAllNetworkInterfaces()
            .Where(adapter => (selected.Length==0 || adapter.Id==selected) && adapter.OperationalStatus == OperationalStatus.Up && adapter.SupportsMulticast &&
                adapter.NetworkInterfaceType is NetworkInterfaceType.Ethernet or NetworkInterfaceType.Wireless80211)
            .SelectMany(adapter => adapter.GetIPProperties().UnicastAddresses)
            .Where(address => address.Address.AddressFamily == AddressFamily.InterNetwork)
            .Select(address => address.Address);
}
