package org.lanshelf.validation;

import android.content.ContentResolver;
import android.content.ContentValues;
import android.content.Context;
import android.database.Cursor;
import android.database.SQLException;
import android.database.sqlite.SQLiteDatabase;
import android.net.Uri;
import android.provider.OpenableColumns;

import org.json.JSONException;
import org.json.JSONObject;

import java.io.ByteArrayInputStream;
import java.io.FileOutputStream;
import java.io.IOException;
import java.io.InputStream;
import java.io.Reader;
import java.nio.charset.StandardCharsets;
import java.nio.ByteBuffer;
import java.nio.file.Files;
import java.nio.file.LinkOption;
import java.nio.file.Path;
import java.nio.file.StandardCopyOption;
import java.security.GeneralSecurityException;
import java.security.MessageDigest;
import java.security.PrivateKey;
import java.security.cert.X509Certificate;
import java.util.ArrayList;
import java.util.List;
import java.util.UUID;
import java.util.function.Consumer;
import java.util.stream.Stream;

final class SharedShelf {
    static final int PAGE = 64;
    static final int MAX_ROWS = 4096;
    private static final long CLOCK_GRACE = 300_000;
    private static final long DISK_RESERVE = 64_000_000;
    private static final String COLUMNS = "id,record,hash,size,state";
    private final Path root;
    private final Path blobs;
    private final Path stage;
    private final PeerTrust trust;
    private final X509Certificate certificate;
    private final PrivateKey key;
    private final String own;
    private final ContentResolver resolver;
    Runnable received = () -> { };
    private volatile Runnable changed = () -> { };
    private volatile Runnable localChanged = () -> { };
    private final ShelfSettings settings;

    SharedShelf(Context context, PeerTrust trust, X509Certificate certificate, PrivateKey key, String own)
            throws IOException {
        this.trust = trust;
        this.certificate = certificate;
        this.key = key;
        this.own = own;
        resolver = context.getContentResolver();
        settings = new ShelfSettings(context);
        root = context.getFilesDir().toPath().resolve("shelf"+ShelfApp.generation).resolve("shared");
        synchronized (trust) {
            blobs = Files.createDirectories(root.resolve("blobs"));
            stage = Files.createDirectories(root.resolve("stage"));
            try (SQLiteDatabase db = open(); Stream<Path> paths = Files.list(stage)) {
                for (Path file : paths.filter(path -> path.getFileName().toString().endsWith(".part")).toArray(Path[]::new)) {
                    Files.delete(file);
                }
                clean(db, true);
            } catch (SQLException error) {
                throw databaseError(error);
            }
        }
    }

    ShelfSettings settings() {
        return settings;
    }

    void onChanged(Runnable handler) {
        changed = handler;
    }

    void onLocalChanged(Runnable handler) {
        localChanged = handler;
    }

    void importUri(Uri uri) throws IOException, JSONException, GeneralSecurityException {
        if (!ContentResolver.SCHEME_CONTENT.equals(uri.getScheme())) {
            throw new IOException("请通过系统应用分享内容 URI。");
        }
        String name = "未命名文件";
        try (Cursor cursor = resolver.query(uri, new String[]{OpenableColumns.DISPLAY_NAME, OpenableColumns.SIZE},
                null, null, null)) {
            if (cursor != null && cursor.moveToFirst()) {
                if (!cursor.isNull(0)) {
                    name = cursor.getString(0);
                }
                if (!cursor.isNull(1) && cursor.getLong(1) > settings.fileLimit()) {
                    throw new IOException("文件超过本机大小上限。");
                }
            }
        }
        String mime = resolver.getType(uri);
        if (mime == null || !mime.matches("[!-~]{1,120}")) {
            mime = "application/octet-stream";
        }
        String safeName = LocalShelf.safeName(name);
        try (InputStream input = resolver.openInputStream(uri)) {
            if (input == null) {
                throw new IOException("来源应用未提供文件流。");
            }
            add(input, -1, safeName, mime.startsWith("image/") ? "image" : "file", mime);
        }
    }

