package org.lanshelf.validation;

import android.app.Activity;
import android.app.AlertDialog;
import android.content.ClipData;
import android.content.ClipboardManager;
import android.content.Intent;
import android.graphics.PixelFormat;
import android.net.Uri;
import android.os.Build;
import android.os.Bundle;
import android.os.Handler;
import android.os.Looper;
import android.os.Parcelable;
import android.provider.Settings;
import android.view.DragAndDropPermissions;
import android.view.DragEvent;
import android.view.Gravity;
import android.view.View;
import android.view.WindowManager;
import android.widget.Button;
import android.widget.CheckBox;
import android.widget.EditText;
import android.widget.LinearLayout;
import android.widget.ScrollView;
import android.widget.TextView;

import org.json.JSONException;
import org.json.JSONObject;

import java.io.IOException;
import java.security.GeneralSecurityException;
import java.util.ArrayList;
import java.util.LinkedHashSet;
import java.util.List;
import java.util.Set;
import java.util.concurrent.ExecutorService;
import java.util.concurrent.Executors;

@SuppressWarnings("deprecation")
public final class ShelfActivity extends Activity {
    private static final int BATCH_LIMIT = 128;
    ShelfApp app;
    List<JSONObject> entries=new ArrayList<>();
    private final Handler ui=new Handler(Looper.getMainLooper());
    private final Runnable refreshSoon=this::refresh;
    private LinearLayout rows;
    private TextView status, mode;
    private ShelfOverlay overlay;
    private JSONObject selectedFile;
    private int rowsShown=60;
    private boolean finished;
    private ShelfActions actions;
    private final Set<String> chosen=new LinkedHashSet<>();
    private String pendingItem;
    private AlertDialog peerDialog;
    private PeerDialog peerController;

    @Override
    public void onCreate(Bundle state) {
        app=(ShelfApp)getApplication();
        boolean light=app.prefs.getBoolean("light",false);
        if (app.prefs.getBoolean("follow",false)) light=(getResources().getConfiguration().uiMode
                & android.content.res.Configuration.UI_MODE_NIGHT_MASK)==android.content.res.Configuration.UI_MODE_NIGHT_NO;
        if (light) setTheme(android.R.style.Theme_Material_Light_NoActionBar);
        super.onCreate(state);
        actions=new ShelfActions(this,state);
        LinearLayout layout=new LinearLayout(this);
        layout.setOrientation(LinearLayout.VERTICAL);
        layout.setBackgroundColor(light ? 0xfff4f6fa : 0xff111622);
        layout.setPadding(dp(14),dp(32),dp(14),dp(28));
        TextView title=new TextView(this);
        title.setText("LanShelf");
        title.setTextSize(26);
        title.setTypeface(android.graphics.Typeface.DEFAULT_BOLD);
        layout.addView(title);
        mode=new TextView(this);
        layout.addView(mode);
        status=new TextView(this);
        status.setAccessibilityLiveRegion(View.ACCESSIBILITY_LIVE_REGION_POLITE);
        status.setText("点击查看操作，长按多选");
        layout.addView(status);
        android.widget.HorizontalScrollView tools=new android.widget.HorizontalScrollView(this);
        LinearLayout line=new LinearLayout(this);
        tools.addView(line);
        layout.addView(tools);
        tool(line,"＋ 文件",this::pick);
        tool(line,"文本",this::input);
        tool(line,"设备",() -> {
            if (app.session!=null && (peerDialog==null || !peerDialog.isShowing())) {
                peerController=new PeerDialog(this,app.local,selectedFile,app.session);
                peerDialog=peerController.show();
            }
        });
        tool(line,"设置",this::editSettings);
        LinearLayout second=new LinearLayout(this);
        android.widget.HorizontalScrollView more=new android.widget.HorizontalScrollView(this);
        more.addView(second);
        layout.addView(more);
        tool(second,"帮助",this::guide);
        tool(second,"悬浮栏",this::toggleOverlay);
        tool(second,"视图",() -> {
            app.prefs.edit().putBoolean("grid",!app.prefs.getBoolean("grid",getResources().getConfiguration().screenWidthDp>=600)).apply();
            render(entries);
        });
        tool(second,"传输记录",() -> new AlertDialog.Builder(this).setTitle("本次运行")
                .setMessage(app.history.isEmpty() ? "暂无传输" : String.join("\n",app.history))
                .setPositiveButton("关闭",null).show());
        tool(second,"批量分享",() -> {
            List<JSONObject> group=new ArrayList<>();
            for (JSONObject e:entries) if (chosen.contains(e.optString("id"))) group.add(e);
            if (group.isEmpty()) feedback("请先长按选择条目");
            else actions.share(group);
        });
        tool(second,"取消选择",() -> { chosen.clear(); render(entries); });
        ScrollView scroll = new ScrollView(this);
        rows = new LinearLayout(this);
        rows.setOrientation(LinearLayout.VERTICAL);
        scroll.addView(rows);
        layout.addView(scroll, new LinearLayout.LayoutParams(-1, 0, 1));
        layout.setOnDragListener((view, event) -> handleDrag(event));
        setContentView(layout);

        app.startNetwork();
        if (state==null) {
            handleShare(getIntent());
            if (Intent.ACTION_MAIN.equals(getIntent().getAction()) && !app.prefs.getBoolean("introduced",false)) guide();
        }
    }

