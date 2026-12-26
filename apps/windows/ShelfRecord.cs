using System.IO;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;

namespace LanShelf.Windows;

internal sealed record ShelfRecord(string Body, string Certificate, string Signature,
    string? DeleteCertificate = null, string? DeleteSignature = null)
{
    internal const int MaxWire = 28_000;
    internal const long MaximumFileSize = 1_000_000_000;
    internal static readonly UTF8Encoding Utf8 = new(false, true);
    internal bool Deleted => DeleteSignature is not null;
    internal record Metadata(string Nonce, string Origin, string[] Audience, string Kind,
        string Name, string Mime, long Size, string Hash, long Created, long Expires);
    internal record Checked(string Id, Metadata Data, ShelfRecord Record);

    internal static ShelfRecord Create(Metadata data, X509Certificate2 identity)
    {
        var body = JsonSerializer.SerializeToUtf8Bytes(data);
        return new ShelfRecord(Convert.ToBase64String(body), Convert.ToBase64String(identity.RawData),
            Sign(body, identity));
    }

    internal ShelfRecord Remove(string id, X509Certificate2 identity) => this with
    {
        DeleteCertificate = Convert.ToBase64String(identity.RawData),
        DeleteSignature = Sign(DeleteMessage(id), identity)
    };

    internal string Encode() => JsonSerializer.Serialize(this);

    internal static Checked Read(string json)
    {
        try
        {
            var record = JsonSerializer.Deserialize<ShelfRecord>(json)
                ?? throw new IOException("同步条目为空。");
            var body = Decode(record.Body, 12_000);
            var id = Convert.ToHexString(SHA256.HashData(body));
            var data = JsonSerializer.Deserialize<Metadata>(body) ?? throw new IOException("同步元数据为空。");
            if (data is not { Nonce.Length: 32, Audience.Length: <= 129, Name.Length: > 0, Mime.Length: > 0 and <= 120 }
                || !IsHex(data.Nonce, 32) || !IsHex(data.Hash, 64) || !IsHex(data.Origin, 64)
                || data.Audience.Any(pin => !IsHex(pin, 64)) || data.Audience.Distinct().Count() != data.Audience.Length
                || !data.Audience.Contains(data.Origin) || data.Created < 0 || data.Expires <= data.Created
                || data.Expires != 253402300799999L && data.Expires - data.Created > 30L * 24 * 60 * 60 * 1000
                || data.Kind is not ("file" or "image" or "text" or "link") || data.Size < 0 || data.Size > MaximumFileSize
                || data.Kind is ("text" or "link") && data.Size > 256 * 1024
                || data.Mime.Any(c => c < '!' || c > '~') || Utf8.GetByteCount(data.Name) > 720)
                throw new IOException("同步元数据无效。");
            LocalShelf.ValidateName(data.Name);
            if (Verify(body, record.Certificate, record.Signature) != data.Origin)
                throw new IOException("同步条目来源签名不匹配。");
            if (record.Deleted)
            {
                var signer = Verify(DeleteMessage(id), record.DeleteCertificate, record.DeleteSignature);
                if (!data.Audience.Contains(signer))
                    throw new IOException("删除操作未经授权。");
            }
            else if (record.DeleteCertificate is not null)
                throw new IOException("删除签名缺失。");
            return new Checked(id, data, record);
        }
        catch (Exception error) when (error is FormatException or JsonException or CryptographicException or ArgumentException)
        {
            throw new IOException("同步记录的编码或签名无效。", error);
        }
    }

    internal static bool IsHex(string? value, int length) => value?.Length == length &&
        value.All(c => c is >= '0' and <= '9' or >= 'A' and <= 'F');

    private static byte[] DeleteMessage(string id) => Utf8.GetBytes("LanShelf-3-delete:" + id);

    private static byte[] Decode(string? text, int maximum)
    {
        if (text is null || text.Length > ((maximum + 2) / 3) * 4)
            throw new IOException("签名字段过长或缺失。");
        var bytes = Convert.FromBase64String(text);
        if (bytes.Length == 0 || bytes.Length > maximum)
            throw new IOException("签名字段大小无效。");
        return bytes;
    }

    private static string Sign(byte[] data, X509Certificate2 identity)
    {
        using var key = identity.GetECDsaPrivateKey() ?? throw new CryptographicException("本机签名密钥不可用。");
        return Convert.ToBase64String(key.SignData(data, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence));
    }

    private static string Verify(byte[] data, string? certificate, string? signature)
    {
        using var signer = X509CertificateLoader.LoadCertificate(Decode(certificate, 4096));
        using var key = signer.GetECDsaPublicKey();
        if (key?.KeySize != 256 || !key.VerifyData(data, Decode(signature, 80), HashAlgorithmName.SHA256,
                DSASignatureFormat.Rfc3279DerSequence))
            throw new IOException("同步签名无效。");
        return signer.GetCertHashString(HashAlgorithmName.SHA256);
    }
}
