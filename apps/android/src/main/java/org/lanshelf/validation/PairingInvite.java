package org.lanshelf.validation;

import java.util.Locale;

final class PairingInvite {
    private static final String PREFIX = "lanshelf://pair/2/";
    static int PORT = 48234;
    final String address;
    final String pin;

    PairingInvite(String address, String pin) {
        this.address = address;
        this.pin = pin;
    }

    @Override
    public String toString() {
        return PREFIX + address + "/" + PORT + "/" + pin;
    }

    static PairingInvite parse(String value) {
        if (value.length() > 128 || !value.startsWith(PREFIX)) {
            throw new IllegalArgumentException("这不是支持的 LanShelf 配对二维码。");
        }
        String[] fields = value.substring(PREFIX.length()).split("/", -1);
        if (fields.length != 3 || !Integer.toString(PORT).equals(fields[1]) ||
                !fields[2].matches("[0-9A-Fa-f]{64}")) {
            throw new IllegalArgumentException("配对二维码的内容无效。");
        }
        String[] octets = fields[0].split("\\.", -1);
        if (octets.length != 4) {
            throw new IllegalArgumentException("配对二维码的地址格式无效。");
        }
        for (String octet : octets) {
            if (!octet.matches("0|[1-9][0-9]{0,2}") || Integer.parseInt(octet) > 255) {
                throw new IllegalArgumentException("配对二维码的地址格式无效。");
            }
        }
        return new PairingInvite(fields[0], fields[2].toUpperCase(Locale.ROOT));
    }
}
