package org.lanshelf.validation;

import android.app.Activity;
import android.app.AlertDialog;
import android.content.ActivityNotFoundException;
import android.content.Intent;
import android.graphics.Bitmap;
import android.os.Build;
import android.os.SystemClock;
import android.provider.MediaStore;
import android.text.InputType;
import android.widget.Button;
import android.widget.EditText;
import android.widget.ImageView;
import android.widget.LinearLayout;
import android.widget.ProgressBar;
import android.widget.ScrollView;
import android.widget.TextView;
import android.view.Gravity;

import com.google.zxing.ReaderException;
import com.google.zxing.WriterException;

import org.json.JSONException;
import org.json.JSONObject;

import java.io.IOException;
import java.net.Inet4Address;
import java.net.InetAddress;
import java.net.NetworkInterface;
import java.security.GeneralSecurityException;
import java.util.ArrayList;
import java.util.Collections;
import java.util.List;
import java.util.Locale;
import java.util.UUID;
import java.util.concurrent.ExecutorService;
import java.util.concurrent.Executors;

final class PeerDialog {
    private static final int PICK_PAIRING_QR = 530;
    private static final int PHOTO_PAIRING_QR = 531;
    private final Activity activity;
    private final LocalShelf shelf;
    private final JSONObject selected;
    private final ExecutorService network = Executors.newSingleThreadExecutor();
    private final ShelfSession session;
    private volatile boolean closed;
    private volatile boolean busy;
    private volatile PeerTrust.Device selectedDevice;
    private final ValidationPeer peer;
    private final PeerTrust trust;
    private TextView fingerprint;
    private TextView state;
    private TextView link;
    private EditText remoteFingerprint;
    private EditText remoteAddress;
    private Button allow;
    private Button pair;
    private Button sender;
    private Button found;
    private Button trusted;
    private Button retry;
    private ProgressBar progress;
    private String retryPin;
    private UUID retryTransferId;
    private boolean cancelled;

    PeerDialog(Activity activity, LocalShelf shelf, JSONObject selected, ShelfSession session) {
        this.activity = activity;
        this.shelf = shelf;
        this.selected = selected;
        this.session = session;
        peer = session.peer;
        peer.confirmCode=this::compareCode;
        trust = session.trust;
    }

    AlertDialog show() {
        LinearLayout panel = new LinearLayout(activity);
        panel.setOrientation(LinearLayout.VERTICAL);
        int inset = Math.round(20 * activity.getResources().getDisplayMetrics().density);
        panel.setPadding(inset, 0, inset, 0);

        fingerprint = new TextView(activity);
        fingerprint.setText("本机证书指纹\n" + session.pin);
        fingerprint.setTextIsSelectable(true);
        panel.addView(fingerprint);

        remoteFingerprint = addInput(panel, "从对端屏幕核对证书指纹");
        remoteAddress = addInput(panel, "对端局域网 IPv4 地址");
        found = addButton(panel, "正在搜索局域网设备…", false, () -> { });
        allow = addButton(panel, "允许本次配对", true, this::allowPair);
        pair = addButton(panel, "发起配对", true, this::pair);
        addButton(panel, "显示二维码", true, this::showQr);
        addButton(panel, "读取二维码", true, this::chooseQrSource);
        trusted = addButton(panel, "可信设备", false, this::pickTrusted);
        addButton(panel,"重连并同步",true,() -> {
            if (selectedDevice!=null && trust.isTrusted(selectedDevice.pin)) {
                session.manual.add(selectedDevice.pin);
                state.setText("已请求重连");
            } else state.setText("请先选择未暂停的可信设备");
        });
        addButton(panel, "设备详情与暂停", true, this::manage);
        sender = addButton(panel, "发送所选文件", false, () -> send(selectedDevice, UUID.randomUUID()));
        retry = addButton(panel, "重试", false,
                () -> send(trust.list().stream().filter(device -> device.pin.equals(retryPin))
                        .findFirst().orElse(null), retryTransferId));
        addButton(panel, "取消传输", true, this::cancel);
        addButton(panel, "移除信任", true, this::revoke);

        progress = new ProgressBar(activity, null, android.R.attr.progressBarStyleHorizontal);
        progress.setMax(1000);
        panel.addView(progress);
        link = new TextView(activity);
        panel.addView(link);
        state = new TextView(activity);
        state.setText("首次配对需在两端核对完整指纹。");
        panel.addView(state);

        ScrollView scroll = new ScrollView(activity);
        scroll.addView(panel);
        AlertDialog dialog = new AlertDialog.Builder(activity)
                .setTitle("局域网").setView(scroll).setNegativeButton("关闭", null).create();
        dialog.setOnDismissListener(ignored -> close());
        dialog.show();
        link.setText("TCP " + ValidationPeer.PORT + " · " + addresses());
        refreshTrusted(null);
        showDiscovered(session.devices);
        return dialog;
    }

