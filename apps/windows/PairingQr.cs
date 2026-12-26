using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using ZXing;
using ZXing.QrCode;

namespace LanShelf.Windows;

internal static class PairingQr
{
    internal static ImageSource Encode(PairingInvite invite)
    {
        var matrix = new QRCodeWriter().encode(invite.ToString(), BarcodeFormat.QR_CODE, 288, 288);
        var pixels = new byte[matrix.Width * matrix.Height];
        for (var y = 0; y < matrix.Height; y++)
            for (var x = 0; x < matrix.Width; x++)
                pixels[y * matrix.Width + x] = matrix[x, y] ? (byte)0 : byte.MaxValue;
        return BitmapSource.Create(matrix.Width, matrix.Height, 96, 96, PixelFormats.Gray8, null, pixels, matrix.Width);
    }

    internal static PairingInvite Read(string path)
    {
        using var file = File.OpenRead(path);
        if (file.Length > 20 * 1024 * 1024)
            throw new IOException("配对图片超过 20 MB。");
        var decoder = BitmapDecoder.Create(file, BitmapCreateOptions.DelayCreation, BitmapCacheOption.None);
        var frame = decoder.Frames[0];
        if ((long)frame.PixelWidth * frame.PixelHeight > 25_000_000)
            throw new IOException("配对图片分辨率过高。");
        var scale = Math.Min(1, 2048.0 / Math.Max(frame.PixelWidth, frame.PixelHeight));
        BitmapSource source = scale < 1 ? new TransformedBitmap(frame, new ScaleTransform(scale, scale)) : frame;
        var bitmap = new FormatConvertedBitmap(source, PixelFormats.Bgra32, null, 0);
        var stride = bitmap.PixelWidth * 4;
        var pixels = new byte[stride * bitmap.PixelHeight];
        bitmap.CopyPixels(pixels, stride, 0);
        var reader = new BarcodeReaderGeneric { AutoRotate = true };
        reader.Options.PossibleFormats = [BarcodeFormat.QR_CODE];
        reader.Options.TryHarder = true;
        var decoded = reader.Decode(new RGBLuminanceSource(pixels, bitmap.PixelWidth, bitmap.PixelHeight,
            RGBLuminanceSource.BitmapFormat.BGRA32));
        return PairingInvite.Parse(decoded?.Text ?? "");
    }
}
