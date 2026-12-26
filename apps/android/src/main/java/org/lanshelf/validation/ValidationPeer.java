package org.lanshelf.validation;

import android.net.ssl.SSLSockets;
import android.content.Context;
import android.security.keystore.KeyGenParameterSpec;
import android.security.keystore.KeyProperties;
import android.os.SystemClock;

import org.json.JSONException;
import org.json.JSONObject;

import java.io.DataInputStream;
import java.io.DataOutputStream;
import java.io.IOException;
import java.io.InputStream;
import java.net.InetAddress;
import java.net.InetSocketAddress;
import java.net.InterfaceAddress;
import java.net.NetworkInterface;
import java.net.Socket;
import java.net.SocketException;
import java.nio.ByteBuffer;
import java.nio.charset.StandardCharsets;
import java.nio.file.Files;
import java.security.GeneralSecurityException;
import java.security.KeyPairGenerator;
import java.security.KeyStore;
import java.security.Principal;
import java.security.PrivateKey;
import java.security.cert.CertificateException;
import java.security.cert.X509Certificate;
import java.security.spec.ECGenParameterSpec;
import java.util.Collections;
import java.util.ArrayList;
import java.util.List;
import java.util.UUID;
import java.util.function.Consumer;
import java.util.function.Predicate;

import javax.net.ssl.KeyManager;
import javax.net.ssl.SSLContext;
import javax.net.ssl.SSLException;
import javax.net.ssl.SSLHandshakeException;
import javax.net.ssl.SSLServerSocket;
import javax.net.ssl.SSLSocket;
import javax.net.ssl.TrustManager;
import javax.net.ssl.X509KeyManager;
import javax.net.ssl.X509TrustManager;

final class ValidationPeer {
    static int PORT = PairingInvite.PORT;
    private static final int LEGACY_FILE_REQUEST = 0x4c535631;
    private static final int FILE_REQUEST = 0x4c534632;
    private static final int PAIR_REQUEST = 0x4c535034;
    volatile java.util.function.Predicate<String> confirmCode;
    private static final int PING_REQUEST = 0x4c534832;
    private static final int CATALOG_REQUEST = 0x4c534333;
    private static final int REPLICA_REQUEST = 0x4c534733;
    private static final int SHELF_CHANGED_REQUEST = 0x4c534e33;
    private final String KEY_ALIAS = "lanshelf-validation-peer-v2"+ShelfApp.generation;
    private final KeyStore identity;
    private final X509Certificate certificate;
    private SSLServerSocket server;
    private SSLSocket inbound;
    private SSLSocket outbound;
    private SSLSocket syncing;
    private boolean closed;
    private long transferEpoch;

    ValidationPeer() throws GeneralSecurityException, IOException {
        identity = KeyStore.getInstance("AndroidKeyStore");
        identity.load(null);
        if (!identity.containsAlias(KEY_ALIAS)) {
            KeyPairGenerator key = KeyPairGenerator.getInstance(KeyProperties.KEY_ALGORITHM_EC, "AndroidKeyStore");
            key.initialize(new KeyGenParameterSpec.Builder(KEY_ALIAS, KeyProperties.PURPOSE_SIGN |
                    KeyProperties.PURPOSE_VERIFY)
                    .setAlgorithmParameterSpec(new ECGenParameterSpec("secp256r1"))
                    // Conscrypt passes the TLS transcript digest to Android Keystore for ECDSA.
                    .setDigests(KeyProperties.DIGEST_NONE, KeyProperties.DIGEST_SHA256)
                    .build());
            key.generateKeyPair();
        }
        certificate = (X509Certificate) identity.getCertificate(KEY_ALIAS);
        if (certificate == null) {
            throw new GeneralSecurityException("无法加载本机证书和签名密钥。");
        }
    }

    String fingerprint() throws GeneralSecurityException {
        return LocalShelf.hex(LocalShelf.sha256().digest(certificate.getEncoded()));
    }

    SharedShelf openSharedShelf(Context context, PeerTrust trust) throws GeneralSecurityException, IOException {
        return new SharedShelf(context, trust, certificate, (PrivateKey) identity.getKey(KEY_ALIAS, null), fingerprint());
    }