    private EditText addInput(LinearLayout panel, String hint) {
        EditText input = new EditText(activity);
        input.setSingleLine(true);
        input.setHint(hint);
        input.setInputType(InputType.TYPE_CLASS_TEXT | InputType.TYPE_TEXT_FLAG_NO_SUGGESTIONS);
        panel.addView(input);
        return input;
    }

    private Button addButton(LinearLayout panel, String title, boolean enabled, Runnable action) {
        Button button = new Button(activity);
        button.setText(title);
        button.setEnabled(enabled);
        button.setOnClickListener(view -> action.run());
        panel.addView(button);
        return button;
    }

    void showDiscovered(List<LanDiscovery.Device> devices) {
        found.setText(devices.isEmpty() ? "正在搜索局域网设备…" : "发现 " + devices.size() + " 个设备");
        found.setEnabled(!devices.isEmpty());
        found.setOnClickListener(view -> {
            String[] choices = devices.stream().map(LanDiscovery.Device::label).toArray(String[]::new);
            new AlertDialog.Builder(activity).setTitle("选择设备")
                    .setItems(choices, (dialog, index) -> remoteAddress.setText(
                            devices.get(index).address.getHostAddress()))
                    .show();
        });
    }

    void trustChanged() {
        refreshTrusted(null);
        state.setText("可信设备列表已更新。");
    }

    void feedback(String message) {
        state.setText(message);
    }

    void connection(String message) {
        link.setText(message);
    }

    private void refreshTrusted(String preferred) {
        String pin = preferred != null ? preferred : selectedDevice == null ? "" : selectedDevice.pin;
        List<PeerTrust.Device> devices = trust.list();
        selectedDevice = devices.stream().filter(device -> device.pin.equals(pin)).findFirst()
                .orElse(devices.isEmpty() ? null : devices.get(0));
        trusted.setEnabled(!devices.isEmpty());
        trusted.setText(selectedDevice == null ? "可信设备" : selectedDevice.label());
        sender.setEnabled(selectedDevice != null && !busy);
        retry.setEnabled(retryPin != null && trust.isTrusted(retryPin) && !busy);
    }

    private void manage() {
        PeerTrust.Device device = selectedDevice;
        if (device == null) { state.setText("请先配对设备"); return; }
        EditText alias = new EditText(activity);
        alias.setSingleLine(true);
        alias.setHint("本地备注名");
        alias.setFilters(new android.text.InputFilter[]{new android.text.InputFilter.LengthFilter(32)});
        alias.setText(trust.alias(device.pin));
        long seen = trust.lastSeen(device.pin);
        String platform = session.devices.stream().filter(d -> d.fingerprint.equals(device.pin))
                .map(d -> d.platform).findFirst().orElse("未知平台");
        boolean paused = trust.paused(device.pin);
        new AlertDialog.Builder(activity).setTitle(device.address).setView(alias)
                .setMessage(platform + " · " + (paused ? "已暂停" : System.currentTimeMillis()-seen<40000 ? "在线" : "离线")
                        + "\n最近连接 " + (seen==0 ? "暂无" : new java.util.Date(seen)) + "\n" + device.pin)
                .setNegativeButton("取消",null)
                .setNeutralButton(paused ? "恢复同步" : "暂停同步", (d,i) -> save(device,alias,!paused))
                .setPositiveButton("保存备注",(d,i) -> save(device,alias,paused)).show();
    }

