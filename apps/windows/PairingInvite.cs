using System.Globalization;
using System.Net;

namespace LanShelf.Windows;

internal sealed record PairingInvite(IPAddress Address, string Fingerprint)
{
    private const string Prefix = "lanshelf://pair/2/";

    public override string ToString() => $"{Prefix}{Address}/{ValidationPeer.Port}/{Fingerprint}";

    public static PairingInvite Parse(string content)
    {
        if (content.Length > 128 || !content.StartsWith(Prefix, StringComparison.Ordinal))
            throw new FormatException("这不是支持的 LanShelf 配对二维码。");
        var parts = content[Prefix.Length..].Split('/');
        if (parts is not [var ip, var port, var pin] ||
            port != ValidationPeer.Port.ToString(CultureInfo.InvariantCulture) ||
            pin.Length != 64 || !pin.All(Uri.IsHexDigit))
            throw new FormatException("配对二维码的内容无效。");
        var address = ValidationPeer.ParseAddress(ip);
        if (ip != address.ToString())
            throw new FormatException("配对二维码的地址格式无效。");
        return new PairingInvite(address, pin.ToUpperInvariant());
    }
}
