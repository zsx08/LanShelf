package org.lanshelf.validation;

import com.google.zxing.common.BitMatrix;

import java.awt.image.BufferedImage;
import java.io.File;
import java.util.List;
import javax.imageio.ImageIO;

public final class PairingQrRoundTrip {
    private static final String SAMPLE = "lanshelf://pair/2/192.168.50.2/48234/" +
            "A1B2C3D4E5F60123456789ABCDEF0000A1B2C3D4E5F60123456789ABCDEF0000";

    public static void main(String[] args) throws Exception {
        BufferedImage incoming = ImageIO.read(new File(args[0]));
        int width = incoming.getWidth();
        int height = incoming.getHeight();
        int[] pixels = incoming.getRGB(0, 0, width, height, null, 0, width);
        PairingInvite parsed = PairingQrCodec.decode(width, height, pixels);
        if (!SAMPLE.equals(parsed.toString())) {
            throw new AssertionError("Android QR codec decoded a different pairing invite.");
        }
        for (String invalid : List.of(SAMPLE.replace("/48234/", "/48235/"),
                SAMPLE.replace("/192.168.50.2/", "/192.168.050.2/"),
                SAMPLE.replace("lanshelf:", "https:"), SAMPLE + "?extra=value")) {
            try {
                PairingInvite.parse(invalid);
            } catch (IllegalArgumentException expected) {
                continue;
            }
            throw new AssertionError("A malformed QR invite was accepted.");
        }
        BitMatrix encoded = PairingQrCodec.encode(parsed, 320);
        BufferedImage outgoing = new BufferedImage(encoded.getWidth(), encoded.getHeight(),
                BufferedImage.TYPE_INT_RGB);
        for (int y = 0; y < outgoing.getHeight(); y++) {
            for (int x = 0; x < outgoing.getWidth(); x++) {
                outgoing.setRGB(x, y, encoded.get(x, y) ? 0xff000000 : 0xffffffff);
            }
        }
        ImageIO.write(outgoing, "png", new File(args[1]));
        System.out.println("PASS Android Java codec decoded the Windows PNG and produced a return PNG.");
    }
}
