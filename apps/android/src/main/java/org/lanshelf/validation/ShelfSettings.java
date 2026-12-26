package org.lanshelf.validation;

import android.content.Context;
import android.content.SharedPreferences;

import java.io.IOException;

final class ShelfSettings {
    private final SharedPreferences storage;

    ShelfSettings(Context context) {
        storage = context.getSharedPreferences("shared-shelf", Context.MODE_PRIVATE);
    }

    long retention() {
        return storage.getInt("retentionMinutes", 1440) * 60_000L;
    }

    long fileLimit() {
        return storage.getLong("fileLimit", LocalShelf.FILE_LIMIT);
    }

    long capacity() {
        return storage.getLong("capacity", 2_000_000_000L);
    }

    boolean catchUp() {
        return storage.getBoolean("catchUp", true);
    }

    void save(int minutes, long fileMb, long cacheMb, boolean catchUp) throws IOException {
        if (minutes < 0 || minutes > 43_200 || fileMb < 1 || fileMb > 1_000 || cacheMb < 1 || cacheMb > 32_000) {
            throw new IOException("请输入 0–43200 分钟、1–1000 MB 单文件上限及 1–32000 MB 缓存上限。");
        }
        if (!storage.edit().putInt("retentionMinutes", minutes).putLong("fileLimit", fileMb * 1_000_000L)
                .putLong("capacity", cacheMb * 1_000_000L).putBoolean("catchUp", catchUp).commit()) {
            throw new IOException("无法保存中转栏设置。");
        }
    }
}