    void importText(String text) throws IOException, JSONException, GeneralSecurityException {
        if (text.length() > LocalShelf.TEXT_LIMIT) {
            throw new IOException("文本上限为 256 KB。");
        }
        byte[] bytes = text.getBytes(StandardCharsets.UTF_8);
        if (bytes.length > LocalShelf.TEXT_LIMIT) {
            throw new IOException("文本上限为 256 KB。");
        }
        String trimmed = text.trim();
        Uri uri = Uri.parse(trimmed);
        boolean link = !trimmed.matches("(?s).*\\s.*") && uri.getHost() != null
                && ("https".equalsIgnoreCase(uri.getScheme()) || "http".equalsIgnoreCase(uri.getScheme()));
        try (InputStream input = new ByteArrayInputStream(bytes)) {
            add(input, bytes.length, link ? "链接" : "文本", link ? "link" : "text", link ? "text/uri-list" : "text/plain");
        }
    }

    private void add(InputStream input, long size, String name, String kind, String mime)
            throws IOException, JSONException, GeneralSecurityException {
        Staged staged = stage(input, size, null);
        try {
            synchronized (trust) {
                List<String> audience = new ArrayList<>();
                audience.add(own);
                for (PeerTrust.Device device : trust.list()) {
                    if (!device.pin.equals(own) && trust.isTrusted(device.pin)) {
                        audience.add(device.pin);
                    }
                }
                long now = System.currentTimeMillis();
                ShelfRecord item = ShelfRecord.create(own, audience, kind, name, mime, staged.size, staged.hash,
                        now, settings.retention()==0 ? 253402300799999L : now + settings.retention(), certificate, key);
                try (SQLiteDatabase db = open()) {
                    put(db, item, staged);
                }
            }
            changed.run();
            localChanged.run();
        } catch (SQLException error) {
            throw databaseError(error);
        } finally {
            Files.deleteIfExists(staged.path);
        }
    }

    List<JSONObject> list() throws IOException, JSONException, GeneralSecurityException {
        List<JSONObject> entries = new ArrayList<>();
        synchronized (trust) {
            try (SQLiteDatabase db = open();
                 Cursor cursor = db.rawQuery("SELECT " + COLUMNS + ",pinned FROM shelf WHERE hidden=0 AND state NOT IN (3,4) AND expires > ? "
                         + "ORDER BY pinned DESC,created DESC,id", args(System.currentTimeMillis()))) {
                while (cursor.moveToNext()) {
                    Row row = new Row(cursor);
                    ShelfRecord item = new ShelfRecord(row.wire);
                    boolean available = row.state == 1 && hasBlob(row.hash, row.size);
                    JSONObject entry = new JSONObject().put("id", item.id).put("name", item.name)
                            .put("size", item.size).put("sha256", item.hash).put("created", item.created)
                            .put("over",item.size>Math.min(settings.fileLimit(),settings.capacity()))
                            .put("origin", item.origin).put("expires", item.expires).put("pinned", cursor.getInt(5)!=0)
                            .put("kind", item.kind).put("mime", item.mime).put("available", available).put("shared", true);
                    if (available && (item.kind.equals("text") || item.kind.equals("link"))) {
                        try (Reader reader = Files.newBufferedReader(blob(item.hash), StandardCharsets.UTF_8)) {
                            char[] prefix = new char[241];
                            int count = reader.read(prefix);
                            int length = count >= 241 ? Character.isHighSurrogate(prefix[239]) ? 239 : 240 : Math.max(count, 0);
                            entry.put("text", new String(prefix, 0, length) + (count >= 241 ? "…" : ""));
                        }
                    }
                    entries.add(entry);
                }
            } catch (SQLException error) {
                throw databaseError(error);
            }
        }
        return entries;
    }