    private void guide() {
        String summary="LanShelf · Android "+Build.VERSION.SDK_INT+" · TCP "+ValidationPeer.PORT+" · UDP 48235"
                +"\n发现 "+(app.session==null ? 0 : app.session.devices.size())+" 台 · 后台连接 "+(app.service!=null)
                +" · 通知 "+getSystemService(android.app.NotificationManager.class).areNotificationsEnabled();
        new AlertDialog.Builder(this).setTitle("开始共享 · Getting started")
                .setMessage("两端连接同一 Wi-Fi，在设备页互读二维码或核对完整指纹。一端允许，另一端发起配对。"
                        +"配对后再添加文件。发现失败可手输 IPv4，检查访客隔离、VPN 和防火墙。\n\n"
                        +"Pair before adding items. Verify both fingerprints, allow on one side and connect on the other.\n\n"+summary)
                .setNeutralButton("复制脱敏诊断",(d,i) -> getSystemService(ClipboardManager.class)
                        .setPrimaryClip(ClipData.newPlainText("LanShelf",summary)))
                .setPositiveButton("知道了",(d,i) -> app.prefs.edit().putBoolean("introduced",true).apply()).show();
    }

    private void tool(LinearLayout line,String label,Runnable action) {
        Button b=new Button(this);
        b.setText(label);
        b.setMinWidth(dp(66));
        b.setOnClickListener(v -> action.run());
        line.addView(b);
    }

    @Override protected void onStart() {
        super.onStart();
        app.screen=this;
        app.startNetwork();
        refresh();
    }

    @Override protected void onResume() {
        super.onResume();
        if (app.prefs.getBoolean("background",false) && app.service==null) background();
        if (overlay!=null && !Settings.canDrawOverlays(this)) hideOverlay();
        if (app.prefs.getBoolean("overlay",false) && overlay==null && Settings.canDrawOverlays(this)) toggleOverlay();
    }

    private void background() {
        try { startForegroundService(new Intent(this,ShelfService.class)); }
        catch (RuntimeException e) { feedback("系统限制后台连接，请保持应用打开"); }
    }

    @Override protected void onStop() {
        if (app.screen==this) app.screen=null;
        app.release();
        super.onStop();
    }

    @Override protected void onNewIntent(Intent intent) {
        super.onNewIntent(intent);
        setIntent(intent);
        handleShare(intent);
    }

    @Override protected void onDestroy() {
        finished=true;
        ui.removeCallbacks(refreshSoon);
        if (peerDialog!=null) peerDialog.dismiss();
        if (overlay!=null) overlay.close();
        if (app.floating==this) app.floating=null;
        super.onDestroy();
    }

    void schedule() {
        ui.removeCallbacks(refreshSoon);
        ui.postDelayed(refreshSoon,250);
    }

    void feedback(String message) { status.setText(message); }

    void withPeer(java.util.function.Consumer<PeerDialog> update) {
        if (peerDialog!=null && peerDialog.isShowing() && !finished) update.accept(peerController);
    }

