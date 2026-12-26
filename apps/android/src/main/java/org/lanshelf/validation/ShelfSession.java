package org.lanshelf.validation;

import android.content.Context;
import android.os.SystemClock;

import org.json.JSONException;

import java.io.IOException;
import java.net.InetAddress;
import java.security.GeneralSecurityException;
import java.util.Collections;
import java.util.HashMap;
import java.util.HashSet;
import java.util.List;
import java.util.Map;
import java.util.Set;
import java.util.concurrent.ExecutorService;
import java.util.concurrent.ConcurrentHashMap;
import java.util.concurrent.Executors;
import java.util.concurrent.ScheduledExecutorService;
import java.util.concurrent.ThreadLocalRandom;
import java.util.concurrent.TimeUnit;
import java.util.concurrent.atomic.AtomicBoolean;

final class ShelfSession implements AutoCloseable {
    interface Events {
        void changed();
        void found(List<LanDiscovery.Device> devices);
        void trusted();
        void message(String message);
        void link(String message);
        void progress(ValidationPeer.TransferProgress value);
    }

    final PeerTrust trust;
    final ValidationPeer peer;
    final SharedShelf shared;
    final String pin;
    private final LanDiscovery discovery;
    private final ExecutorService network = Executors.newFixedThreadPool(2);
    private final ScheduledExecutorService health = Executors.newSingleThreadScheduledExecutor();
    private final Map<String, Long> nextProbe = new HashMap<>();
    private final Map<String, Integer> offlineAttempts = new HashMap<>();
    private final Map<String, Long> lastSynced = new HashMap<>();
    final Set<String> manual = ConcurrentHashMap.newKeySet();
    private final Set<String> failed=new HashSet<>();
    private final android.content.SharedPreferences prefs;
    private final Set<String> requested = ConcurrentHashMap.newKeySet();
    private final AtomicBoolean announcement = new AtomicBoolean();
    private volatile boolean closed;
    private long nextCleanup;
    volatile List<LanDiscovery.Device> devices = Collections.emptyList();

    ShelfSession(Context context) throws GeneralSecurityException, IOException, JSONException {
        prefs=context.getSharedPreferences("mobile",Context.MODE_PRIVATE);
        trust = PeerTrust.open(context);
        peer = new ValidationPeer();
        pin = peer.fingerprint();
        shared = peer.openSharedShelf(context, trust);
        discovery = new LanDiscovery(context);
    }

    synchronized void start(LocalShelf local, Events events) {
        if (closed) {
            return;
        }
        shared.onChanged(events::changed);
        shared.onLocalChanged(() -> announcement.set(true));
        network.execute(() -> listen(local, events));
        network.execute(() -> {
            try {
                discovery.run(pin, found -> {
                    devices = found;
                    events.found(found);
                });
            } catch (IOException | SecurityException error) {
                if (!closed) {
                    events.message("无法自动发现，可手动输入 IPv4 地址。");
                }
            }
        });
        health.scheduleWithFixedDelay(() -> probe(events), 0, 2, TimeUnit.SECONDS);
    }

    private void listen(LocalShelf local, Events events) {
        try {
            peer.listen(trust, local,
                    () -> events.link("正在监听 TCP " + ValidationPeer.PORT + "。"), events::changed,
                    events::trusted, events::message, events::progress, shared, requested::add);
        } catch (GeneralSecurityException | IOException error) {
            if (!closed) {
                events.message("无法监听端口 " + ValidationPeer.PORT + "。");
            }
        }
    }

