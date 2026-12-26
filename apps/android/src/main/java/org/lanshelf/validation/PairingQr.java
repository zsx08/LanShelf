package org.lanshelf.validation;

import android.content.ContentResolver;
import android.graphics.Bitmap;
import android.graphics.ImageDecoder;
import android.net.Uri;

import com.google.zxing.ReaderException;
import com.google.zxing.WriterException;
import com.google.zxing.common.BitMatrix;

import java.io.IOException;

final class PairingQr {
    private static final int IMAGE_LIMIT = 2048;

    private PairingQr() { }

    static Bitmap encode(PairingInvite invite, int size) throws WriterException {
        BitMatrix matrix = PairingQrCodec.encode(invite, size);
        int width = matrix.getWidth();
        int height = matrix.getHeight();
        int[] pixels = new int[width * height];
        for (int row = 0; row < height; row++) {
            for (int column = 0; column < width; column++) {
                pixels[row * width + column] = matrix.get(column, row) ? 0xff000000 : 0xffffffff;
            }
        }
        return Bitmap.createBitmap(pixels, width, height, Bitmap.Config.ARGB_8888);
    }

    static Bitmap load(ContentResolver resolver, Uri uri) throws IOException {
        return ImageDecoder.decodeBitmap(ImageDecoder.createSource(resolver, uri), (decoder, info, source) -> {
            int width = info.getSize().getWidth();
            int height = info.getSize().getHeight();
            if ((long) width * height > 25_000_000) {
                throw new IllegalArgumentException("配对图片分辨率过高。");
            }
            decoder.setAllocator(ImageDecoder.ALLOCATOR_SOFTWARE);
            double scale = Math.min(1, (double) IMAGE_LIMIT / Math.max(width, height));
            decoder.setTargetSize(Math.max(1, (int) (width * scale)), Math.max(1, (int) (height * scale)));
        });
    }

    static PairingInvite read(Bitmap bitmap) throws ReaderException {
        int width = bitmap.getWidth();
        int height = bitmap.getHeight();
        if (width > IMAGE_LIMIT || height > IMAGE_LIMIT) {
            throw new IllegalArgumentException("配对图片分辨率过高。");
        }
        int[] pixels = new int[width * height];
        bitmap.getPixels(pixels, 0, width, 0, 0, width, height);
        return PairingQrCodec.decode(width, height, pixels);
    }
}