    String readText(String id) throws IOException, JSONException, GeneralSecurityException {
        synchronized (trust) {
            try (SQLiteDatabase db = open()) {
                Row row = get(db, id);
                if (row == null || row.state != 1 || !hasBlob(row.hash, row.size)) {
                    throw new IOException("文本副本暂不可用。");
                }
                ShelfRecord item = new ShelfRecord(row.wire);
                if (!(item.kind.equals("text") || item.kind.equals("link")) || item.expires <= System.currentTimeMillis()) {
                    throw new IOException("文本副本暂不可用。");
                }
                byte[] bytes = Files.readAllBytes(blob(row.hash));
                if (!LocalShelf.hex(LocalShelf.sha256().digest(bytes)).equals(row.hash)) {
                    throw new IOException("文本副本校验失败。");
                }
                return StandardCharsets.UTF_8.newDecoder().decode(ByteBuffer.wrap(bytes)).toString();
            } catch (SQLException error) {
                throw databaseError(error);
            }
        }
    }

    void delete(String id) throws IOException, JSONException, GeneralSecurityException {
        synchronized (trust) {
            try (SQLiteDatabase db = open()) {
                Row row = get(db, id);
                if (row == null || row.state == 3) {
                    return;
                }
                ShelfRecord deleted = new ShelfRecord(row.wire).remove(certificate, key);
                insert(db, deleted, 3);
                removeUnused(db, row.hash);
            } catch (SQLException error) {
                throw databaseError(error);
            }
        }
        changed.run();
        localChanged.run();
    }

    void local(String id, String action) throws IOException {
        synchronized (trust) {
            try (SQLiteDatabase db = open()) {
                Object[] key = {id};
                switch (action) {
                    case "pin": db.execSQL("UPDATE shelf SET pinned=1-pinned WHERE id=? AND state=1", key); break;
                    case "hide": db.execSQL("UPDATE shelf SET hidden=1 WHERE id=?", key); break;
                    case "restore": db.execSQL("UPDATE shelf SET hidden=0"); break;
                    case "retry": db.execSQL("UPDATE shelf SET state=0 WHERE id=? AND state=2", key); break;
                    case "clear":
                        db.execSQL("UPDATE shelf SET state=2 WHERE state=1 AND pinned=0 AND (? IS NULL OR id=?)",
                                new Object[]{id,id});
                        clean(db,true);
                        break;
                    default: throw new IllegalArgumentException(action);
                }
            } catch (SQLException error) { throw databaseError(error); }
        }
        changed.run();
    }

    void maintain() throws IOException {
        boolean expired;
        synchronized (trust) {
            try (SQLiteDatabase db = open()) {
                expired = clean(db, true) | makeRoom(db, 0);
            } catch (SQLException error) {
                throw databaseError(error);
            }
        }
        if (expired) {
            changed.run();
        }
    }

    Page catalog(String pin, String after) throws IOException, JSONException, GeneralSecurityException {
        synchronized (trust) {
            requireTrusted(pin);
            try (SQLiteDatabase db = open();
                 Cursor cursor = db.rawQuery("SELECT " + COLUMNS + " FROM shelf WHERE id > ? AND state != 4 AND expires > ? "
                         + "ORDER BY id LIMIT 64", new String[]{after, number(System.currentTimeMillis())})) {
                Page page = new Page();
                String last = "";
                while (cursor.moveToNext()) {
                    Row row = new Row(cursor);
                    last = row.id;
                    if (mayShare(new ShelfRecord(row.wire), pin)) {
                        page.records.add(new Listing(row.wire, row.state == 1 && hasBlob(row.hash, row.size)));
                    }
                }
                page.next = cursor.getCount() == PAGE ? last : "";
                return page;
            } catch (SQLException error) {
                throw databaseError(error);
            }
        }
    }

