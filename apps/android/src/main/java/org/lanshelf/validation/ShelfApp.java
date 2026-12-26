package org.lanshelf.validation;

import android.app.Application;
import android.content.SharedPreferences;
import android.os.*;
import java.io.File;
import java.util.*;
import java.util.concurrent.*;
import org.json.JSONObject;

public final class ShelfApp extends Application implements ShelfSession.Events {
    final ExecutorService io=Executors.newSingleThreadExecutor();
    final Handler main=new Handler(Looper.getMainLooper());
    final Deque<String> history=new ArrayDeque<>();
    SharedPreferences prefs;
    static String generation="";
    LocalShelf local;
    volatile ShelfSession session;
    ShelfActivity screen, floating;
    ShelfService service;
    String transfer="";
    String problem="";
    private volatile long lastProgress;
    private final Runnable idle=() -> {
        if (screen==null && service==null) stopNetwork();
    };

    @Override public void onCreate() {
        super.onCreate();
        prefs=getSharedPreferences("mobile",MODE_PRIVATE);
        generation=getSharedPreferences("identity",MODE_PRIVATE).getString("generation","");
        PairingInvite.PORT=prefs.getInt("port",48234);
        ValidationPeer.PORT=PairingInvite.PORT;
        local=new LocalShelf(this);
        io.execute(() -> ExportProvider.clean(this));
    }

    File file(JSONObject e) throws Exception {
        return (e.optBoolean("shared") ? session.shared.blob(e.getString("sha256")) : local.payload(e)).toFile();
    }
    String text(JSONObject e) throws Exception {
        return e.optBoolean("shared") ? session.shared.readText(e.getString("id")) : e.getString("text");
    }

    void startNetwork() {
        main.removeCallbacks(idle);
        io.execute(() -> {
            if (session!=null) return;
            try {
                ShelfSession active=new ShelfSession(this);
                session=active;
                active.shared.received=() -> main.post(() -> {
                    record("已接收并校验新内容");
                    if (service!=null) service.received();
                });
                active.start(local,this);
                changed();
            } catch (Exception e) { message("启动失败，请检查存储和本机身份。"); }
        });
    }

    void release() {
        main.removeCallbacks(idle);
        if (screen==null && service==null) main.postDelayed(idle,30000);
    }

    private void stopNetwork() {
        io.execute(() -> {
            ShelfSession active=session;
            session=null;
            if (active!=null) active.close();
        });
    }

    void resetIdentity() {
        if (!getSharedPreferences("identity",MODE_PRIVATE).edit().putString("generation","-"+UUID.randomUUID()).commit()) {
            message("无法重置身份");
            return;
        }
        prefs.edit().putBoolean("background",false).apply();
        stopService(new android.content.Intent(this,ShelfService.class));
        if (screen!=null) screen.finishAndRemoveTask();
        stopNetwork();
        io.execute(() -> android.os.Process.killProcess(android.os.Process.myPid()));
    }

    void record(String value) {
        history.addFirst(android.text.format.DateFormat.format("HH:mm:ss",System.currentTimeMillis())+"  "+value);
        if (history.size()>60) history.removeLast();
    }
    public void changed() {
        main.post(() -> {
            if (screen!=null) screen.schedule();
            else if (floating!=null && session!=null) floating.schedule();
            if (service!=null) service.update();
        });
    }
    public void found(List<LanDiscovery.Device> devices) {
        main.post(() -> { if (screen!=null) screen.withPeer(p -> p.showDiscovered(devices)); });
    }
    public void trusted() {
        main.post(() -> { if (screen!=null) screen.withPeer(PeerDialog::trustChanged); });
    }
    public void message(String value) {
        main.post(() -> {
            record(value);
            if (screen!=null) {
                screen.feedback(value);
                screen.withPeer(p -> p.feedback(value));
            }
        });
    }
    public void link(String value) {
        main.post(() -> {
            if (value.contains("未完成")) record(value);
            if (screen!=null) screen.withPeer(p -> p.connection(value));
        });
    }
    public void progress(ValidationPeer.TransferProgress v) {
        long now=SystemClock.elapsedRealtime();
        if (v.transferred<v.total && now-lastProgress<350) return;
        lastProgress=now;
        main.post(() -> {
            transfer=v.transferred==v.total ? "已传输 "+v.total+" 字节" :
                    String.format(Locale.getDefault(),"%d / %d KB · %.0f KB/s",v.transferred/1000,v.total/1000,
                            (double)v.transferred/Math.max(1,now-v.started));
            if (v.transferred==v.total) record(transfer);
            if (screen!=null) {
                screen.withPeer(p -> p.report(v));
                screen.feedback(transfer);
            }
            if (service!=null) service.update();
            release();
        });
    }
}