    void listen(PeerTrust trust, LocalShelf shelf, Runnable listening, Runnable received, Runnable authorized,
                Consumer<String> error, Consumer<TransferProgress> progress, SharedShelf shared, Consumer<String> syncHint)
            throws GeneralSecurityException, IOException {
        try (SSLServerSocket socket = (SSLServerSocket) tls(trust::mayAuthenticate)
                .getServerSocketFactory().createServerSocket()) {
            socket.setEnabledProtocols(new String[]{"TLSv1.3"});
            socket.setNeedClientAuth(true);
            synchronized (this) {
                requireOpen();
                socket.setReuseAddress(true);
                socket.bind(new InetSocketAddress("0.0.0.0", PORT), 2);
                server = socket;
            }
            listening.run();
            while (!socket.isClosed()) {
                try (SSLSocket client = (SSLSocket) socket.accept()) {
                    if (!isLocalEndpoint(client.getInetAddress())) {
                        continue;
                    }
                    synchronized (this) {
                        if (socket.isClosed()) {
                            return;
                        }
                        inbound = client;
                    }
                    client.setSoTimeout(30_000);
                    SSLSockets.setUseSessionTickets(client, false);
                    client.startHandshake();
                    String pin = LocalShelf.hex(LocalShelf.sha256().digest(client.getSession().getPeerCertificates()[0]
                            .getEncoded()));
                    if (!trust.mayAuthenticate(pin)) {
                        throw new SSLHandshakeException("设备未授权。");
                    }
                    DataInputStream input = new DataInputStream(client.getInputStream());
                    int operation = input.readInt();
                    if (operation == PAIR_REQUEST) {
                        java.util.function.Predicate<String> confirm=confirmCode;
                        if (confirm==null || !trust.isPending(pin)) throw new IOException("未开启本次配对");
                        client.setSoTimeout(90000);
                        int code=100000+new java.security.SecureRandom().nextInt(900000);
                        DataOutputStream output=new DataOutputStream(client.getOutputStream());
                        output.writeInt(code);
                        output.flush();
                        if (!confirm.test(Integer.toString(code)) || input.read()!=1) throw new IOException("配对未确认");
                        trust.confirm(pin, client.getInetAddress());
                        authorized.run();
                    } else {
                        if (!trust.isTrusted(pin)) {
                            throw new SSLHandshakeException("设备尚未完成双端配对。");
                        }
                        if (operation == FILE_REQUEST || operation == LEGACY_FILE_REQUEST) {
                            String key = null;
                            if (operation == FILE_REQUEST) {
                                byte[] transferId = new byte[16];
                                input.readFully(transferId);
                                key = pin + "-" + LocalShelf.hex(transferId);
                            }
                            if (!readFile(input, client.getOutputStream(), shelf, key, progress,
                                    trust, pin, client)) {
                                continue;
                            }
                            received.run();
                        } else if (operation == CATALOG_REQUEST || operation == REPLICA_REQUEST) {
                            serveShelf(shared, pin, operation, input, new DataOutputStream(client.getOutputStream()));
                            continue;
                        } else if (operation == SHELF_CHANGED_REQUEST) {
                            trust.commitTrusted(pin, () -> syncHint.accept(pin));
                        } else if (operation != PING_REQUEST) {
                            throw new IOException("协议命令不兼容。");
                        }
                    }
                    client.getOutputStream().write(1);
                } catch (SSLException failure) {
                    error.accept("拒绝未授权或无法认证的设备。");
                } catch (IOException | JSONException | GeneralSecurityException failure) {
                    if (!socket.isClosed()) {
                        error.accept("接收失败。文件未完整写入或连接已中断。");
                    }
                } finally {
                    synchronized (this) {
                        inbound = null;
                    }
                }
            }
        } finally {
            synchronized (this) {
                server = null;
            }
        }
    }

