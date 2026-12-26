package org.lanshelf.validation;

import android.content.ContentResolver;
import android.content.Context;
import android.database.Cursor;
import android.net.Uri;
import android.provider.OpenableColumns;

import org.json.JSONException;
import org.json.JSONObject;

import java.io.IOException;
import java.io.InputStream;
import java.io.OutputStream;
import java.nio.charset.StandardCharsets;
import java.nio.file.Files;
import java.nio.file.Path;
import java.nio.file.StandardCopyOption;
import java.security.MessageDigest;
import java.security.NoSuchAlgorithmException;
import java.util.ArrayList;
import java.util.Comparator;
import java.util.List;
import java.util.UUID;
import java.util.stream.Stream;
import java.util.function.LongConsumer;
import java.util.function.BooleanSupplier;

final class LocalShelf {
    static final long FILE_LIMIT = 100_000_000;
    static final long RETENTION = 24 * 60 * 60 * 1000L;
    static final int TEXT_LIMIT = 256 * 1024;

    private final Path root;
    private final ContentResolver resolver;

    LocalShelf(Context context) {
        root = context.getFilesDir().toPath().resolve("shelf"+ShelfApp.generation);
        resolver = context.getContentResolver();
    }

    void importUri(Uri uri) throws IOException, JSONException {
        if (!ContentResolver.SCHEME_CONTENT.equals(uri.getScheme())) {
            throw new IOException("请通过系统应用分享内容 URI。");
        }

        String name = "未命名文件";
        try (Cursor cursor = resolver.query(uri,
                new String[]{OpenableColumns.DISPLAY_NAME, OpenableColumns.SIZE}, null, null, null)) {
            if (cursor != null && cursor.moveToFirst()) {
                int nameColumn = cursor.getColumnIndex(OpenableColumns.DISPLAY_NAME);
                int sizeColumn = cursor.getColumnIndex(OpenableColumns.SIZE);
                if (nameColumn >= 0 && !cursor.isNull(nameColumn)) {
                    name = cursor.getString(nameColumn);
                }
                if (sizeColumn >= 0 && !cursor.isNull(sizeColumn) &&
                        cursor.getLong(sizeColumn) > FILE_LIMIT) {
                    throw new IOException("单文件上限为 100 MB。");
                }
            }
        }
        String mime = resolver.getType(uri);
        JSONObject entry = new JSONObject();
        entry.put("kind", mime != null && mime.startsWith("image/") ? "image" : "file");
        entry.put("name", safeName(name));
        entry.put("mime", mime == null ? "application/octet-stream" : mime);

        try (InputStream source = resolver.openInputStream(uri)) {
            if (source == null) {
                throw new IOException("来源应用未提供文件流。");
            }
            save(entry, source, -1, null, null, null, null, null, null);
        }
    }

    void importText(String text) throws IOException, JSONException {
        if (text.length() > TEXT_LIMIT || text.getBytes(StandardCharsets.UTF_8).length > TEXT_LIMIT) {
            throw new IOException("文本上限为 256 KB。");
        }
        Uri uri = Uri.parse(text.trim());
        String scheme = uri.getScheme();
        boolean isLink = !text.trim().matches("(?s).*\\s.*") && uri.getHost() != null &&
                ("https".equalsIgnoreCase(scheme) || "http".equalsIgnoreCase(scheme));
        JSONObject entry = new JSONObject();
        entry.put("kind", isLink ? "link" : "text");
        entry.put("name", isLink ? uri.getHost() : "文本");
        entry.put("text", text);
        save(entry, null, -1, null, null, null, null, null, null);
    }

    void importNetwork(String name, long size, String hash, InputStream source,
                       LongConsumer progress, String transferKey, PeerTrust trust, String pin,
                       BooleanSupplier cancelled)
            throws IOException, JSONException {
        if (size < 0 || size > FILE_LIMIT) {
            throw new IOException("单文件上限为 100 MB。");
        }
        JSONObject entry = new JSONObject();
        entry.put("kind", "file");
        entry.put("name", safeName(name));
        entry.put("mime", "application/octet-stream");
        save(entry, source, size, hash, progress, transferKey, trust, pin, cancelled);
    }

    boolean alreadyReceived(String transferKey, String name, long size, String sha256)
            throws IOException, JSONException {
        Path directory = root.resolve("items").resolve(transferKey);
        if (!Files.isDirectory(directory)) {
            return false;
        }
        String raw = new String(Files.readAllBytes(directory.resolve("entry.json")), StandardCharsets.UTF_8);
        JSONObject entry = new JSONObject(raw);
        Path file = directory.resolve("payload");
        if (System.currentTimeMillis() - entry.getLong("created") >= RETENTION ||
                !entry.getString("name").equals(safeName(name)) || !entry.getString("sha256").equals(sha256) ||
                Files.size(file) != size) {
            throw new IOException("同一传输编号的已接收条目不匹配或已过期。");
        }
        MessageDigest digest = sha256();
        try (InputStream input = Files.newInputStream(file)) {
            byte[] buffer = new byte[128 * 1024];
            int count;
            while ((count = input.read(buffer)) != -1) {
                digest.update(buffer, 0, count);
            }
        }
        if (!LocalShelf.hex(digest.digest()).equals(sha256)) {
            throw new IOException("原接收副本的校验失败。");
        }
        return true;
    }