    void pick() {
        startActivityForResult(new Intent(Intent.ACTION_OPEN_DOCUMENT).setType("*/*")
                .addCategory(Intent.CATEGORY_OPENABLE).putExtra(Intent.EXTRA_ALLOW_MULTIPLE,true),21);
    }

    private void input() {
        EditText field=new EditText(this);
        field.setHint("输入或粘贴文本、网址");
        new AlertDialog.Builder(this).setTitle("添加到共享中转栏").setView(field)
                .setNegativeButton("取消",null).setPositiveButton("添加",(d,i) ->
                        enqueue(new LinkedHashSet<>(),field.getText().toString(),null)).show();
    }

    @Override protected void onSaveInstanceState(Bundle state) {
        actions.saveState(state);
        super.onSaveInstanceState(state);
    }

    @Override @SuppressWarnings("deprecation")
    protected void onActivityResult(int requestCode,int resultCode,Intent data) {
        super.onActivityResult(requestCode,resultCode,data);
        if (resultCode!=RESULT_OK) return;
        if (requestCode==21 && data!=null) {
            Set<Uri> uris=new LinkedHashSet<>();
            if (data.getData()!=null) uris.add(data.getData());
            try { addClip(data.getClipData(),uris); enqueue(uris,null,null); }
            catch (IllegalArgumentException e) { feedback(e.getMessage()); }
        } else if (requestCode==22 && data!=null) actions.save(data.getData());
        else if (peerDialog!=null && peerDialog.isShowing()) peerController.readQrResult(requestCode,data);
    }

    private void handleShare(Intent intent) {
        String action = intent.getAction();
        if ("pick".equals(action)) { pick(); return; }
        if ("item".equals(action)) { pendingItem=intent.getStringExtra("id"); refresh(); return; }
        if (!Intent.ACTION_SEND.equals(action) && !Intent.ACTION_SEND_MULTIPLE.equals(action)) {
            return;
        }
        try {
            Set<Uri> uris = new LinkedHashSet<>();
            if (Intent.ACTION_SEND_MULTIPLE.equals(action)) {
                ArrayList<? extends Parcelable> streams;
                if (Build.VERSION.SDK_INT >= 33) {
                    streams = intent.getParcelableArrayListExtra(Intent.EXTRA_STREAM, Uri.class);
                } else {
                    streams = legacyMultipleStreams(intent);
                }
                if (streams != null) {
                    for (Parcelable value : streams) {
                        if (value instanceof Uri) {
                            uris.add((Uri) value);
                        }
                        requireBatchLimit(uris);
                    }
                }
            } else {
                Parcelable stream = Build.VERSION.SDK_INT >= 33
                        ? intent.getParcelableExtra(Intent.EXTRA_STREAM, Uri.class) : legacyStream(intent);
                if (stream instanceof Uri) {
                    uris.add((Uri) stream);
                }
            }
            String text = addClip(intent.getClipData(), uris);
            if (text == null) {
                CharSequence extra = intent.getCharSequenceExtra(Intent.EXTRA_TEXT);
                text = extra == null ? null : extra.toString();
            }
            enqueue(uris, text, null);
        } catch (IllegalArgumentException | android.os.BadParcelableException error) {
            status.setText("无法读取分享内容。请从来源应用重试。");
        }
    }

    @SuppressWarnings("deprecation")
    private static ArrayList<? extends Parcelable> legacyMultipleStreams(Intent intent) {
        return intent.getParcelableArrayListExtra(Intent.EXTRA_STREAM);
    }

    @SuppressWarnings("deprecation")
    private static Parcelable legacyStream(Intent intent) {
        return intent.getParcelableExtra(Intent.EXTRA_STREAM);
    }

    private boolean handleDrag(DragEvent event) {
        switch (event.getAction()) {
            case DragEvent.ACTION_DRAG_STARTED:
                if (event.getLocalState()==actions) return false;
                feedback("松开放入共享中转栏");
                return event.getClipDescription() != null &&
                        event.getClipDescription().hasMimeType("*/*");
            case DragEvent.ACTION_DROP:
                DragAndDropPermissions grant = requestDragAndDropPermissions(event);
                try {
                    Set<Uri> uris = new LinkedHashSet<>();
                    String text = addClip(event.getClipData(), uris);
                    return enqueue(uris, text, grant);
                } catch (IllegalArgumentException error) {
                    if (grant != null) {
                        grant.release();
                    }
                    status.setText(error.getMessage());
                    return false;
                }
            default:
                return true;
        }
    }

