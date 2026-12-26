using System.Buffers.Binary;
using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace LanShelf.Windows;

public readonly record struct TransferProgress(long Bytes, long Total, TimeSpan Elapsed);

public sealed class ValidationPeer : IDisposable
{
    public static int Port { get; internal set; } = 48234;
    private const uint LegacyFileRequest = 0x4C535631;
    private const uint FileRequest = 0x4C534632;
    private const uint VerifiedPair = 0x4C535034;
    internal Func<string, Task<bool>>? ConfirmCode { get; set; }
    internal bool RequireCode { get; init; }
    private const uint PairRequest = 0x4C535032;
    private const uint PingRequest = 0x4C534832;
    private const uint CatalogRequest = 0x4C534333;
    private const uint ReplicaRequest = 0x4C534733;
    private const uint ShelfChangedRequest = 0x4C534E33;
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private readonly X509Certificate2 identity;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string,byte> downloads = new();
    private readonly object connections = new();
    private TcpClient? receiving;
    private CancellationTokenSource? receivingCancellation;

    public ValidationPeer() : this(CreateIdentity()) { }

    public ValidationPeer(string networkDirectory) : this(DeviceIdentity.Open(networkDirectory)) { }

    private ValidationPeer(X509Certificate2 certificate) => identity = certificate;

    public string Fingerprint => identity.GetCertHashString(HashAlgorithmName.SHA256);

    public static byte[] ParseFingerprint(string value)
    {
        var normalized = value.Replace(":", "", StringComparison.Ordinal).Trim();
        if (normalized.Length != 64)
            throw new FormatException("设备指纹应为 64 位十六进制字符。");
        return Convert.FromHexString(normalized);
    }

    public static IPAddress ParseAddress(string value)
    {
        if (!IPAddress.TryParse(value.Trim(), out var address) || address.AddressFamily != AddressFamily.InterNetwork)
            throw new FormatException("请输入对端的局域网 IPv4 地址。");
        if (IsLocalEndpoint(address))
            return address;
        throw new FormatException("请输入私有 IPv4 地址或本机直连网段内的 IPv4 地址。");
    }

    private static bool IsLocalEndpoint(IPAddress address)
    {
        if (address.AddressFamily != AddressFamily.InterNetwork)
            return false;
        var bytes = address.GetAddressBytes();
        if (bytes[0] is 10 or 127 || bytes[0] == 192 && bytes[1] == 168 ||
            bytes[0] == 172 && bytes[1] is >= 16 and <= 31 || bytes[0] == 169 && bytes[1] == 254)
            return true;
        if (bytes[0] is 0 or >= 224)
            return false;
        return NetworkInterface.GetAllNetworkInterfaces()
            .Where(network => network.OperationalStatus == OperationalStatus.Up &&
                network.NetworkInterfaceType is NetworkInterfaceType.Ethernet or NetworkInterfaceType.Wireless80211)
            .SelectMany(network => network.GetIPProperties().UnicastAddresses)
            .Any(local => local.Address.AddressFamily == AddressFamily.InterNetwork &&
                local.PrefixLength is > 0 and < 32 &&
                new IPNetwork(local.Address, local.PrefixLength).Contains(address));
    }

    public Task ListenAsync(byte[] approvedPeer, LocalShelf shelf, Action<ShelfFile> received,
        Action<string> failure, CancellationToken cancellationToken, Action started) =>
        ListenAsync(null, pin => pin == Convert.ToHexString(approvedPeer), shelf, received, failure,
            cancellationToken, started, null, null, null, Port, null);

    public Task ListenAsync(PeerTrust trust, LocalShelf shelf, Action<ShelfFile> received,
        Action<string> failure, CancellationToken cancellationToken, Action started, Action authorized,
        IProgress<TransferProgress>? progress = null) =>
        ListenWithShelfAsync(trust, shelf, received, failure, cancellationToken, started, authorized, progress);

    internal SharedShelf OpenSharedShelf(LocalShelf shelf, PeerTrust trust, Func<long>? clock = null,
        long capacity = 2_000_000_000) => new(shelf.SharedDirectory, identity, trust, clock, capacity);

    internal Task ListenWithShelfAsync(PeerTrust trust, LocalShelf shelf, Action<ShelfFile> received,
        Action<string> failure, CancellationToken token, Action started, Action authorized,
        IProgress<TransferProgress>? progress, SharedShelf? shared = null, int port = 0, Action<string>? syncHint = null) =>
        ListenAsync(trust, trust.MayAuthenticate, shelf, received, failure, token, started, authorized, progress,
            shared, port, syncHint);

