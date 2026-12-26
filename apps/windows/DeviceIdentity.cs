using System.IO;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace LanShelf.Windows;

internal static class DeviceIdentity
{
    internal static X509Certificate2 Open(string directory)
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException();

        Directory.CreateDirectory(directory);
        var name = KeyName(directory);
        using var mutex = new Mutex(false, $"Local\\{name}");
        try
        {
            if (!mutex.WaitOne(TimeSpan.FromSeconds(5)))
                throw new IOException("另一个进程正在初始化本机身份。");
        }
        catch (AbandonedMutexException) { }

        try
        {
            var path = Path.Combine(directory, "device.cer");
            var provider = CngProvider.MicrosoftSoftwareKeyStorageProvider;
            var exists = CngKey.Exists(name, provider);
            if (File.Exists(path) && !exists)
                throw new CryptographicException("本机证书的 Windows 私钥已丢失。");
            using var key = exists ? CngKey.Open(name, provider) :
                CngKey.Create(CngAlgorithm.ECDsaP256, name, new CngKeyCreationParameters
                {
                    Provider = provider,
                    ExportPolicy = CngExportPolicies.None,
                    KeyUsage = CngKeyUsages.Signing
                });
            using var signer = new ECDsaCng(key);
            if (!File.Exists(path))
            {
                var request = new CertificateRequest("CN=LanShelf", signer, HashAlgorithmName.SHA256);
                request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
                using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1),
                    DateTimeOffset.UtcNow.AddYears(10));
                var temporary = $"{path}.{Guid.NewGuid():N}.tmp";
                try
                {
                    File.WriteAllBytes(temporary, certificate.RawData);
                    File.Move(temporary, path);
                }
                finally
                {
                    File.Delete(temporary);
                }
            }
            using var stored = X509CertificateLoader.LoadCertificateFromFile(path);
            return stored.CopyWithPrivateKey(signer);
        }
        finally
        {
            mutex.ReleaseMutex();
        }
    }

    internal static string KeyName(string directory)
    {
        var path = Path.GetFullPath(directory).TrimEnd(Path.DirectorySeparatorChar).ToUpperInvariant();
        var digest = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(path)));
        return $"LanShelf-{digest}";
    }
}