    private void save(PeerTrust.Device device, EditText alias, boolean paused) {
        try {
            trust.configure(device.pin,alias.getText().toString().trim(),paused);
            if (paused) cancel();
            refreshTrusted(device.pin);
        } catch (IOException e) { state.setText(e.getMessage()); }
    }

    private void pickTrusted() {
        List<PeerTrust.Device> devices = trust.list();
        String[] choices = devices.stream().map(PeerTrust.Device::label).toArray(String[]::new);
        new AlertDialog.Builder(activity).setTitle("可信设备")
                .setItems(choices, (dialog, index) -> refreshTrusted(devices.get(index).pin))
                .show();
    }

    private String readApprovedFingerprint() throws GeneralSecurityException {
        String pin = LocalShelf.hex(ValidationPeer.decodeFingerprint(remoteFingerprint.getText().toString()));
        if (pin.equals(peer.fingerprint())) {
            throw new IllegalArgumentException("请输入对端的指纹。");
        }
        return pin;
    }

    private void showQr() {
        List<String> local = localAddresses(true);
        if (local.isEmpty()) {
            state.setText("未发现可以用于配对的局域网 IPv4 地址。");
            return;
        }
        String[] options = local.toArray(new String[0]);
        if (options.length == 1) {
            showCode(options[0]);
            return;
        }
        new AlertDialog.Builder(activity).setTitle("选择对端能够访问的本机地址")
                .setItems(options, (dialog, index) -> showCode(options[index])).show();
    }

    private void showCode(String address) {
        try {
            LinearLayout centered = new LinearLayout(activity);
            centered.setGravity(Gravity.CENTER);
            ImageView image = new ImageView(activity);
            int size = Math.min(720, Math.round(228 * activity.getResources().getDisplayMetrics().density));
            image.setImageBitmap(PairingQr.encode(new PairingInvite(address, peer.fingerprint()), size));
            image.setContentDescription("本机配对二维码");
            centered.addView(image, new LinearLayout.LayoutParams(size, size));
            new AlertDialog.Builder(activity).setTitle("LanShelf 配对二维码")
                    .setView(centered).setPositiveButton("关闭", null).show();
        } catch (GeneralSecurityException | WriterException error) {
            state.setText("无法生成本机配对二维码。");
        }
    }

    private void chooseQrSource() {
        new AlertDialog.Builder(activity).setTitle("读取对端的配对二维码")
                .setItems(new String[]{"拍摄二维码", "选择二维码图片"}, (dialog, index) ->
                        launchQrSource(index == 0)).show();
    }

    @SuppressWarnings("deprecation")
    private void launchQrSource(boolean camera) {
        Intent intent = camera ? new Intent(MediaStore.ACTION_IMAGE_CAPTURE) :
                new Intent(Intent.ACTION_OPEN_DOCUMENT).setType("image/*")
                        .addCategory(Intent.CATEGORY_OPENABLE).addFlags(Intent.FLAG_GRANT_READ_URI_PERMISSION);
        try {
            activity.startActivityForResult(intent, camera ? PHOTO_PAIRING_QR : PICK_PAIRING_QR);
        } catch (ActivityNotFoundException error) {
            state.setText(camera ? "相机不可用，可以选择二维码图片。" : "当前设备无法打开图片选择器。");
        }
    }