    InputStream openReplica(String id, String pin) throws IOException, JSONException, GeneralSecurityException {
        synchronized (trust) {
            requireTrusted(pin);
            try (SQLiteDatabase db = open()) {
                Row row = get(db, id);
                if (row == null || row.state != 1 || !mayShare(new ShelfRecord(row.wire), pin)
                        || !hasBlob(row.hash, row.size)) {
                    return null;
                }
                return Files.newInputStream(blob(row.hash));
            } catch (SQLException error) {
                throw databaseError(error);
            }
        }
    }

    void requireTrusted(String pin) throws IOException {
        if (!trust.isTrusted(pin)) {
            throw new javax.net.ssl.SSLHandshakeException("设备的信任已移除。");
        }
    }

    boolean accept(ShelfRecord item, String relay, boolean available) throws IOException {
        boolean updated = false;
        boolean missing = false;
        synchronized (trust) {
            requireTrusted(relay);
            if (!mayShare(item, relay)) {
                return false;
            }
            try (SQLiteDatabase db = open()) {
                Row prior = get(db, item.id);
                if (prior != null && (prior.state == 3 || prior.state == 4)) {
                    return false;
                }
                if (item.deleted) {
                    insert(db, item, 3);
                    removeUnused(db, item.hash);
                    updated = true;
                } else if (prior == null || prior.state == 1 && !hasBlob(prior.hash, prior.size)) {
                    int state = hasBlob(item.hash, item.size) ? 1 : 0;
                    insert(db, item, state);
                    updated = true;
                    missing = state == 0 && available;
                } else {
                    missing = prior.state == 0 && available;
                }
            } catch (SQLException error) {
                throw databaseError(error);
            }
        }
        if (updated) {
            changed.run();
        }
        return missing && item.size <= Math.min(settings.fileLimit(), settings.capacity());
    }

    void receive(ShelfRecord item, String relay, InputStream input, Consumer<ValidationPeer.TransferProgress> progress)
            throws IOException {
        Staged staged = stage(input, item.size, progress);
        try {
            if (!staged.hash.equals(item.hash)) {
                throw new IOException("同步副本的 SHA-256 校验失败。");
            }
            if (item.kind.equals("text") || item.kind.equals("link")) {
                StandardCharsets.UTF_8.newDecoder().decode(ByteBuffer.wrap(Files.readAllBytes(staged.path)));
            }
            synchronized (trust) {
                requireTrusted(relay);
                try (SQLiteDatabase db = open()) {
                    Row row = get(db, item.id);
                    if (row != null && row.state == 0 && mayShare(item, relay)) {
                        put(db, item, staged);
                        received.run();
                    }
                }
            }
            changed.run();
        } catch (SQLException error) {
            throw databaseError(error);
        } finally {
            Files.deleteIfExists(staged.path);
        }
    }

    Path blob(String hash) {
        if (!ShelfRecord.isHex(hash, 64)) {
            throw new IllegalArgumentException("无效的缓存散列。");
        }
        return blobs.resolve(hash);
    }

    private boolean hasBlob(String hash, long size) {
        Path path = blob(hash);
        return Files.isRegularFile(path, LinkOption.NOFOLLOW_LINKS) && path.toFile().length() == size;
    }

    private boolean mayShare(ShelfRecord item, String remote) {
        long now = System.currentTimeMillis();
        return item.expires > now && item.created <= now + CLOCK_GRACE
                && item.audience.contains(own) && item.audience.contains(remote)
                && (item.origin.equals(own) || trust.isTrusted(item.origin));
    }