    private static String addClip(ClipData clip, Set<Uri> uris) {
        String text = null;
        if (clip != null) {
            for (int index = 0; index < clip.getItemCount(); index++) {
                ClipData.Item item = clip.getItemAt(index);
                if (item.getUri() != null) {
                    uris.add(item.getUri());
                    requireBatchLimit(uris);
                }
                if (text == null && item.getText() != null) {
                    text = item.getText().toString();
                }
            }
        }
        return text;
    }

    private static void requireBatchLimit(Set<Uri> uris) {
        if (uris.size() > BATCH_LIMIT) {
            throw new IllegalArgumentException("每次最多添加 128 个文件。");
        }
    }

    private boolean enqueue(Set<Uri> uris, String text, DragAndDropPermissions grant) {
        if (uris.isEmpty() && (text == null || text.isEmpty())) {
            if (grant != null) {
                grant.release();
            }
            status.setText("来源应用没有提供可导入的内容。");
            return false;
        }
        status.setText("正在导入…");
        app.io.execute(() -> {
            int saved = 0;
            int failed = 0;
            String failure = "";
            try {
                ShelfSession active = app.session;
                if (active == null) {
                    runOnUiThread(() -> status.setText("共享中转栏暂不可用。"));
                    return;
                }
                for (Uri uri : uris) {
                    try {
                        active.shared.importUri(uri);
                        saved++;
                    } catch (IOException | JSONException | GeneralSecurityException error) {
                        failed++;
                        failure = error.getMessage();
                    } catch (RuntimeException error) {
                        failed++;
                        failure = "来源应用未授权读取或无法打开文件。";
                    }
                }
                if (uris.isEmpty()) {
                    try {
                        active.shared.importText(text);
                        saved++;
                    } catch (IOException | JSONException | GeneralSecurityException error) {
                        failed++;
                        failure = error.getMessage();
                    }
                }
            } finally {
                if (grant != null) {
                    grant.release();
                }
            }
            String result = failed == 0 ? "已添加 " + saved + " 项" :
                    "已添加 " + saved + " 项，失败 " + failed + " 项。" + failure;
            runOnUiThread(() -> {
                if (!isDestroyed()) {
                    status.setText(result);
                    app.record(result);
                }
            });
            refresh();
        });
        return true;
    }

    private void refresh() {
        app.io.execute(() -> {
            try {
                List<JSONObject> entries = app.session == null ? new ArrayList<>() : app.session.shared.list();
                entries.addAll(app.local.list());
                runOnUiThread(() -> {
                    if (!isDestroyed()) {
                        render(entries);
                    }
                });
            } catch (IOException | JSONException | GeneralSecurityException error) {
                runOnUiThread(() -> {
                    if (!isDestroyed()) {
                        status.setText("无法读取本地中转栏。");
                    }
                });
            }
        });
    }

