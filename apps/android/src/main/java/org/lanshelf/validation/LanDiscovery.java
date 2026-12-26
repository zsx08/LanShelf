package org.lanshelf.validation;

import android.content.Context;
import android.net.wifi.WifiManager;
import android.os.SystemClock;

import java.io.IOException;
import java.net.DatagramPacket;
import java.net.Inet4Address;
import java.net.InetAddress;
import java.net.InetSocketAddress;
import java.net.MulticastSocket;
import java.net.NetworkInterface;
import java.net.SocketException;
import java.net.SocketTimeoutException;
import java.nio.charset.StandardCharsets;
import java.util.ArrayList;
import java.util.Collections;
import java.util.Comparator;
import java.util.HashMap;
import java.util.HashSet;
import java.util.List;
import java.util.Map;
import java.util.Objects;
import java.util.Set;
import java.util.UUID;
import java.util.function.Consumer;

final class LanDiscovery implements AutoCloseable {
    private static final int PORT = 48235;
    private final WifiManager wifi;
    private final android.content.SharedPreferences prefs;
    private MulticastSocket socket;
    private boolean closed;

    LanDiscovery(Context context) {
        prefs=context.getSharedPreferences("mobile",Context.MODE_PRIVATE);
        wifi = context.getApplicationContext().getSystemService(WifiManager.class);
    }

    void run(String fingerprint, Consumer<List<Device>> update) throws IOException {
        InetSocketAddress group = new InetSocketAddress(InetAddress.getByName("239.255.82.34"), PORT);
        String id = fingerprint == null ? UUID.randomUUID().toString().replace("-", "") : fingerprint;
        String alias=prefs.getString("name","Android");
        String encoded=android.util.Base64.encodeToString(alias.getBytes(StandardCharsets.UTF_8),android.util.Base64.NO_WRAP);
        String beacon=fingerprint==null ? "LSV1 "+id+" Android" :
                "LSV3 "+id+" Android "+ValidationPeer.PORT+" LS3 "+encoded;
        byte[] payload=beacon.getBytes(StandardCharsets.US_ASCII);
        WifiManager.MulticastLock multicast = wifi == null ? null : wifi.createMulticastLock("LanShelf discovery");
        if (multicast != null) {
            multicast.acquire();
        }
        try (MulticastSocket connection = new MulticastSocket(null)) {
            synchronized (this) {
                if (closed) {
                    return;
                }
                connection.setReuseAddress(true);
                connection.bind(new InetSocketAddress("0.0.0.0", PORT));
                connection.setTimeToLive(1);
                socket = connection;
            }
            Map<String, Device> devices = new HashMap<>();
            Set<String> joined = new HashSet<>();
            List<Device> displayed = Collections.emptyList();
            byte[] buffer = new byte[211];
            DatagramPacket packet = new DatagramPacket(buffer, buffer.length);
            while (!connection.isClosed()) {
                for (NetworkInterface network : Collections.list(NetworkInterface.getNetworkInterfaces())) {
                    if (!network.isUp() || network.isLoopback() || !network.supportsMulticast()
                            || Collections.list(network.getInetAddresses()).stream()
                            .noneMatch(address -> address instanceof Inet4Address)) {
                        continue;
                    }
                    String name = network.getName();
                    try {
                        if (!joined.contains(name)) {
                            connection.joinGroup(group, network);
                            joined.add(name);
                        }
                        connection.setNetworkInterface(network);
                        connection.send(new DatagramPacket(payload, payload.length, group));
                    } catch (SocketException error) {
                        joined.remove(name);
                    }
                }
                receive(connection, packet, id, devices);
                long now = SystemClock.elapsedRealtime();
                devices.values().removeIf(device -> now - device.lastSeen >= 14_000L);
                List<Device> visible = new ArrayList<>(new HashSet<>(devices.values()));
                visible.sort(Comparator.comparing(Device::label)
                        .thenComparing(device -> device.fingerprint == null ? "" : device.fingerprint));
                if (!visible.equals(displayed)) {
                    displayed = visible;
                    update.accept(visible);
                }
            }
        } catch (SocketException error) {
            synchronized (this) {
                if (!closed) {
                    throw error;
                }
            }
        } finally {
            if (multicast != null && multicast.isHeld()) {
                multicast.release();
            }
        }
    }

    private static void receive(MulticastSocket socket, DatagramPacket packet, String self, Map<String, Device> devices)
            throws IOException {
        long deadline = SystemClock.elapsedRealtime() + 4_000L;
        int remaining;
        while ((remaining = (int) (deadline - SystemClock.elapsedRealtime())) > 0) {
            try {
                socket.setSoTimeout(remaining);
                packet.setLength(packet.getData().length);
                socket.receive(packet);
            } catch (SocketTimeoutException timeout) {
                return;
            }
            if ((packet.getLength() < 45 || packet.getLength() > 210) ||
                    !(packet.getAddress() instanceof Inet4Address)) {
                continue;
            }
            String[] parts = new String(packet.getData(), 0, packet.getLength(), StandardCharsets.US_ASCII).split(" ");
            String label="";
            if (parts.length==6 && "LSV3".equals(parts[0]) && Integer.toString(ValidationPeer.PORT).equals(parts[3])
                    && "LS3".equals(parts[4])) {
                try { label=new String(android.util.Base64.decode(parts[5],android.util.Base64.DEFAULT),StandardCharsets.UTF_8); }
                catch (IllegalArgumentException error) { continue; }
                if (label.isEmpty() || label.length()>24 || label.chars().anyMatch(Character::isISOControl)) continue;
                parts=new String[]{"LSV2",parts[1],parts[2]};
            }
            if (parts.length != 3 || !("Android".equals(parts[2]) || "Windows".equals(parts[2]))) {
                continue;
            }
            String fingerprint = null;
            if ("LSV2".equals(parts[0]) && parts[1].matches("[a-fA-F0-9]{64}")) {
                fingerprint = parts[1].toUpperCase(java.util.Locale.ROOT);
            } else if (!"LSV1".equals(parts[0]) || !parts[1].matches("[a-f0-9]{32}")) {
                continue;
            }
            if (self.equals(fingerprint == null ? parts[1] : fingerprint)) {
                continue;
            }
            if (devices.size() < 64 || devices.containsKey(parts[1])) {
                devices.put(parts[1], new Device(packet.getAddress(), parts[2]+(label.isEmpty() ? "" : " · "+label), fingerprint,
                        SystemClock.elapsedRealtime()));
            }
        }
    }

    @Override
    public synchronized void close() {
        closed = true;
        if (socket != null) {
            socket.close();
        }
    }

    static final class Device {
        final InetAddress address;
        final String platform;
        final String fingerprint;
        final long lastSeen;

        Device(InetAddress address, String platform, String fingerprint, long lastSeen) {
            this.address = address;
            this.platform = platform;
            this.fingerprint = fingerprint;
            this.lastSeen = lastSeen;
        }

        String label() {
            return address.getHostAddress() + " · " + platform;
        }

        @Override
        public boolean equals(Object other) {
            if (!(other instanceof Device)) {
                return false;
            }
            Device device = (Device) other;
            return address.equals(device.address) && platform.equals(device.platform)
                    && Objects.equals(fingerprint, device.fingerprint);
        }

        @Override
        public int hashCode() {
            return Objects.hash(address, platform, fingerprint);
        }
    }
}
