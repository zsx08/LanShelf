package org.lanshelf.sender;

import android.app.Activity;
import android.content.ClipData;
import android.content.Intent;
import android.net.Uri;
import android.os.Bundle;

import java.util.ArrayList;
import java.util.List;

public final class ShareFixture extends Activity {
    @Override
    protected void onCreate(Bundle state) {
        super.onCreate(state);
        if (state != null) {
            finish();
            return;
        }
        Uri image = Uri.parse("content://org.lanshelf.sender.samples/fixture.png");
        Uri binary = Uri.parse("content://org.lanshelf.sender.samples/fixture.bin");
        boolean multiple = getIntent().getBooleanExtra("multiple", true);
        Intent intent = new Intent(multiple ? Intent.ACTION_SEND_MULTIPLE : Intent.ACTION_SEND)
                .setType(multiple ? "application/octet-stream" : "image/png")
                .addFlags(Intent.FLAG_GRANT_READ_URI_PERMISSION);
        ClipData clip = ClipData.newRawUri("LanShelf validation", image);
        if (multiple) {
            clip.addItem(new ClipData.Item(binary));
            intent.putParcelableArrayListExtra(Intent.EXTRA_STREAM, new ArrayList<>(List.of(image, binary)));
        } else {
            intent.putExtra(Intent.EXTRA_STREAM, image);
        }
        intent.setClipData(clip);
        startActivity(Intent.createChooser(intent, "分享 LanShelf 测试文件"));
        finish();
    }
}
