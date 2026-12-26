package org.lanshelf.validation;

import android.content.*;
import android.database.*;
import android.net.Uri;
import android.os.ParcelFileDescriptor;
import android.provider.OpenableColumns;
import java.io.*;
import java.security.MessageDigest;
import java.util.UUID;
import org.json.JSONObject;

/** Read-only, expiring, individually granted copies. URI path never supplies a filename. */
public final class ExportProvider extends ContentProvider {
    private static final String AUTH = "org.lanshelf.validation.export";
    private static final long LIFE = 3600000L;

    static void clean(Context context) {
        File[] files = new File(context.getFilesDir(),"exports").listFiles();
        if (files != null) for (File f : files)
            if (System.currentTimeMillis()-f.lastModified()>LIFE && !f.delete() && f.exists())
                android.util.Log.w("LanShelf","Export cleanup deferred");
    }

    static Uri prepare(ShelfApp app, JSONObject entry) throws Exception {
        File root = new File(app.getFilesDir(),"exports");
        if (!root.mkdirs() && !root.isDirectory()) throw new IOException("无法创建导出目录");
        File file = new File(root, UUID.randomUUID().toString());
        if (root.getUsableSpace()<entry.optLong("size")+32000000) throw new IOException("导出空间不足");
        if (!file.createNewFile()) throw new IOException("无法创建副本");
        try {
            MessageDigest digest = LocalShelf.sha256();
            try (OutputStream out = new FileOutputStream(file)) {
                if (entry.has("text")) {
                    byte[] bytes = app.text(entry).getBytes(java.nio.charset.StandardCharsets.UTF_8);
                    out.write(bytes);
                    digest.update(bytes);
                } else {
                    try (InputStream in = new FileInputStream(app.file(entry))) {
                        byte[] buffer = new byte[65536];
                        int n;
                        while ((n=in.read(buffer))!=-1) {
                            out.write(buffer,0,n);
                            digest.update(buffer,0,n);
                        }
                    }
                }
            }
            if (entry.has("sha256") && !LocalShelf.hex(digest.digest()).equals(entry.getString("sha256")))
                throw new IOException("内容校验失败，请重新获取");
            return new Uri.Builder().scheme("content").authority(AUTH).appendPath(file.getName())
                    .appendPath(entry.getString("name")).appendQueryParameter("mime",mime(entry)).build();
        } catch (Exception e) {
            if (!file.delete()) android.util.Log.w("LanShelf","Export cleanup deferred");
            throw e;
        }
    }

    static String mime(JSONObject e) {
        String value=e.optString("mime","");
        if (e.has("text")) return "text/plain";
        if (value.equals("application/octet-stream") || !value.matches("[a-zA-Z0-9.+_-]+/[a-zA-Z0-9.+_-]+")) {
            String name=e.optString("name");
            String inferred=android.webkit.MimeTypeMap.getSingleton().getMimeTypeFromExtension(
                    name.substring(name.lastIndexOf('.')+1).toLowerCase(java.util.Locale.ROOT));
            return inferred==null ? "application/octet-stream" : inferred;
        }
        return value;
    }

    private File resolve(Uri uri) {
        if (uri.getPathSegments().size()!=2) return null;
        String key=uri.getPathSegments().get(0);
        if (!key.matches("[0-9a-f-]{36}")) return null;
        File file=new File(new File(getContext().getFilesDir(),"exports"),key);
        return file.isFile() && System.currentTimeMillis()-file.lastModified()<=LIFE ? file : null;
    }

    @Override public boolean onCreate() { return true; }
    @Override public String getType(Uri uri) { return uri.getQueryParameter("mime"); }
    @Override public ParcelFileDescriptor openFile(Uri uri,String mode) throws FileNotFoundException {
        File file=resolve(uri);
        if (!"r".equals(mode) || file==null) throw new FileNotFoundException();
        return ParcelFileDescriptor.open(file,ParcelFileDescriptor.MODE_READ_ONLY);
    }
    @Override public Cursor query(Uri uri,String[] projection,String selection,String[] args,String order) {
        String[] cols=projection==null ? new String[]{OpenableColumns.DISPLAY_NAME,OpenableColumns.SIZE} : projection;
        MatrixCursor result=new MatrixCursor(cols);
        File file=resolve(uri);
        if (file!=null) {
            MatrixCursor.RowBuilder row=result.newRow();
            for (String col : cols) row.add(OpenableColumns.DISPLAY_NAME.equals(col) ? uri.getLastPathSegment()
                    : OpenableColumns.SIZE.equals(col) ? Long.valueOf(file.length()) : null);
        }
        return result;
    }
    @Override public Uri insert(Uri u,ContentValues v) { throw new UnsupportedOperationException(); }
    @Override public int delete(Uri u,String s,String[] a) { throw new UnsupportedOperationException(); }
    @Override public int update(Uri u,ContentValues v,String s,String[] a) { throw new UnsupportedOperationException(); }
}