    private void render(List<JSONObject> items) {
        entries=items;
        chosen.removeIf(id -> entries.stream().noneMatch(e -> e.optString("id").equals(id)));
        rows.removeAllViews();
        if (overlay!=null) overlay.update(entries);
        boolean restricted=getSystemService(android.app.ActivityManager.class).isBackgroundRestricted();
        mode.setText((app.session==null ? "正在启动" : app.service!=null ? "后台连接中" : "前台按需运行")
                + (restricted ? " · 系统限制后台" : "") + "  " + app.problem);
        if (entries.isEmpty()) {
            TextView empty=new TextView(this);
            empty.setText("中转栏为空\n从其他应用分享、分屏拖入，或点击上方添加。\n先在「设备」配对，再添加要同步的内容。");
            empty.setPadding(0,dp(48),0,0);
            empty.setGravity(Gravity.CENTER);
            rows.addView(empty);
        }
        int width=getResources().getConfiguration().screenWidthDp;
        int columns=app.prefs.getBoolean("grid",width>=600) ? Math.max(2,Math.min(5,width/180)) : 1;
        LinearLayout line=null;
        int index=0;
        for (JSONObject entry:entries.subList(0,Math.min(rowsShown,entries.size()))) {
            if (index++%columns==0) { line=new LinearLayout(this); line.setWeightSum(columns); rows.addView(line); }
            String id=entry.optString("id");
            View card=actions.card(entry,chosen.contains(id));
            LinearLayout.LayoutParams lp=new LinearLayout.LayoutParams(0,-1,1);
            lp.setMargins(dp(3),dp(4),dp(3),dp(4));
            line.addView(card,lp);
            card.setOnLongClickListener(v -> {
                if (!chosen.remove(id)) chosen.add(id);
                feedback("已选 "+chosen.size()+" 项");
                render(entries);
                return true;
            });
            card.setOnClickListener(v -> {
                if (!chosen.isEmpty()) { v.performLongClick(); return; }
                selectedFile=entry;
                actions.menu(entry);
            });
            if (id.equals(pendingItem)) { pendingItem=null; actions.menu(entry); }
        }
        if (rowsShown<entries.size()) tool(rows,"显示更多",() -> { rowsShown+=60; render(entries); });
    }

    private void editSettings() {
        if (app.session == null) {
            return;
        }
        ShelfSettings options = app.session.shared.settings();
        LinearLayout panel = new LinearLayout(this);
        panel.setOrientation(LinearLayout.VERTICAL);
        panel.setPadding(dp(20), 0, dp(20), 0);
        java.util.Map<String,Long> sizes=new java.util.HashMap<>(), pins=new java.util.HashMap<>();
        int expiring=0;
        for (JSONObject item:entries) {
            if (item.optBoolean("available",true)) {
                sizes.put(item.optString("sha256"),item.optLong("size"));
                if (item.optBoolean("pinned")) pins.put(item.optString("sha256"),item.optLong("size"));
            }
            if (item.optLong("expires",Long.MAX_VALUE)<System.currentTimeMillis()+3600000L) expiring++;
        }
        TextView stats=new TextView(this);
        stats.setText("可见副本去重后 "+sizes.size()+" 项 · "+android.text.format.Formatter.formatFileSize(this,
                sizes.values().stream().mapToLong(Long::longValue).sum())+" · 固定 "+android.text.format.Formatter.formatFileSize(this,
                pins.values().stream().mapToLong(Long::longValue).sum())+" · 1 小时内到期 "+expiring+" 项");
        panel.addView(stats);
        EditText retention = settingInput(panel, "新条目保留分钟（0 永久）", options.retention() / 60_000);
        EditText limit = settingInput(panel, "单文件上限（MB）", options.fileLimit() / 1_000_000);
        EditText capacity = settingInput(panel, "共享缓存上限（MB）", options.capacity() / 1_000_000);
        EditText alias=new EditText(this);
        alias.setSingleLine(true);
        alias.setHint("局域网可见名称（重启生效）");
        alias.setFilters(new android.text.InputFilter[]{new android.text.InputFilter.LengthFilter(24)});
        alias.setText(app.prefs.getString("name","Android"));
        panel.addView(alias);
        EditText port=settingInput(panel,"TCP 端口（全部设备一致，重启生效）",app.prefs.getInt("port",48234));
        CheckBox catchUp = new CheckBox(this);
        catchUp.setText("自动补齐共享条目");
        catchUp.setChecked(options.catchUp());
        panel.addView(catchUp);
        CheckBox reconnect=option(panel,"离线后自动重连","reconnect",true);
        CheckBox retry=option(panel,"同步失败后重试","retry",true);
        CheckBox follow=option(panel,"跟随系统主题（覆盖下方选择）","follow",false);
        CheckBox background=option(panel,"后台连接（持续通知）","background",false);
        CheckBox notify=option(panel,"接收提醒","notify",true);
        CheckBox light=option(panel,"浅色模式","light",false);
        CheckBox edge=option(panel,"边缘悬浮入口","edge",false);
        tool(panel,"重置本机身份",() -> actions.confirm("将退出并启用新身份和空中转栏，需要重新配对。原缓存将隔离保留，请先另存重要文件。",app::resetIdentity));
        tool(panel,"恢复默认设置",() -> actions.confirm("重置显示与同步设置？文件和可信设备将保留。",() -> {
            getSharedPreferences("shared-shelf",MODE_PRIVATE).edit().clear().apply();
            app.prefs.edit().clear().apply();
            stopService(new Intent(this,ShelfService.class));
            recreate();
        }));
        tool(panel,"恢复本机隐藏条目",() -> actions.local(null,"restore"));
        tool(panel,"清理未固定副本",() -> actions.confirm("将清理本机未固定副本，可能是最后一份。",() -> actions.local(null,"clear")));
        ScrollView scroll=new ScrollView(this);
        scroll.addView(panel);
        AlertDialog dialog = new AlertDialog.Builder(this).setTitle("同步与缓存设置").setView(scroll)
                .setNegativeButton("取消", null).setPositiveButton("保存", null).create();
        dialog.show();
        dialog.getButton(AlertDialog.BUTTON_POSITIVE).setOnClickListener(view -> {
            try {
                int tcp=Integer.parseInt(port.getText().toString());
                if (tcp<1024 || tcp>65535) { port.setError("请输入 1024–65535"); return; }
                options.save(Integer.parseInt(retention.getText().toString()), Long.parseLong(limit.getText().toString()),
                        Long.parseLong(capacity.getText().toString()), catchUp.isChecked());
                boolean reload=follow.isChecked()!=app.prefs.getBoolean("follow",false) || light.isChecked()!=app.prefs.getBoolean("light",false)
                        || edge.isChecked()!=app.prefs.getBoolean("edge",false);
                app.prefs.edit().putString("name",alias.getText().toString().trim().isEmpty() ? "Android" : alias.getText().toString().trim()).putInt("port",tcp).putBoolean("light",light.isChecked()).putBoolean("edge",edge.isChecked())
                        .putBoolean("reconnect",reconnect.isChecked()).putBoolean("retry",retry.isChecked())
                        .putBoolean("follow",follow.isChecked()).putBoolean("background",background.isChecked()).putBoolean("notify",notify.isChecked()).apply();
                if (background.isChecked()) {
                    if (Build.VERSION.SDK_INT>=33 && checkSelfPermission(android.Manifest.permission.POST_NOTIFICATIONS)!=0)
                        requestPermissions(new String[]{android.Manifest.permission.POST_NOTIFICATIONS},31);
                    background();
                } else stopService(new Intent(this,ShelfService.class));
                if (reload) recreate();
                status.setText("已保存同步与缓存设置。");
                dialog.dismiss();
            } catch (IOException | NumberFormatException error) {
                capacity.setError(error instanceof NumberFormatException ? "请输入整数。" : error.getMessage());
            }
        });
    }