    private async Task ListenAsync(PeerTrust? trust, Func<string, bool> authenticate, LocalShelf shelf,
        Action<ShelfFile> received, Action<string> failure, CancellationToken cancellationToken, Action started,
        Action? authorized, IProgress<TransferProgress>? progress, SharedShelf? shared, int port, Action<string>? syncHint)
    {
        var listener = new TcpListener(IPAddress.Any, port == 0 ? Port : port);
        listener.Start(2);
        started();
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                using var client = await listener.AcceptTcpClientAsync(cancellationToken);
                if (client.Client.RemoteEndPoint is not IPEndPoint remote || !IsLocalEndpoint(remote.Address))
                    continue;
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeout.CancelAfter(TimeSpan.FromMinutes(2));
                lock (connections)
                {
                    receiving = client;
                    receivingCancellation = timeout;
                }
                try
                {
                    using var tls = new SslStream(client.GetStream());
                    await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
                    {
                        ServerCertificate = identity,
                        ClientCertificateRequired = true,
                        EnabledSslProtocols = SslProtocols.Tls13,
                        AllowTlsResume = false,
                        RemoteCertificateValidationCallback = (_, certificate, _, _) =>
                            FingerprintOf(certificate) is { } pin && authenticate(pin)
                    }, timeout.Token);

                    var pin = FingerprintOf(tls.RemoteCertificate);
                    if (pin is null || !authenticate(pin))
                        throw new AuthenticationException("设备未授权。");
                    var command = new byte[4];
                    await tls.ReadExactlyAsync(command, timeout.Token);
                    var operation = BinaryPrimitives.ReadUInt32BigEndian(command);
                    if (operation is PairRequest or VerifiedPair && trust is not null)
                    {
                        if (operation == VerifiedPair)
                        {
                            if (!trust.Pending(pin) || ConfirmCode is not { } approve)
                                throw new AuthenticationException("未开启本次配对。");
                            uint code = (uint)RandomNumberGenerator.GetInt32(100000, 1000000);
                            await WriteNumber(tls, code, timeout.Token);
                            if (!await approve(code.ToString(System.Globalization.CultureInfo.InvariantCulture)).WaitAsync(timeout.Token))
                                throw new AuthenticationException("配对未确认。");
                            await RequireAcknowledgement(tls, timeout.Token);
                        }
                        else if (RequireCode)
                            throw new AuthenticationException("请将两端升级至支持确认码的版本。");
                        trust.Confirm(pin, remote.Address);
                        authorized?.Invoke();
                    }
                    else
                    {
                        if (trust is not null && !trust.IsTrusted(pin))
                            throw new AuthenticationException("设备尚未完成双端配对。");
                        if (operation is FileRequest or LegacyFileRequest)
                        {
                            string? key = null;
                            if (operation == FileRequest)
                            {
                                var transferId = new byte[16];
                                await tls.ReadExactlyAsync(transferId, timeout.Token);
                                key = $"{pin}-{Convert.ToHexString(transferId)}";
                            }
                            var file = await ReadFileAsync(tls, shelf, timeout.Token, progress, key,
                                trust is null ? null : publish => trust.CommitTrusted(pin, publish));
                            if (file is null)
                                continue;
                            received(file);
                        }
                        else if (shared is not null && operation is CatalogRequest or ReplicaRequest)
                        {
                            await ServeShelfAsync(shared, pin, operation, tls, timeout.Token);
                            continue;
                        }
                        else if (shared is not null && operation == ShelfChangedRequest)
                        {
                            trust!.CommitTrusted(pin, () => syncHint?.Invoke(pin));
                        }
                        else if (operation != PingRequest)
                        {
                            throw new IOException("协议命令不兼容。");
                        }
                    }
                    await tls.WriteAsync(new byte[] { 1 }, timeout.Token);
                }
                catch (Exception error) when (error is IOException or AuthenticationException or
                    OperationCanceledException or DecoderFallbackException or ObjectDisposedException or SocketException)
                {
                    if (!cancellationToken.IsCancellationRequested)
                        failure(error is AuthenticationException ? "拒绝未授权或无法认证的设备。" : "传输失败或超时。");
                }
                finally
                {
                    lock (connections)
                    {
                        receiving = null;
                        receivingCancellation = null;
                    }
                }
            }
        }
        finally
        {
            listener.Stop();
        }
    }

    public async Task SendAsync(IPAddress address, byte[] approvedPeer, ShelfFile file,
        CancellationToken cancellationToken, int port = 0, IProgress<TransferProgress>? progress = null,
        Guid? transferId = null)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromMinutes(2));
        var token = timeout.Token;
        var name = Utf8.GetBytes(file.Name);
        var metadata = new byte[62];
        BinaryPrimitives.WriteUInt32BigEndian(metadata, FileRequest);
        (transferId ?? Guid.NewGuid()).TryWriteBytes(metadata.AsSpan(4, 16));
        BinaryPrimitives.WriteUInt16BigEndian(metadata.AsSpan(20), checked((ushort)name.Length));
        BinaryPrimitives.WriteInt64BigEndian(metadata.AsSpan(22), file.Size);
        Convert.FromHexString(file.Sha256).CopyTo(metadata, 30);

        await using var input = LocalShelf.OpenRead(file.Path);
        if (input.Length != file.Size)
            throw new IOException("本地文件长度已变化。");
        using var client = new TcpClient(AddressFamily.InterNetwork);
        using var tls = await ConnectAsync(client, address, port, approvedPeer, token);
        await tls.WriteAsync(metadata, token);
        await tls.WriteAsync(name, token);
        var headerReply = new byte[1];
        await tls.ReadExactlyAsync(headerReply, token);
        if (headerReply[0] == 2)
            return;
        if (headerReply[0] != 1)
            throw new IOException("对端未接受文件元数据。");
        var buffer = new byte[128 * 1024];
        var started = System.Diagnostics.Stopwatch.StartNew();
        long transferred = 0;
        for (int count; (count = await input.ReadAsync(buffer, token)) != 0;)
        {
            await tls.WriteAsync(buffer.AsMemory(0, count), token);
            transferred += count;
            progress?.Report(new TransferProgress(transferred, file.Size, started.Elapsed));
        }
        await RequireAcknowledgement(tls, token);
    }

    public async Task PairAsync(IPAddress address, string pin, PeerTrust trust, CancellationToken cancellationToken,
        int port = 0)
    {
        if (!trust.MayAuthenticate(pin))
            throw new AuthenticationException("请先核对并授权对端指纹。");
        if (ConfirmCode is { } approve)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(90));
            var token = timeout.Token;
            using var client = new TcpClient(AddressFamily.InterNetwork);
            using var tls = await ConnectAsync(client, address, port, ParseFingerprint(pin), token);
            await WriteNumber(tls, VerifiedPair, token);
            var code = await ReadNumber(tls, token);
            if (code is < 100000 or > 999999 ||
                !await approve(code.ToString(System.Globalization.CultureInfo.InvariantCulture)).WaitAsync(token))
                throw new AuthenticationException("配对未确认。");
            await tls.WriteAsync(new byte[] { 1 }, token);
            await RequireAcknowledgement(tls, token);
        }
        else if (RequireCode)
            throw new AuthenticationException("请重新打开配对界面。");
        else
            await SendCommandAsync(address, ParseFingerprint(pin), PairRequest, cancellationToken, port);
        trust.Confirm(pin, address);
    }

    public Task CheckAsync(IPAddress address, byte[] pin, CancellationToken cancellationToken, int port = 0) =>
        SendCommandAsync(address, pin, PingRequest, cancellationToken, port);

    internal Task NotifySyncAsync(IPAddress address, string pin, CancellationToken token, int port = 0) =>
        SendCommandAsync(address, ParseFingerprint(pin), ShelfChangedRequest, token, port);

    internal async Task SyncAsync(IPAddress address, string pin, SharedShelf shelf, CancellationToken token,
        int port = 0, IProgress<TransferProgress>? progress = null,long createdSince=0)
    {
        var cursor = "";
        Exception? failedItem = null;
        for (var page = 0; page <= SharedShelf.MaxRows / SharedShelf.PageSize; page++)
        {
            var (next, records) = await ReadCatalogAsync(address, pin, shelf, cursor, port, token);
            foreach (var (record, available) in records.OrderByDescending(row => row.Record.Record.Deleted))
            {
                try
                {
                    if (record.Record.Deleted) shelf.Accept(record,pin,available);
                    else if (record.Data.Created >= createdSince && downloads.TryAdd(record.Data.Hash,0))
                    {
                        try
                        {
                            if (shelf.Accept(record, pin, available))
                                await DownloadAsync(address, pin, shelf, record, port, token, progress);
                        }
                        finally { downloads.TryRemove(record.Data.Hash,out _); }
                    }
                }
                catch (Exception error) when (!token.IsCancellationRequested && error is IOException or SocketException or OperationCanceledException)
                {
                    failedItem = error;
                }
            }
            if (next.Length == 0)
            {
                if (failedItem is not null)
                    throw new IOException("部分共享副本暂未同步。", failedItem);
                return;
            }
            cursor = next;
        }
        throw new IOException("对端同步目录超过上限。");
    }

    private async Task<(string Next, (ShelfRecord.Checked Record, bool Available)[] Records)> ReadCatalogAsync(
        IPAddress address, string pin, SharedShelf shelf, string cursor, int port, CancellationToken token)
    {
        shelf.RequireTrusted(pin);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        var active = timeout.Token;
        using var client = new TcpClient(AddressFamily.InterNetwork);
        using var tls = await ConnectAsync(client, address, port, ParseFingerprint(pin), active);
        await WriteNumber(tls, CatalogRequest, active);
        await WriteField(tls, cursor, active);
        var next = await ReadField(tls, 64, active);
        if (next.Length > 0 && (!ShelfRecord.IsHex(next, 64) || string.CompareOrdinal(next, cursor) <= 0))
            throw new IOException("无效的同步目录游标。");
        var count = await ReadNumber(tls, active);
        if (count > SharedShelf.PageSize)
            throw new IOException("对端同步目录页过大。");
        var records = new (ShelfRecord.Checked Record, bool Available)[count];
        for (var index = 0; index < records.Length; index++)
        {
            var available = await ReadNumber(tls, active);
            if (available > 1)
                throw new IOException("无效的副本状态。");
            var record = ShelfRecord.Read(await ReadField(tls, ShelfRecord.MaxWire, active));
            records[index] = (record, available == 1);
        }
        return (next, records);
    }

    private async Task DownloadAsync(IPAddress address, string pin, SharedShelf shelf, ShelfRecord.Checked record,
        int port, CancellationToken token, IProgress<TransferProgress>? progress)
    {
        shelf.RequireTrusted(pin);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromMinutes(2));
        using var client = new TcpClient(AddressFamily.InterNetwork);
        using var tls = await ConnectAsync(client, address, port, ParseFingerprint(pin), timeout.Token);
        await WriteNumber(tls, ReplicaRequest, timeout.Token);
        await WriteField(tls, record.Id, timeout.Token);
        var result = await ReadNumber(tls, timeout.Token);
        if (result == 1)
            await shelf.ReceiveAsync(record, pin, tls, timeout.Token, progress);
        else if (result != 0)
            throw new IOException("无效的副本响应。");
    }

    private static async Task ServeShelfAsync(SharedShelf shelf, string pin, uint operation, Stream tls,
        CancellationToken token)
    {
        var id = await ReadField(tls, 64, token);
        if (id.Length > 0 && !ShelfRecord.IsHex(id, 64))
            throw new IOException("无效的同步条目编号。");
        if (operation == CatalogRequest)
        {
            var page = shelf.Catalog(pin, id);
            await WriteField(tls, page.Cursor, token);
            await WriteNumber(tls, (uint)page.Records.Length, token);
            foreach (var (record, available) in page.Records)
            {
                shelf.RequireTrusted(pin);
                await WriteNumber(tls, available ? 1u : 0u, token);
                await WriteField(tls, record, token);
            }
            return;
        }
        await using var replica = shelf.OpenReplica(id, pin);
        await WriteNumber(tls, replica is null ? 0u : 1u, token);
        if (replica is null)
            return;
        var buffer = new byte[128 * 1024];
        for (int count; (count = await replica.ReadAsync(buffer, token)) > 0;)
        {
            shelf.RequireTrusted(pin);
            await tls.WriteAsync(buffer.AsMemory(0, count), token);
        }
    }

    private static async Task<uint> ReadNumber(Stream stream, CancellationToken token)
    {
        var bytes = new byte[4];
        await stream.ReadExactlyAsync(bytes, token);
        return BinaryPrimitives.ReadUInt32BigEndian(bytes);
    }

    private static Task WriteNumber(Stream stream, uint number, CancellationToken token)
    {
        var bytes = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(bytes, number);
        return stream.WriteAsync(bytes.AsMemory(), token).AsTask();
    }

    private static async Task<string> ReadField(Stream stream, int max, CancellationToken token)
    {
        var length = await ReadNumber(stream, token);
        if (length > max)
            throw new IOException("同步消息超过大小限制。");
        var bytes = new byte[length];
        await stream.ReadExactlyAsync(bytes, token);
        return Utf8.GetString(bytes);
    }

    private static async Task WriteField(Stream stream, string text, CancellationToken token)
    {
        var bytes = Utf8.GetBytes(text);
        await WriteNumber(stream, (uint)bytes.Length, token);
        await stream.WriteAsync(bytes, token);
    }

    public void CancelReceive()
    {
        lock (connections)
        {
            receivingCancellation?.Cancel();
            receiving?.Dispose();
        }
    }

    private async Task SendCommandAsync(IPAddress address, byte[] pin, uint operation,
        CancellationToken cancellationToken, int port)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(8));
        using var client = new TcpClient(AddressFamily.InterNetwork);
        using var tls = await ConnectAsync(client, address, port, pin, timeout.Token);
        var command = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(command, operation);
        await tls.WriteAsync(command, timeout.Token);
        await RequireAcknowledgement(tls, timeout.Token);
    }

    private async Task<SslStream> ConnectAsync(TcpClient client, IPAddress address, int port,
        byte[] approvedPeer, CancellationToken token)
    {
        await client.ConnectAsync(address, port == 0 ? Port : port, token);
        var tls = new SslStream(client.GetStream());
        try
        {
            await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
            {
                TargetHost = "lanshelf",
                ClientCertificates = new X509CertificateCollection { identity },
                LocalCertificateSelectionCallback = (_, _, _, _, _) => identity,
                EnabledSslProtocols = SslProtocols.Tls13,
                AllowTlsResume = false,
                RemoteCertificateValidationCallback = (_, certificate, _, _) =>
                    FingerprintOf(certificate) == Convert.ToHexString(approvedPeer)
            }, token);
            return tls;
        }
        catch
        {
            tls.Dispose();
            throw;
        }
    }

    private static async Task RequireAcknowledgement(Stream tls, CancellationToken token)
    {
        var reply = new byte[1];
        await tls.ReadExactlyAsync(reply, token);
        if (reply[0] != 1)
            throw new IOException("对端没有确认接收。");
    }

    private static async Task<ShelfFile?> ReadFileAsync(Stream tls, LocalShelf shelf, CancellationToken token,
        IProgress<TransferProgress>? progress, string? transferKey, Action<Action>? authorizePublish)
    {
        var metadata = new byte[42];
        await tls.ReadExactlyAsync(metadata, token);
        var nameLength = BinaryPrimitives.ReadUInt16BigEndian(metadata);
        if (nameLength is 0 or > 960)
            throw new IOException("文件名长度无效。");
        var size = BinaryPrimitives.ReadInt64BigEndian(metadata.AsSpan(2));
        var digest = Convert.ToHexString(metadata.AsSpan(10, 32));
        var name = new byte[nameLength];
        await tls.ReadExactlyAsync(name, token);
        var fileName = Utf8.GetString(name);
        LocalShelf.ValidateNetworkMetadata(fileName, size);
        if (transferKey is not null)
        {
            if (await shelf.AlreadyReceivedAsync(transferKey, fileName, size, digest, token))
            {
                await tls.WriteAsync(new byte[] { 2 }, token);
                return null;
            }
            await tls.WriteAsync(new byte[] { 1 }, token);
        }
        var started = System.Diagnostics.Stopwatch.StartNew();
        return await shelf.ImportStreamAsync(fileName, tls, size, digest, token,
            bytes => progress?.Report(new TransferProgress(bytes, size, started.Elapsed)), transferKey, authorizePublish);
    }

    private static string? FingerprintOf(X509Certificate? certificate)
    {
        if (certificate is null)
            return null;
        using var peer = X509CertificateLoader.LoadCertificate(certificate.GetRawCertData());
        var now = DateTime.UtcNow;
        return now >= peer.NotBefore.ToUniversalTime() && now <= peer.NotAfter.ToUniversalTime()
            ? peer.GetCertHashString(HashAlgorithmName.SHA256) : null;
    }

    private static X509Certificate2 CreateIdentity()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=lanshelf-validation", key, HashAlgorithmName.SHA256);
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
        using var generated = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddHours(-1), DateTimeOffset.UtcNow.AddDays(1));
        // Schannel needs an OS-backed key handle. The certificate owns the temporary imported key.
        var password = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        var pfx = generated.Export(X509ContentType.Pkcs12, password);
        try
        {
            return X509CertificateLoader.LoadPkcs12(pfx, password, X509KeyStorageFlags.UserKeySet);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(pfx);
        }
    }

    public void Dispose() => identity.Dispose();
}