    void send(InetAddress address, String pin, LocalShelf shelf, JSONObject entry,
              UUID transferId, long epoch, Consumer<TransferProgress> progress)
            throws IOException, GeneralSecurityException, JSONException {
        try (SSLSocket socket = connect(address, pin, epoch)) {
            try (InputStream input = Files.newInputStream(shelf.payload(entry))) {
                DataOutputStream output = new DataOutputStream(socket.getOutputStream());
                byte[] name = entry.getString("name").getBytes(StandardCharsets.UTF_8);
                output.writeInt(FILE_REQUEST);
                output.writeLong(transferId.getMostSignificantBits());
                output.writeLong(transferId.getLeastSignificantBits());
                output.writeShort(name.length);
                long size = entry.getLong("size");
                output.writeLong(size);
                output.write(decodeFingerprint(entry.getString("sha256")));
                output.write(name);
                output.flush();
                int initial = socket.getInputStream().read();
                if (initial == 2) {
                    return;
                }
                if (initial != 1) {
                    throw new IOException("对端未接受文件元数据。");
                }
                byte[] buffer = new byte[128 * 1024];
                long started = SystemClock.elapsedRealtime();
                for (long total = 0; total < size;) {
                    int count = input.read(buffer, 0, (int) Math.min(size - total, buffer.length));
                    if (count == -1) {
                        throw new IOException("本地文件不完整。");
                    }
                    output.write(buffer, 0, count);
                    total += count;
                    progress.accept(new TransferProgress(total, size, started));
                }
                output.flush();
                if (socket.getInputStream().read() != 1) {
                    throw new IOException("对端没有确认接收。");
                }
            }
        } finally {
            synchronized (this) {
                outbound = null;
            }
        }
    }

    void pair(InetAddress address, String pin, PeerTrust trust, long epoch)
            throws IOException, GeneralSecurityException, JSONException {
        if (!trust.mayAuthenticate(pin)) {
            throw new SSLHandshakeException("请先核对并授权对端指纹。");
        }
        try {
            try (SSLSocket socket=connect(address,pin,epoch)) {
                socket.setSoTimeout(90000);
                DataOutputStream output=new DataOutputStream(socket.getOutputStream());
                output.writeInt(PAIR_REQUEST);
                output.flush();
                DataInputStream input=new DataInputStream(socket.getInputStream());
                int code=input.readInt();
                java.util.function.Predicate<String> confirm=confirmCode;
                if (code<100000 || code>999999 || confirm==null || !confirm.test(Integer.toString(code)))
                    throw new IOException("配对未确认");
                output.write(1);
                output.flush();
                if (input.read()!=1) throw new IOException("对端未确认");
            }
            trust.confirm(pin, address);
        } finally {
            synchronized (this) {
                outbound = null;
            }
        }
    }

    void check(InetAddress address, String pin) throws IOException, GeneralSecurityException {
        command(address, pin, PING_REQUEST, -1);
    }

    void notifySync(InetAddress address, String pin) throws IOException, GeneralSecurityException {
        command(address, pin, SHELF_CHANGED_REQUEST, -1);
    }

    void sync(InetAddress address, String pin, SharedShelf shelf, Consumer<TransferProgress> progress)
            throws IOException, GeneralSecurityException, JSONException {
        String cursor = "";
        Exception failedItem = null;
        for (int page = 0; page <= SharedShelf.MAX_ROWS / SharedShelf.PAGE; page++) {
            shelf.requireTrusted(pin);
            List<ShelfRecord> records = new ArrayList<>();
            List<Boolean> available = new ArrayList<>();
            String next;
            try (SSLSocket socket = connect(address, pin, -2)) {
                DataOutputStream output = new DataOutputStream(socket.getOutputStream());
                DataInputStream input = new DataInputStream(socket.getInputStream());
                output.writeInt(CATALOG_REQUEST);
                writeField(output, cursor);
                next = readField(input, 64);
                if (!next.isEmpty() && (!ShelfRecord.isHex(next, 64) || next.compareTo(cursor) <= 0)) {
                    throw new IOException("无效的同步目录游标。");
                }
                int count = input.readInt();
                if (count < 0 || count > SharedShelf.PAGE) {
                    throw new IOException("同步目录页过大。");
                }
                for (int index = 0; index < count; index++) {
                    int state = input.readInt();
                    if (state != 0 && state != 1) {
                        throw new IOException("无效的副本状态。");
                    }
                    records.add(new ShelfRecord(readField(input, ShelfRecord.MAX_WIRE)));
                    available.add(state == 1);
                }
            }
            for (ShelfRecord item : records) {
                if (item.deleted) {
                    shelf.accept(item, pin, false);
                }
            }
            for (int index = 0; index < records.size(); index++) {
                ShelfRecord item = records.get(index);
                try {
                    if (!item.deleted && shelf.accept(item, pin, available.get(index))) {
                        download(address, pin, shelf, item, progress);
                    }
                } catch (IOException | GeneralSecurityException failure) {
                    failedItem = failure;
                }
            }
            if (next.isEmpty()) {
                if (failedItem != null) {
                    throw new IOException("部分共享副本暂未同步。", failedItem);
                }
                return;
            }
            cursor = next;
        }
        throw new IOException("对端同步目录超过上限。");
    }