    void readQrResult(int request, Intent data) {
        if ((request != PICK_PAIRING_QR && request != PHOTO_PAIRING_QR) || data == null || peer == null) {
            return;
        }
        state.setText("正在识别二维码…");
        network.execute(() -> {
            Bitmap bitmap = null;
            try {
                bitmap = request == PHOTO_PAIRING_QR ? cameraBitmap(data) :
                        PairingQr.load(activity.getContentResolver(), data.getData());
                if (bitmap == null) {
                    throw new IOException("没有可读取的图片。");
                }
                PairingInvite invite = PairingQr.read(bitmap);
                ValidationPeer.address(invite.address);
                if (invite.pin.equals(peer.fingerprint())) {
                    throw new IllegalArgumentException("这是本机的二维码，请读取对端的二维码。");
                }
                onUi(() -> {
                    remoteAddress.setText(invite.address);
                    remoteFingerprint.setText(invite.pin);
                    state.setText("已填入配对信息。核对二维码来源后，在两端确认配对。");
                });
            } catch (ReaderException error) {
                onUi(() -> state.setText("图片中未识别到配对二维码。"));
            } catch (IOException | GeneralSecurityException | RuntimeException error) {
                onUi(() -> state.setText("无法使用这个配对二维码。请核对图片和局域网连接。"));
            } finally {
                if (bitmap != null) {
                    bitmap.recycle();
                }
            }
        });
    }

    @SuppressWarnings("deprecation")
    private static Bitmap cameraBitmap(Intent data) {
        return Build.VERSION.SDK_INT >= 33 ? data.getParcelableExtra("data", Bitmap.class)
                : data.getParcelableExtra("data");
    }

    private boolean compareCode(String code) {
        java.util.concurrent.CompletableFuture<Boolean> answer=new java.util.concurrent.CompletableFuture<>();
        onUi(() -> {
            AlertDialog prompt=new AlertDialog.Builder(activity).setTitle("确认配对")
                    .setMessage("两端是否都显示 "+code+"？仅在数字相同时确认。")
                    .setNegativeButton("拒绝",(d,i) -> answer.complete(false))
                    .setPositiveButton("相同",(d,i) -> answer.complete(true))
                    .setOnCancelListener(d -> answer.complete(false)).show();
            answer.whenComplete((result,error) -> activity.runOnUiThread(prompt::dismiss));
        });
        try { return answer.get(80,java.util.concurrent.TimeUnit.SECONDS); }
        catch (InterruptedException e) { Thread.currentThread().interrupt(); return false; }
        catch (java.util.concurrent.ExecutionException | java.util.concurrent.TimeoutException e) { return false; }
        finally { answer.complete(false); }
    }

    private void allowPair() {
        try {
            trust.arm(readApprovedFingerprint());
            state.setText("已允许对端在两分钟内发起配对。");
        } catch (GeneralSecurityException | IllegalArgumentException error) {
            state.setText(error.getMessage());
        }
    }

    private void pair() {
        if (busy) {
            return;
        }
        String pin;
        try {
            pin = readApprovedFingerprint();
        } catch (GeneralSecurityException | IllegalArgumentException error) {
            state.setText(error.getMessage());
            return;
        }
        String ip = remoteAddress.getText().toString();
        trust.arm(pin);
        long epoch = begin();
        state.setText("正在验证两端证书和配对授权…");
        network.execute(() -> {
            try {
                peer.pair(ValidationPeer.address(ip), pin, trust, epoch);
                onUi(() -> {
                    refreshTrusted(pin);
                    state.setText("双端配对成功，已保存可信设备。");
                });
            } catch (IOException | GeneralSecurityException | JSONException | IllegalArgumentException error) {
                onUi(() -> state.setText(cancelled ? "配对已取消。" :
                        "配对失败。请确认对端已允许本次配对，并核对地址和指纹。"));
            } finally {
                onUi(this::finish);
            }
        });
    }