    private SQLiteDatabase open() throws IOException {
        SQLiteDatabase db = SQLiteDatabase.openOrCreateDatabase(root.resolve("shared.sqlite3").toFile(), null);
        try {
            int version = db.getVersion();
            if (version == 0) {
                db.execSQL("CREATE TABLE IF NOT EXISTS shelf (id TEXT PRIMARY KEY, record TEXT NOT NULL, hash TEXT NOT NULL, "
                        + "size INTEGER NOT NULL, created INTEGER NOT NULL, expires INTEGER NOT NULL, state INTEGER NOT NULL)");
                db.execSQL("CREATE INDEX IF NOT EXISTS shelf_blob ON shelf(hash,state)");
                db.setVersion(1);
            }
            if (version < 2) {
                db.beginTransaction();
                try {
                    db.execSQL("ALTER TABLE shelf ADD COLUMN pinned INTEGER NOT NULL DEFAULT 0");
                    db.execSQL("ALTER TABLE shelf ADD COLUMN hidden INTEGER NOT NULL DEFAULT 0");
                    db.setVersion(2);
                    db.setTransactionSuccessful();
                } finally { db.endTransaction(); }
            } else if (version != 2) {
                throw new IOException("本地中转栏数据库版本不兼容。");
            }
            return db;
        } catch (RuntimeException | IOException error) {
            db.close();
            throw error;
        }
    }

    private void put(SQLiteDatabase db, ShelfRecord item, Staged staged) throws IOException {
        clean(db, false);
        Path file = blob(item.hash);
        if (!hasBlob(item.hash, staged.size)) {
            makeRoom(db, staged.size);
        }
        Files.move(staged.path, file, StandardCopyOption.ATOMIC_MOVE, StandardCopyOption.REPLACE_EXISTING);
        insert(db, item, 1);
    }

    private boolean makeRoom(SQLiteDatabase db, long size) throws IOException {
        long capacity = settings.capacity();
        if (size > capacity) {
            throw new IOException("本地共享缓存空间不足。");
        }
        long used;
        try (Cursor cursor = db.rawQuery("SELECT COALESCE(SUM(size),0) FROM "
                + "(SELECT MAX(size) AS size FROM shelf WHERE state=1 GROUP BY hash)", null)) {
            cursor.moveToFirst();
            used = cursor.getLong(0);
        }
        if (used + size <= capacity) {
            return false;
        }
        try (Cursor cursor = db.rawQuery("SELECT hash,MAX(size) FROM shelf WHERE state=1 "
                + "GROUP BY hash HAVING MAX(pinned)=0 ORDER BY MAX(created),hash", null)) {
            List<Staged> oldest = new ArrayList<>();
            while (cursor.moveToNext()) {
                oldest.add(new Staged(null, cursor.getLong(1), cursor.getString(0)));
            }
            for (Staged candidate : oldest) {
                if (used + size <= capacity) {
                    return true;
                }
                db.execSQL("UPDATE shelf SET state=2 WHERE hash=? AND state=1", new Object[]{candidate.hash});
                removeUnused(db, candidate.hash);
                used -= candidate.size;
            }
        }
        if (used + size > capacity) {
            throw new IOException("本地共享缓存空间不足。");
        }
        return true;
    }

    private boolean clean(SQLiteDatabase db, boolean orphans) throws IOException {
        long now = System.currentTimeMillis();
        List<String> hashes = new ArrayList<>();
        try (Cursor cursor = db.rawQuery("SELECT DISTINCT hash FROM shelf WHERE expires <= ? AND state NOT IN (3,4)", args(now))) {
            while (cursor.moveToNext()) {
                hashes.add(cursor.getString(0));
            }
        }
        db.execSQL("UPDATE shelf SET state=4 WHERE expires <= ? AND state NOT IN (3,4)", new Object[]{now});
        db.execSQL("DELETE FROM shelf WHERE expires <= ?", new Object[]{now - CLOCK_GRACE});
        for (String hash : hashes) {
            removeUnused(db, hash);
        }
        if (orphans) {
            try (Stream<Path> paths = Files.list(blobs)) {
                for (Path path : paths.toArray(Path[]::new)) {
                    String hash = path.getFileName().toString();
                    if (ShelfRecord.isHex(hash, 64)) {
                        removeUnused(db, hash);
                    }
                }
            }
        }
        return !hashes.isEmpty();
    }

