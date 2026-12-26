package org.lanshelf.validation;

import com.google.zxing.BarcodeFormat;
import com.google.zxing.BinaryBitmap;
import com.google.zxing.DecodeHintType;
import com.google.zxing.ReaderException;
import com.google.zxing.RGBLuminanceSource;
import com.google.zxing.WriterException;
import com.google.zxing.common.BitMatrix;
import com.google.zxing.common.HybridBinarizer;
import com.google.zxing.qrcode.QRCodeReader;
import com.google.zxing.qrcode.QRCodeWriter;

import java.util.Collections;

final class PairingQrCodec {
    private PairingQrCodec() { }

    static BitMatrix encode(PairingInvite invite, int size) throws WriterException {
        return new QRCodeWriter().encode(invite.toString(), BarcodeFormat.QR_CODE, size, size);
    }

    static PairingInvite decode(int width, int height, int[] pixels) throws ReaderException {
        BinaryBitmap image = new BinaryBitmap(new HybridBinarizer(new RGBLuminanceSource(width, height, pixels)));
        String value = new QRCodeReader().decode(image, Collections.singletonMap(DecodeHintType.TRY_HARDER, true))
                .getText();
        return PairingInvite.parse(value);
    }
}
