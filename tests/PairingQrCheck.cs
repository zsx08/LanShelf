using LanShelf.Windows;
using System.IO;
using System.Windows.Media.Imaging;

internal static class PairingQrCheck
{
    internal const string Sample = "lanshelf://pair/2/192.168.50.2/48234/" +
        "A1B2C3D4E5F60123456789ABCDEF0000A1B2C3D4E5F60123456789ABCDEF0000";

    internal static void Run(string operation, string path)
    {
        if (operation == "write")
        {
            Write(PairingInvite.Parse(Sample), path);
            return;
        }
        if (operation == "inspect")
        {
            Console.WriteLine(PairingQr.Read(path));
            return;
        }
        if (operation != "read")
            throw new ArgumentException("Unknown QR test operation.");
        if (PairingQr.Read(path).ToString() != Sample)
            throw new InvalidOperationException("Windows decoded a different pairing invite.");
        Reject(Sample.Replace("/48234/", "/48235/"));
        Reject(Sample.Replace("/192.168.50.2/", "/192.168.050.2/"));
        Reject(Sample.Replace("lanshelf:", "https:"));
        Reject(Sample + "?extra=value");
        Console.WriteLine("PASS Windows decoded the QR invite and rejected malformed pairing fields.");
    }

    internal static void Write(PairingInvite invite, string path)
    {
        var image = (BitmapSource)PairingQr.Encode(invite);
        var png = new PngBitmapEncoder();
        png.Frames.Add(BitmapFrame.Create(image));
        using var file = File.Create(path);
        png.Save(file);
    }

    private static void Reject(string value)
    {
        try
        {
            PairingInvite.Parse(value);
        }
        catch (FormatException)
        {
            return;
        }
        throw new InvalidOperationException("A malformed QR invite was accepted.");
    }
}
