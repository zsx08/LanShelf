package org.lanshelf.sender;

import android.content.ContentProvider;
import android.content.ContentValues;
import android.database.Cursor;
import android.database.MatrixCursor;
import android.net.Uri;
import android.os.ParcelFileDescriptor;
import android.provider.OpenableColumns;
import android.util.Base64;

import java.io.File;
import java.io.FileNotFoundException;
import java.io.IOException;
import java.nio.file.Files;

public final class FixtureProvider extends ContentProvider {
    private static final byte[] PNG = Base64.decode(
            "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+kvOgAAAAASUVORK5CYII=",
            Base64.DEFAULT);

    @Override
    public boolean onCreate() {
        return true;
    }

    private static byte[] contents(Uri uri) {
        String name = uri.getLastPathSegment();
        if ("fixture.png".equals(name)) {
            return PNG;
        }
        if ("fixture.bin".equals(name)) {
            byte[] bytes = new byte[197_031];
            for (int index = 0; index < bytes.length; index++) {
                bytes[index] = (byte) (index * 17);
            }
            return bytes;
        }
        throw new IllegalArgumentException("Unknown fixture");
    }

    @Override
    public String getType(Uri uri) {
        return "fixture.png".equals(uri.getLastPathSegment()) ? "image/png" : "application/octet-stream";
    }

    @Override
    public Cursor query(Uri uri, String[] projection, String selection, String[] arguments, String order) {
        MatrixCursor cursor = new MatrixCursor(new String[]{OpenableColumns.DISPLAY_NAME, OpenableColumns.SIZE});
        cursor.addRow(new Object[]{uri.getLastPathSegment(), contents(uri).length});
        return cursor;
    }

    @Override
    public ParcelFileDescriptor openFile(Uri uri, String mode) throws FileNotFoundException {
        if (!"r".equals(mode)) {
            throw new FileNotFoundException("Read-only fixture");
        }
        byte[] data = contents(uri);
        File file = new File(getContext().getCacheDir(), uri.getLastPathSegment());
        try {
            Files.write(file.toPath(), data);
            return ParcelFileDescriptor.open(file, ParcelFileDescriptor.MODE_READ_ONLY);
        } catch (IOException error) {
            throw new FileNotFoundException("Unable to prepare fixture file");
        }
    }

    @Override
    public Uri insert(Uri uri, ContentValues values) {
        throw new UnsupportedOperationException();
    }

    @Override
    public int delete(Uri uri, String selection, String[] args) {
        throw new UnsupportedOperationException();
    }

    @Override
    public int update(Uri uri, ContentValues values, String selection, String[] args) {
        throw new UnsupportedOperationException();
    }
}