    private CheckBox option(LinearLayout panel,String label,String key,boolean initial) {
        CheckBox box=new CheckBox(this);
        box.setText(label);
        box.setChecked(app.prefs.getBoolean(key,initial));
        panel.addView(box);
        return box;
    }

    private EditText settingInput(LinearLayout panel, String title, long value) {
        TextView label = new TextView(this);
        label.setText(title);
        panel.addView(label);
        EditText input = new EditText(this);
        input.setSingleLine(true);
        input.setInputType(android.text.InputType.TYPE_CLASS_NUMBER);
        input.setText(Long.toString(value));
        panel.addView(input);
        return input;
    }

    private void toggleOverlay() {
        if (overlay!=null) { hideOverlay(); return; }
        app.prefs.edit().putBoolean("overlay",true).apply();
        try {
            if (!Settings.canDrawOverlays(this))
                startActivity(new Intent(Settings.ACTION_MANAGE_OVERLAY_PERMISSION,Uri.parse("package:"+getPackageName())));
            else { overlay=new ShelfOverlay(this); app.floating=this; }
        } catch (RuntimeException e) { feedback("系统未允许悬浮显示，仍可使用系统分享"); }
    }

    void hideOverlay() {
        app.prefs.edit().putBoolean("overlay",false).apply();
        if (overlay!=null) overlay.close();
        overlay=null;
        app.floating=null;
    }

    int dp(int value) {
        return Math.round(value * getResources().getDisplayMetrics().density);
    }
}