    private void probe(Events events) {
        if (SystemClock.elapsedRealtime() >= nextCleanup) {
            nextCleanup = SystemClock.elapsedRealtime() + 60_000L;
            try {
                shared.maintain();
            } catch (IOException error) {
                events.message(error.getMessage());
            }
        }
        List<PeerTrust.Device> known = trust.list();
        known.removeIf(d -> !trust.isTrusted(d.pin));
        Set<String> knownPins = new HashSet<>();
        for (PeerTrust.Device device : known) {
            knownPins.add(device.pin);
        }
        nextProbe.keySet().retainAll(knownPins);
        offlineAttempts.keySet().retainAll(knownPins);
        lastSynced.keySet().retainAll(knownPins);
        failed.retainAll(knownPins);
        manual.retainAll(knownPins);
        requested.retainAll(knownPins);
        if (announcement.getAndSet(false)) {
            int notified = 0;
            for (PeerTrust.Device device : known) {
                if (closed || notified == 8) {
                    break;
                }
                if (lastSynced.containsKey(device.pin) && offlineAttempts.getOrDefault(device.pin, 0) == 0) {
                    notified++;
                    try {
                        peer.notifySync(ValidationPeer.address(device.address), device.pin);
                    } catch (IOException | GeneralSecurityException ignored) {
                        // The periodic pull handles missed hints.
                    }
                }
            }
        }
        int count = 0;
        for (PeerTrust.Device device : known) {
            if (closed || count >= 4) {
                return;
            }
            long now = SystemClock.elapsedRealtime();
            boolean force=manual.remove(device.pin);
            if (!force && !prefs.getBoolean("reconnect",true) && offlineAttempts.getOrDefault(device.pin,0)>0) continue;
            boolean dueToHint = requested.contains(device.pin) && lastSynced.getOrDefault(device.pin, 0L) + 3000 <= now;
            if (!force && now < nextProbe.getOrDefault(device.pin, 0L) && !dueToHint) {
                continue;
            }
            requested.remove(device.pin);
            count++;
            LanDiscovery.Device hint = devices.stream()
                    .filter(candidate -> device.pin.equals(candidate.fingerprint)).findFirst().orElse(null);
            boolean online = tryProbe(device, device.address, events,force)
                    || (hint != null && !device.address.equals(hint.address.getHostAddress())
                        && tryProbe(device, hint.address.getHostAddress(), events,force));
            int failures = online ? 0 : Math.min(offlineAttempts.getOrDefault(device.pin, 0) + 1, 4);
            int delay = online ? 9_000 : Math.min(60_000, 5_000 << failures);
            offlineAttempts.put(device.pin, failures);
            nextProbe.put(device.pin, SystemClock.elapsedRealtime() + delay + ThreadLocalRandom.current().nextInt(1000));
        }
    }

    private boolean tryProbe(PeerTrust.Device device, String ip, Events events, boolean force) {
        try {
            InetAddress address = ValidationPeer.address(ip);
            peer.check(address, device.pin);
            trust.seen(device.pin);
            if (!ip.equals(device.address)) {
                trust.observe(device.pin, address);
                events.trusted();
            }
            if (force || shared.settings().catchUp() && (prefs.getBoolean("retry",true) || !failed.contains(device.pin))) {
                try {
                    peer.sync(address, device.pin, shared, events::progress);
                    failed.remove(device.pin);
                    lastSynced.put(device.pin, SystemClock.elapsedRealtime());
                    events.link("已同步 " + address.getHostAddress() + " 的共享中转栏。");
                } catch (IOException | GeneralSecurityException | JSONException failure) {
                    failed.add(device.pin);
                    if (!closed) {
                        events.link("已连接 " + ip + "。共享同步未完成，可手动重连。");
                    }
                }
            } else {
                events.link("可信设备 " + ip + " 在线。离线补齐已暂停。");
            }
            return true;
        } catch (IOException | GeneralSecurityException | JSONException | IllegalArgumentException error) {
            return false;
        }
    }

    @Override
    public synchronized void close() {
        closed = true;
        shared.onChanged(() -> { });
        shared.onLocalChanged(() -> { });
        discovery.close();
        try {
            peer.close();
        } catch (IOException ignored) {
            android.util.Log.w("LanShelf", "Peer sockets did not close cleanly.");
        } finally {
            network.shutdownNow();
            health.shutdownNow();
        }
    }
}