    Path payload(JSONObject entry) throws JSONException {
        String id = entry.getString("id");
        if (!id.matches("[A-F0-9]{64}-[A-F0-9]{32}") &&
                !id.matches("[a-f0-9]{8}(-[a-f0-9]{4}){3}-[a-f0-9]{12}")) {
            throw new JSONException("无效的本地条目标识。");
        }
        return root.resolve("items").resolve(id).resolve("payload");
    }

    List<JSONObject> list() throws IOException, JSONException {
        Path items = Files.createDirectories(root.resolve("items"));
        List<JSONObject> entries = new ArrayList<>();
        try (Stream<Path> directories = Files.list(items)) {
            for (Path directory : directories.toArray(Path[]::new)) {
                Path metadata = directory.resolve("entry.json");
                if (!Files.isRegularFile(metadata)) {
                    continue;
                }
                String json = new String(Files.readAllBytes(metadata), StandardCharsets.UTF_8);
                JSONObject entry = new JSONObject(json);
                if (System.currentTimeMillis() - entry.getLong("created") < RETENTION) {
                    entries.add(entry);
                }
            }
        }
        entries.sort(Comparator.comparingLong((JSONObject entry) -> entry.optLong("created")).reversed());
        return entries;
    }

    private void save(JSONObject entry, InputStream source, long expectedSize, String expectedHash,
                      LongConsumer progress, String transferKey, PeerTrust trust, String pin,
                      BooleanSupplier cancelled)
            throws IOException, JSONException {
        Path incoming = Files.createDirectories(root.resolve("incoming"));
        Path items = Files.createDirectories(root.resolve("items"));
        String id = transferKey == null ? UUID.randomUUID().toString() : transferKey;
        Path staging = Files.createDirectory(incoming.resolve(UUID.randomUUID().toString()));
        Path payload = staging.resolve("payload");
        Path metadata = staging.resolve("entry.json");
        try {
            if (source != null) {
                MessageDigest hash = sha256();
                long size = 0;
                try (OutputStream output = Files.newOutputStream(payload)) {
                    byte[] buffer = new byte[128 * 1024];
                    int count;
                    while (expectedSize < 0 || size < expectedSize) {
                        int remaining = expectedSize < 0 ? buffer.length :
                                (int) Math.min(buffer.length, expectedSize - size);
                        count = source.read(buffer, 0, remaining);
                        if (count == -1) {
                            break;
                        }
                        size += count;
                        if (size > FILE_LIMIT) {
                            throw new IOException("单文件上限为 100 MB。");
                        }
                        output.write(buffer, 0, count);
                        hash.update(buffer, 0, count);
                        if (progress != null) {
                            progress.accept(size);
                        }
                    }
                }
                String digest = hex(hash.digest());
                if (expectedHash != null && (size != expectedSize || !expectedHash.equals(digest))) {
                    throw new IOException("收到的文件长度或 SHA-256 不一致。");
                }
                entry.put("size", size);
                entry.put("sha256", digest);
            }
            entry.put("id", id);
            entry.put("created", System.currentTimeMillis());
            Files.write(metadata, entry.toString().getBytes(StandardCharsets.UTF_8));
            PeerTrust.Commit publish = () -> {
                if (cancelled != null && cancelled.getAsBoolean()) {
                    throw new IOException("传输已取消。");
                }
                Files.move(staging, items.resolve(id), StandardCopyOption.ATOMIC_MOVE);
            };
            if (trust == null) {
                publish.run();
            } else {
                trust.commitTrusted(pin, publish);
            }
        } finally {
            if (Files.exists(staging)) {
                Files.deleteIfExists(payload);
                Files.deleteIfExists(metadata);
                Files.deleteIfExists(staging);
            }
        }
    }

    static String safeName(String name) {
        String cleaned = name.replaceAll("[\\p{Cntrl}\\p{Cf}/\\\\:*?\"<>|]", "_").trim();
        if (cleaned.isEmpty() || cleaned.equals(".") || cleaned.equals("..")) {
            return "未命名文件";
        }
        return cleaned.substring(0, cleaned.offsetByCodePoints(0,
                Math.min(180, cleaned.codePointCount(0, cleaned.length()))));
    }

    static String hex(byte[] bytes) {
        char[] hex = new char[bytes.length * 2];
        String digits = "0123456789ABCDEF";
        for (int index = 0; index < bytes.length; index++) {
            hex[index * 2] = digits.charAt((bytes[index] & 0xff) >>> 4);
            hex[index * 2 + 1] = digits.charAt(bytes[index] & 15);
        }
        return new String(hex);
    }

    static MessageDigest sha256() {
        try {
            return MessageDigest.getInstance("SHA-256");
        } catch (NoSuchAlgorithmException error) {
            throw new IllegalStateException(error);
        }
    }
}