    private void removeUnused(SQLiteDatabase db, String hash) throws IOException {
        try (Cursor cursor = db.rawQuery("SELECT 1 FROM shelf WHERE hash=? AND state=1 LIMIT 1", new String[]{hash})) {
            if (!cursor.moveToFirst()) {
                Files.deleteIfExists(blob(hash));
            }
        }
    }

    private static Row get(SQLiteDatabase db, String id) {
        try (Cursor row = db.rawQuery("SELECT " + COLUMNS + " FROM shelf WHERE id=?", new String[]{id})) {
            return row.moveToFirst() ? new Row(row) : null;
        }
    }

    private static void insert(SQLiteDatabase db, ShelfRecord item, int state) throws IOException {
        if (get(db, item.id) == null) {
            try (Cursor count = db.rawQuery("SELECT COUNT(*) FROM shelf", null)) {
                count.moveToFirst();
                if (count.getInt(0) >= MAX_ROWS) {
                    throw new IOException("本地共享中转栏条目已达上限。");
                }
            }
        }
        ContentValues values = new ContentValues();
        values.put("id", item.id);
        values.put("record", item.encode());
        values.put("hash", item.hash);
        values.put("size", item.size);
        values.put("created", item.created);
        values.put("expires", item.expires);
        values.put("state", state);
        db.replaceOrThrow("shelf", null, values);
    }

    private Staged stage(InputStream input, long expected, Consumer<ValidationPeer.TransferProgress> progress)
            throws IOException {
        long maximum = Math.min(settings.fileLimit(), settings.capacity());
        long free = root.toFile().getUsableSpace() - DISK_RESERVE;
        if (expected > maximum || free < Math.max(0, expected)) {
            throw new IOException("文件超过本机大小上限或磁盘空间不足。");
        }
        Path path = Files.createTempFile(stage, "incoming-", ".part");
        long received = 0;
        long start = android.os.SystemClock.elapsedRealtime();
        MessageDigest hash = LocalShelf.sha256();
        try (FileOutputStream output = new FileOutputStream(path.toFile())) {
            byte[] buffer = new byte[128 * 1024];
            while (expected == -1 || received < expected) {
                int count = input.read(buffer, 0, expected == -1 ? buffer.length
                        : (int) Math.min(buffer.length, expected - received));
                if (count < 0) {
                    break;
                }
                received += count;
                if (received > maximum || received > free) {
                    throw new IOException("文件超过本机大小上限或磁盘空间不足。");
                }
                output.write(buffer, 0, count);
                hash.update(buffer, 0, count);
                if (progress != null) {
                    progress.accept(new ValidationPeer.TransferProgress(received, expected,
                            start));
                }
            }
            if (expected >= 0 && received != expected) {
                throw new IOException("同步副本未完整接收。");
            }
            output.getFD().sync();
        } catch (IOException | RuntimeException error) {
            Files.deleteIfExists(path);
            throw error;
        }
        return new Staged(path, received, LocalShelf.hex(hash.digest()));
    }

    private static String number(long value) {
        return Long.toString(value);
    }

    private static String[] args(long value) {
        return new String[]{number(value)};
    }

    private static IOException databaseError(SQLException error) {
        return new IOException("无法访问本地中转栏数据库。", error);
    }

    static final class Page {
        String next;
        final List<Listing> records = new ArrayList<>();
    }

    static final class Listing {
        final String wire;
        final boolean available;
        Listing(String wire, boolean available) {
            this.wire = wire;
            this.available = available;
        }
    }

    private static final class Row {
        final String id;
        final String wire;
        final String hash;
        final long size;
        final int state;
        Row(Cursor cursor) {
            id = cursor.getString(0);
            wire = cursor.getString(1);
            hash = cursor.getString(2);
            size = cursor.getLong(3);
            state = cursor.getInt(4);
        }
    }

    private static final class Staged {
        final Path path;
        final long size;
        final String hash;
        Staged(Path path, long size, String hash) {
            this.path = path;
            this.size = size;
            this.hash = hash;
        }
    }
}
