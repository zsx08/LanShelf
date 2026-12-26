package org.lanshelf.validation;

import android.content.Context;
import android.content.SharedPreferences;
import android.os.SystemClock;

import org.json.JSONArray;
import org.json.JSONException;
import org.json.JSONObject;

import java.io.IOException;
import java.net.InetAddress;
import java.util.ArrayList;
import java.util.LinkedHashMap;
import java.util.List;
import java.util.Map;

import javax.net.ssl.SSLHandshakeException;

final class PeerTrust {
    private static PeerTrust shared;

    static synchronized PeerTrust open(Context context) throws JSONException {
        if (shared == null) {
            shared = new PeerTrust(context.getApplicationContext());
        }
        return shared;
    }

    final class Device {
        final String pin;
        final String address;

        Device(String pin, String address) {
            this.pin = pin;
            this.address = address;
        }

        String label() {
            return storage.getString("alias"+pin, "") + (paused(pin) ? " 已暂停 " : " ") + address + " · " + pin.substring(0, 12);
        }
    }

    private final SharedPreferences storage;
    private final Map<String, Device> devices = new LinkedHashMap<>();
    private String pending;
    private long deadline;

    private PeerTrust(Context context) throws JSONException {
        storage = context.getSharedPreferences("lan-trust"+ShelfApp.generation, Context.MODE_PRIVATE);
        String json = storage.getString("devices", "[]");
        if (json.length() > 64 * 1024) {
            throw new JSONException("可信设备记录过大。");
        }
        JSONArray entries = new JSONArray(json);
        for (int index = 0; index < entries.length(); index++) {
            JSONObject value = entries.getJSONObject(index);
            String pin = LocalShelf.hex(ValidationPeer.decodeFingerprint(value.getString("pin")));
            Device device = new Device(pin, value.getString("address"));
            devices.put(pin, device);
        }
    }

    synchronized List<Device> list() {
        return new ArrayList<>(devices.values());
    }

    String alias(String pin) { return storage.getString("alias"+pin,""); }
    boolean paused(String pin) { return storage.getBoolean("pause"+pin,false); }
    synchronized void configure(String pin, String alias, boolean paused) throws IOException {
        if (!storage.edit().putString("alias"+pin,alias).putBoolean("pause"+pin,paused).commit())
            throw new IOException("无法保存设备设置");
        if (paused) clearPending();
    }
    long lastSeen(String pin) { return storage.getLong("seen"+pin,0); }
    void seen(String pin) {
        if (System.currentTimeMillis()-lastSeen(pin)>15000)
            storage.edit().putLong("seen"+pin,System.currentTimeMillis()).apply();
    }

    synchronized void arm(String pin) {
        pending = pin;
        deadline = SystemClock.elapsedRealtime() + 120_000L;
    }

    synchronized boolean mayAuthenticate(String pin) {
        return !paused(pin) && (devices.containsKey(pin) || isPending(pin));
    }

    synchronized boolean isTrusted(String pin) {
        return devices.containsKey(pin) && !paused(pin);
    }

    synchronized void clearPending() {
        pending = null;
    }

    @FunctionalInterface
    interface Commit {
        void run() throws IOException;
    }

    synchronized void commitTrusted(String pin, Commit publish) throws IOException {
        if (!isTrusted(pin)) {
            throw new SSLHandshakeException("设备的信任已移除。");
        }
        publish.run();
    }

    synchronized void confirm(String pin, InetAddress address) throws IOException, JSONException {
        if (!devices.containsKey(pin) && !isPending(pin)) {
            throw new SSLHandshakeException("这台设备没有待确认的配对授权。");
        }
        saveAddress(pin, address);
        if (isPending(pin)) {
            pending = null;
        }
    }

    synchronized void observe(String pin, InetAddress address) throws IOException, JSONException {
        if (devices.containsKey(pin)) {
            saveAddress(pin, address);
        }
    }

    synchronized void revoke(String pin) throws IOException, JSONException {
        if (pin.equals(pending)) {
            pending = null;
        }
        if (devices.containsKey(pin)) {
            Map<String, Device> updated = new LinkedHashMap<>(devices);
            updated.remove(pin);
            persist(updated);
            storage.edit().remove("pause"+pin).remove("seen"+pin).remove("alias"+pin).apply();
        }
    }

    synchronized boolean isPending(String pin) {
        return pin.equals(pending) && SystemClock.elapsedRealtime() < deadline;
    }

    private void saveAddress(String pin, InetAddress address) throws IOException, JSONException {
        String host = address.getHostAddress();
        Device previous = devices.get(pin);
        if (previous != null && previous.address.equals(host)) {
            return;
        }
        if (previous == null && devices.size() >= 128) {
            throw new IOException("可信设备已达上限。");
        }
        Map<String, Device> updated = new LinkedHashMap<>(devices);
        updated.put(pin, new Device(pin, host));
        persist(updated);
    }

    private void persist(Map<String, Device> updated) throws IOException, JSONException {
        JSONArray records = new JSONArray();
        for (Device device : updated.values()) {
            records.put(new JSONObject().put("pin", device.pin).put("address", device.address));
        }
        if (!storage.edit().putString("devices", records.toString()).commit()) {
            throw new IOException("无法保存可信设备。");
        }
        devices.clear();
        devices.putAll(updated);
    }
}