    private void download(InetAddress address, String pin, SharedShelf shelf, ShelfRecord item,
                          Consumer<TransferProgress> progress) throws IOException, GeneralSecurityException {
        shelf.requireTrusted(pin);
        try (SSLSocket socket = connect(address, pin, -2)) {
            DataOutputStream output = new DataOutputStream(socket.getOutputStream());
            DataInputStream input = new DataInputStream(socket.getInputStream());
            output.writeInt(REPLICA_REQUEST);
            writeField(output, item.id);
            int result = input.readInt();
            if (result == 1) {
                shelf.receive(item, pin, input, progress);
            } else if (result != 0) {
                throw new IOException("无效的副本响应。");
            }
        }
    }

    private static void serveShelf(SharedShelf shelf, String pin, int operation, DataInputStream input,
                                   DataOutputStream output) throws IOException, GeneralSecurityException, JSONException {
        String id = readField(input, 64);
        if (!id.isEmpty() && !ShelfRecord.isHex(id, 64)) {
            throw new IOException("无效的同步条目编号。");
        }
        if (operation == CATALOG_REQUEST) {
            SharedShelf.Page page = shelf.catalog(pin, id);
            writeField(output, page.next);
            output.writeInt(page.records.size());
            for (SharedShelf.Listing listing : page.records) {
                shelf.requireTrusted(pin);
                output.writeInt(listing.available ? 1 : 0);
                writeField(output, listing.wire);
            }
        } else {
            try (InputStream replica = shelf.openReplica(id, pin)) {
                output.writeInt(replica == null ? 0 : 1);
                if (replica != null) {
                    byte[] buffer = new byte[128 * 1024];
                    int count;
                    while ((count = replica.read(buffer)) != -1) {
                        shelf.requireTrusted(pin);
                        output.write(buffer, 0, count);
                    }
                }
            }
        }
    }

    private static String readField(DataInputStream input, int maximum) throws IOException {
        int size = input.readInt();
        if (size < 0 || size > maximum) {
            throw new IOException("同步消息超过大小限制。");
        }
        byte[] bytes = new byte[size];
        input.readFully(bytes);
        return StandardCharsets.UTF_8.newDecoder().decode(ByteBuffer.wrap(bytes)).toString();
    }

    private static void writeField(DataOutputStream output, String text) throws IOException {
        byte[] bytes = text.getBytes(StandardCharsets.UTF_8);
        output.writeInt(bytes.length);
        output.write(bytes);
    }

    private void command(InetAddress address, String pin, int operation, long epoch)
            throws IOException, GeneralSecurityException {
        try (SSLSocket socket = connect(address, pin, epoch)) {
            DataOutputStream output = new DataOutputStream(socket.getOutputStream());
            output.writeInt(operation);
            output.flush();
            if (socket.getInputStream().read() != 1) {
                throw new IOException("对端没有确认命令。");
            }
        }
    }