    private void send(PeerTrust.Device device, UUID transferId) {
        if (busy || device == null || transferId == null || !trust.isTrusted(device.pin)) {
            return;
        }
        if (selected == null) {
            state.setText("请先在中转栏选中一个文件。");
            return;
        }
        if (selected.optBoolean("shared")) {
            state.setText("共享条目会自动同步给添加时授权的设备。");
            return;
        }
        long epoch = begin();
        retryPin = null;
        state.setText("正在连接并发送…");
        network.execute(() -> {
            try {
                peer.send(ValidationPeer.address(device.address), device.pin, shelf, selected,
                        transferId, epoch, this::report);
                onUi(() -> state.setText("对端已确认接收并校验。"));
            } catch (IOException | GeneralSecurityException | JSONException | IllegalArgumentException error) {
                onUi(() -> {
                    if (trust.isTrusted(device.pin)) {
                        retryPin = device.pin;
                        retryTransferId = transferId;
                    }
                    state.setText(cancelled ? "发送已取消。" : "发送失败。可在设备重新在线后重试。");
                });
            } finally {
                onUi(this::finish);
            }
        });
    }

    private long begin() {
        busy = true;
        cancelled = false;
        pair.setEnabled(false);
        sender.setEnabled(false);
        retry.setEnabled(false);
        progress.setProgress(0);
        return peer.beginTransfer();
    }

    private void finish() {
        busy = false;
        pair.setEnabled(true);
        refreshTrusted(null);
    }

    void report(ValidationPeer.TransferProgress value) {
        onUi(() -> {
            progress.setProgress(value.total == 0 ? 1000 : (int) (1000 * value.transferred / value.total));
            if (value.transferred < value.total) {
                double speed = value.transferred * 1000.0 /
                        (1024 * Math.max(1, SystemClock.elapsedRealtime() - value.started));
                state.setText(String.format(Locale.getDefault(), "%,d / %,d 字节 · %,.0f KiB/s",
                        value.transferred, value.total, speed));
            }
        });
    }

    private void cancel() {
        cancelled = true;
        trust.clearPending();
        try {
            peer.cancelTransfer();
            state.setText("已请求取消传输。");
        } catch (IOException error) {
            state.setText("无法关闭活动连接。");
        }
    }

    private void revoke() {
        PeerTrust.Device device = selectedDevice;
        if (device == null) {
            return;
        }
        try {
            trust.revoke(device.pin);
            cancel();
            refreshTrusted(null);
            state.setText("已移除信任。对端已保存的副本仍由对端保留。");
        } catch (IOException | JSONException error) {
            state.setText("无法保存可信设备变更。");
        }
    }

    private void close() {
        closed = true;
        peer.confirmCode=null;
        trust.clearPending();
        try {
            if (busy) {
                peer.cancelTransfer();
            }
        } catch (IOException error) {
            android.util.Log.w("LanShelf", "Peer sockets did not close cleanly.");
        } finally {
            network.shutdownNow();
        }
    }

    private void onUi(Runnable action) {
        activity.runOnUiThread(() -> {
            if (!closed && !activity.isDestroyed()) {
                action.run();
            }
        });
    }

    private static List<String> localAddresses(boolean pairing) {
        List<String> values = new ArrayList<>();
        try {
            for (NetworkInterface network : Collections.list(NetworkInterface.getNetworkInterfaces())) {
                if (network.isLoopback() || !network.isUp()) {
                    continue;
                }
                if (pairing && network.isPointToPoint()) {
                    continue;
                }
                for (InetAddress address : Collections.list(network.getInetAddresses())) {
                    if (address instanceof Inet4Address && !values.contains(address.getHostAddress())) {
                        values.add(address.getHostAddress());
                    }
                }
            }
        } catch (IOException error) {
            return Collections.emptyList();
        }
        return values;
    }

    private static String addresses() {
        List<String> values = localAddresses(false);
        return values.isEmpty() ? "未发现局域网 IPv4 地址" : String.join(" / ", values);
    }
}
