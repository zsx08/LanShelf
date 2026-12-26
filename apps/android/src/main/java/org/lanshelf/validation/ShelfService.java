package org.lanshelf.validation;

import android.app.*;
import android.content.*;
import android.os.*;

public final class ShelfService extends Service {
    private ShelfApp app;
    private NotificationManager manager;
    private final Runnable refresh=() -> {
        if (app.service==this && manager.areNotificationsEnabled()) manager.notify(11,notification());
    };

    @Override public IBinder onBind(Intent i) { return null; }
    @Override public void onCreate() {
        super.onCreate();
        app=(ShelfApp)getApplication();
        manager=getSystemService(NotificationManager.class);
        manager.createNotificationChannel(new NotificationChannel("lan","设备连接",NotificationManager.IMPORTANCE_LOW));
        manager.createNotificationChannel(new NotificationChannel("receive","收到内容",NotificationManager.IMPORTANCE_DEFAULT));
        try {
            startForeground(11,notification());
            app.service=this;
            app.problem="";
            app.startNetwork();
            app.changed();
        } catch (RuntimeException e) {
            app.problem="后台连接受限，请在应用内重试";
            app.message(app.problem);
            stopSelf();
        }
    }

    @Override public int onStartCommand(Intent intent,int flags,int startId) {
        if (intent!=null && "stop".equals(intent.getAction())) {
            app.prefs.edit().putBoolean("background",false).apply();
            stopSelf();
        } else if (intent!=null && "cancel".equals(intent.getAction())) {
            ShelfSession active=app.session;
            if (active!=null) try { active.peer.cancelTransfer(); }
            catch (java.io.IOException e) { app.message("取消传输失败"); }
        }
        return START_NOT_STICKY;
    }

    private PendingIntent launch(String action) {
        return PendingIntent.getActivity(this,0,new Intent(this,ShelfActivity.class).setAction(action),
                PendingIntent.FLAG_IMMUTABLE);
    }

    private Notification.Action action(String name,String text) {
        PendingIntent pending=PendingIntent.getService(this,0,new Intent(this,ShelfService.class).setAction(name),
                PendingIntent.FLAG_IMMUTABLE);
        return new Notification.Action.Builder(null,text,pending).build();
    }

    private Notification notification() {
        return new Notification.Builder(this,"lan").setSmallIcon(android.R.drawable.stat_notify_sync)
                .setContentTitle("LanShelf · 后台连接").setOngoing(true).setOnlyAlertOnce(true)
                .setContentText(app.transfer.isEmpty() ? "等待可信设备" : app.transfer)
                .setContentIntent(launch("open"))
                .addAction(new Notification.Action.Builder(null,"添加",launch("pick")).build())
                .addAction(action("cancel","取消传输")).addAction(action("stop","停止后台连接")).build();
    }

    void update() {
        if (!app.main.hasCallbacks(refresh)) app.main.postDelayed(refresh,250);
    }

    void received() {
        if (manager.areNotificationsEnabled() && app.prefs.getBoolean("notify",true))
            manager.notify(12,new Notification.Builder(this,"receive").setSmallIcon(android.R.drawable.stat_sys_download_done)
                    .setContentTitle("LanShelf").setContentText("已收到并校验新内容").setAutoCancel(true)
                    .setOnlyAlertOnce(true).setContentIntent(launch("open")).build());
    }

    // API 35 callback. connectedDevice does not use the dataSync timeout.
    public void onTimeout(int startId,int type) {
        app.problem="系统已结束后台连接，请重新打开应用";
        stopSelf();
    }

    @Override public void onDestroy() {
        app.main.removeCallbacks(refresh);
        app.service=null;
        app.changed();
        app.release();
        super.onDestroy();
    }
}
