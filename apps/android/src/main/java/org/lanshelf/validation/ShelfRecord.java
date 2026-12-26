package org.lanshelf.validation;

import org.json.JSONArray;
import org.json.JSONException;
import org.json.JSONObject;

import java.io.ByteArrayInputStream;
import java.io.IOException;
import java.nio.charset.StandardCharsets;
import java.security.GeneralSecurityException;
import java.security.PrivateKey;
import java.security.Signature;
import java.security.cert.CertificateFactory;
import java.security.cert.X509Certificate;
import java.security.interfaces.ECPublicKey;
import java.util.Arrays;
import java.util.Base64;
import java.util.HashSet;
import java.util.List;
import java.util.Set;
import java.util.UUID;

final class ShelfRecord {
    static final int MAX_WIRE = 28_000;
    final String id;
    final String origin;
    final Set<String> audience;
    final String kind;
    final String name;
    final String mime;
    final long size;
    final String hash;
    final long created;
    final long expires;
    final boolean deleted;
    private final JSONObject wire;

    static ShelfRecord create(String origin, List<String> audience, String kind, String name, String mime,
                              long size, String hash, long created, long expires,
                              X509Certificate certificate, PrivateKey key)
            throws GeneralSecurityException, IOException, JSONException {
        byte[] body = new JSONObject()
                .put("Nonce", UUID.randomUUID().toString().replace("-", "").toUpperCase(java.util.Locale.ROOT))
                .put("Origin", origin).put("Audience", new JSONArray(audience)).put("Kind", kind)
                .put("Name", name).put("Mime", mime).put("Size", size).put("Hash", hash)
                .put("Created", created).put("Expires", expires).toString().getBytes(StandardCharsets.UTF_8);
        return new ShelfRecord(new JSONObject().put("Body", encode(body))
                .put("Certificate", encode(certificate.getEncoded())).put("Signature", sign(body, key)));
    }

    ShelfRecord remove(X509Certificate certificate, PrivateKey key)
            throws GeneralSecurityException, IOException, JSONException {
        return new ShelfRecord(new JSONObject(wire.toString()).put("DeleteCertificate", encode(certificate.getEncoded()))
                .put("DeleteSignature", sign(deleteMessage(id), key)));
    }

    ShelfRecord(String json) throws IOException, JSONException, GeneralSecurityException {
        this(new JSONObject(json));
    }

    private ShelfRecord(JSONObject wire) throws IOException, JSONException, GeneralSecurityException {
        this.wire = wire;
        byte[] body = decode(wire, "Body", 12_000);
        id = LocalShelf.hex(LocalShelf.sha256().digest(body));
        JSONObject data = new JSONObject(new String(body, StandardCharsets.UTF_8));
        origin = data.getString("Origin");
        audience = new HashSet<>();
        JSONArray members = data.getJSONArray("Audience");
        if (members.length() > 129) {
            throw new IOException("同步授权名单过长。");
        }
        for (int index = 0; index < members.length(); index++) {
            String member = members.getString(index);
            if (!isHex(member, 64) || !audience.add(member)) {
                throw new IOException("同步授权名单无效。");
            }
        }
        kind = data.getString("Kind");
        name = data.getString("Name");
        mime = data.getString("Mime");
        size = exactLong(data, "Size");
        hash = data.getString("Hash");
        created = exactLong(data, "Created");
        expires = exactLong(data, "Expires");
        deleted = !wire.isNull("DeleteSignature");
        if (!audience.contains(origin) || !isHex(data.getString("Nonce"), 32) || !isHex(hash, 64)
                || created < 0 || expires <= created || expires != 253402300799999L && expires - created > 30L * LocalShelf.RETENTION
                || !Arrays.asList("file", "image", "text", "link").contains(kind)
                || size < 0 || size > 1_000_000_000L
                || (kind.equals("text") || kind.equals("link")) && size > LocalShelf.TEXT_LIMIT
                || !mime.matches("[!-~]{1,120}") || !validName(name)) {
            throw new IOException("同步元数据无效。");
        }
        if (!origin.equals(verify(body, wire, "Certificate", "Signature"))) {
            throw new IOException("同步条目来源签名不匹配。");
        }
        if (deleted && !audience.contains(verify(deleteMessage(id), wire, "DeleteCertificate", "DeleteSignature"))) {
            throw new IOException("删除操作未经授权。");
        }
        if (!deleted && !wire.isNull("DeleteCertificate")) {
            throw new IOException("删除签名缺失。");
        }
    }

    private static boolean validName(String name) {
        if (name.isEmpty() || name.length() > 240 || name.getBytes(StandardCharsets.UTF_8).length > 720
                || name.endsWith(".") || name.endsWith(" ")) {
            return false;
        }
        for (int index = 0; index < name.length(); index++) {
            char c = name.charAt(index);
            if (c < 32 || "/\\:*?\"<>|".indexOf(c) >= 0) {
                return false;
            }
        }
        String stem = name.split("\\.", -1)[0].replaceFirst(" +$", "").toUpperCase(java.util.Locale.ROOT);
        return !stem.matches("CON|PRN|AUX|NUL|CONIN\\$|CONOUT\\$|(?:COM|LPT)[0-9¹²³]");
    }

    static boolean isHex(String value, int length) {
        return value.length() == length && value.matches("[0-9A-F]+");
    }

    String encode() {
        return wire.toString();
    }

    private static long exactLong(JSONObject object, String key) throws JSONException {
        Object value = object.get(key);
        if (!(value instanceof Long) && !(value instanceof Integer)) {
            throw new JSONException("同步数字无效。");
        }
        return ((Number) value).longValue();
    }

    private static byte[] deleteMessage(String id) {
        return ("LanShelf-3-delete:" + id).getBytes(StandardCharsets.UTF_8);
    }

    private static String encode(byte[] value) {
        return Base64.getEncoder().encodeToString(value);
    }

    private static byte[] decode(JSONObject object, String field, int max) throws JSONException, IOException {
        String text = object.getString(field);
        if (text.length() > (max + 2) / 3 * 4) {
            throw new IOException("签名字段过长。");
        }
        try {
            byte[] value = Base64.getDecoder().decode(text);
            if (value.length == 0 || value.length > max) {
                throw new IOException("签名字段大小无效。");
            }
            return value;
        } catch (IllegalArgumentException failure) {
            throw new IOException("签名字段编码无效。", failure);
        }
    }

    private static String sign(byte[] body, PrivateKey key) throws GeneralSecurityException {
        Signature signer = Signature.getInstance("SHA256withECDSA");
        signer.initSign(key);
        signer.update(body);
        return encode(signer.sign());
    }

    private static String verify(byte[] body, JSONObject envelope, String certField, String sigField)
            throws IOException, JSONException, GeneralSecurityException {
        byte[] der = decode(envelope, certField, 4096);
        X509Certificate cert = (X509Certificate) CertificateFactory.getInstance("X.509")
                .generateCertificate(new ByteArrayInputStream(der));
        if (!(cert.getPublicKey() instanceof ECPublicKey)
                || ((ECPublicKey) cert.getPublicKey()).getParams().getCurve().getField().getFieldSize() != 256) {
            throw new IOException("同步签名证书无效。");
        }
        Signature verifier = Signature.getInstance("SHA256withECDSA");
        verifier.initVerify(cert);
        verifier.update(body);
        if (!verifier.verify(decode(envelope, sigField, 80))) {
            throw new IOException("同步签名无效。");
        }
        return LocalShelf.hex(LocalShelf.sha256().digest(cert.getEncoded()));
    }
}