    private SSLSocket connect(InetAddress address, String pin, long epoch)
            throws IOException, GeneralSecurityException {
        boolean track = epoch >= 0;
        boolean sync = epoch == -2;
        SSLSocket socket = (SSLSocket) tls(pin::equals).getSocketFactory().createSocket();
        try {
            synchronized (this) {
                requireOpen();
                if (track) {
                    if (epoch != transferEpoch) {
                        throw new SocketException("传输已取消。");
                    }
                    outbound = socket;
                } else if (sync) {
                    syncing = socket;
                }
            }
            socket.setEnabledProtocols(new String[]{"TLSv1.3"});
            SSLSockets.setUseSessionTickets(socket, false);
            socket.setSoTimeout(track || sync ? 30_000 : 4_000);
            socket.connect(new InetSocketAddress(address, PORT), track ? 10_000 : 4_000);
            socket.startHandshake();
            return socket;
        } catch (IOException | RuntimeException error) {
            try {
                socket.close();
            } catch (IOException closeError) {
                error.addSuppressed(closeError);
            }
            throw error;
        }
    }

    private static boolean readFile(DataInputStream input, java.io.OutputStream output, LocalShelf shelf,
                                    String transferKey, Consumer<TransferProgress> progress,
                                    PeerTrust trust, String pin, Socket client)
            throws IOException, JSONException {
        int length = input.readUnsignedShort();
        long size = input.readLong();
        if (length == 0 || length > 960 || size < 0 || size > LocalShelf.FILE_LIMIT) {
            throw new IOException("文件名或文件大小无效。");
        }
        byte[] hash = new byte[32];
        byte[] name = new byte[length];
        input.readFully(hash);
        input.readFully(name);
        String decoded = StandardCharsets.UTF_8.newDecoder().decode(ByteBuffer.wrap(name)).toString();
        String digest = LocalShelf.hex(hash);
        if (transferKey != null) {
            if (shelf.alreadyReceived(transferKey, decoded, size, digest)) {
                output.write(2);
                return false;
            }
            output.write(1);
        }
        long started = SystemClock.elapsedRealtime();
        shelf.importNetwork(decoded, size, digest, input,
                total -> progress.accept(new TransferProgress(total, size, started)), transferKey,
                trust, pin, client::isClosed);
        return true;
    }

    private SSLContext tls(Predicate<String> approved) throws GeneralSecurityException {
        PrivateKey key = (PrivateKey) identity.getKey(KEY_ALIAS, null);
        X509KeyManager keys = new X509KeyManager() {
            @Override
            public String chooseClientAlias(String[] types, Principal[] issuers, Socket socket) {
                for (String type : types) {
                    if ("EC".equals(type)) {
                        return KEY_ALIAS;
                    }
                }
                return null;
            }

            @Override
            public String chooseServerAlias(String type, Principal[] issuers, Socket socket) {
                return "EC".equals(type) ? KEY_ALIAS : null;
            }

            @Override
            public String[] getClientAliases(String type, Principal[] issuers) {
                return "EC".equals(type) ? new String[]{KEY_ALIAS} : null;
            }

            @Override
            public String[] getServerAliases(String type, Principal[] issuers) {
                return getClientAliases(type, issuers);
            }

            @Override
            public X509Certificate[] getCertificateChain(String alias) {
                return KEY_ALIAS.equals(alias) ? new X509Certificate[]{certificate} : null;
            }

            @Override
            public PrivateKey getPrivateKey(String alias) {
                return KEY_ALIAS.equals(alias) ? key : null;
            }
        };
        X509TrustManager trust = new X509TrustManager() {
            private void requireApproved(X509Certificate[] chain) throws CertificateException {
                if (chain == null || chain.length != 1) {
                    throw new CertificateException("缺少设备证书。");
                }
                chain[0].checkValidity();
                byte[] actual = LocalShelf.sha256().digest(chain[0].getEncoded());
                if (!approved.test(LocalShelf.hex(actual))) {
                    throw new CertificateException("设备指纹未经批准。");
                }
            }

            @Override
            public void checkClientTrusted(X509Certificate[] chain, String authType) throws CertificateException {
                requireApproved(chain);
            }

            @Override
            public void checkServerTrusted(X509Certificate[] chain, String authType) throws CertificateException {
                requireApproved(chain);
            }

            @Override
            public X509Certificate[] getAcceptedIssuers() {
                return new X509Certificate[0];
            }
        };
        SSLContext context = SSLContext.getInstance("TLSv1.3");
        context.init(new KeyManager[]{keys}, new TrustManager[]{trust}, null);
        return context;
    }

    static byte[] decodeFingerprint(String input) {
        String normalized = input.trim().replace(":", "");
        if (!normalized.matches("[0-9a-fA-F]{64}")) {
            throw new IllegalArgumentException("设备指纹应为 64 位十六进制字符。");
        }
        byte[] result = new byte[32];
        for (int index = 0; index < result.length; index++) {
            result[index] = (byte) Integer.parseInt(normalized.substring(index * 2, index * 2 + 2), 16);
        }
        return result;
    }

    static InetAddress address(String input) throws IOException {
        String[] parts = input.trim().split("\\.", -1);
        if (parts.length != 4) {
            throw new IllegalArgumentException("请输入对端的局域网 IPv4 地址。");
        }
        byte[] bytes = new byte[4];
        for (int index = 0; index < parts.length; index++) {
            if (!parts[index].matches("[0-9]{1,3}") || Integer.parseInt(parts[index]) > 255) {
                throw new IllegalArgumentException("请输入对端的局域网 IPv4 地址。");
            }
            bytes[index] = (byte) Integer.parseInt(parts[index]);
        }
        InetAddress address = InetAddress.getByAddress(bytes);
        if (isLocalEndpoint(address)) {
            return address;
        }
        throw new IllegalArgumentException("请输入私有 IPv4 地址或本机直连网段内的 IPv4 地址。");
    }

    private static boolean isLocalEndpoint(InetAddress address) throws SocketException {
        byte[] bytes = address.getAddress();
        if (bytes.length != 4) {
            return false;
        }
        int first = Byte.toUnsignedInt(bytes[0]);
        int second = Byte.toUnsignedInt(bytes[1]);
        if (first == 10 || first == 127 || first == 192 && second == 168 ||
                first == 172 && second >= 16 && second <= 31 || first == 169 && second == 254) {
            return true;
        }
        if (first == 0 || first >= 224) {
            return false;
        }
        int remote = ByteBuffer.wrap(bytes).getInt();
        for (NetworkInterface network : Collections.list(NetworkInterface.getNetworkInterfaces())) {
            if (!network.isUp() || network.isLoopback() || network.isPointToPoint()) {
                continue;
            }
            for (InterfaceAddress local : network.getInterfaceAddresses()) {
                byte[] localBytes = local.getAddress().getAddress();
                int prefix = local.getNetworkPrefixLength();
                if (localBytes.length == 4 && prefix > 0 && prefix < 32) {
                    int mask = -1 << (32 - prefix);
                    if ((remote & mask) == (ByteBuffer.wrap(localBytes).getInt() & mask)) {
                        return true;
                    }
                }
            }
        }
        return false;
    }

    private void requireOpen() throws SocketException {
        if (closed) {
            throw new SocketException("监听窗口已关闭。");
        }
    }

    synchronized void stopListening() throws IOException {
        try {
            if (server != null) {
                server.close();
            }
        } finally {
            if (inbound != null) {
                inbound.close();
            }
        }
    }

    synchronized void cancelTransfer() throws IOException {
        transferEpoch++;
        try {
            if (inbound != null) {
                inbound.close();
            }
        } finally {
            closeClientSockets();
        }
    }

    synchronized long beginTransfer() {
        return ++transferEpoch;
    }

    synchronized void close() throws IOException {
        closed = true;
        try {
            stopListening();
        } finally {
            closeClientSockets();
        }
    }

    private void closeClientSockets() throws IOException {
        try {
            if (outbound != null) {
                outbound.close();
            }
        } finally {
            if (syncing != null) {
                syncing.close();
            }
        }
    }

    static final class TransferProgress {
        final long transferred;
        final long total;
        final long started;

        TransferProgress(long transferred, long total, long started) {
            this.transferred = transferred;
            this.total = total;
            this.started = started;
        }
    }

}
