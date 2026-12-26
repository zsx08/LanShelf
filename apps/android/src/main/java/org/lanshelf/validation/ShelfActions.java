package org.lanshelf.validation;

import android.app.AlertDialog;
import android.content.*;
import android.graphics.*;
import android.graphics.drawable.GradientDrawable;
import android.net.Uri;
import android.os.Bundle;
import android.view.*;
import android.widget.*;
import java.io.*;
import java.util.*;
import org.json.JSONObject;

final class ShelfActions {
    private final ShelfActivity a;
    private final ShelfApp app;
    private Uri pending;
    private static final java.util.concurrent.ExecutorService images=java.util.concurrent.Executors.newFixedThreadPool(2);

    ShelfActions(ShelfActivity owner,Bundle state) {
        a=owner;
        app=a.app;
        if (state!=null && state.containsKey("save")) pending=Uri.parse(state.getString("save"));
    }

    void saveState(Bundle state) {
        if (pending!=null) state.putString("save",pending.toString());
    }

    interface Job { void run() throws Exception; }

    private void ui(Job task) {
        app.main.post(() -> {
            if (a.isDestroyed() || a.isFinishing()) return;
            try { task.run(); }
            catch (Exception e) { a.feedback("无法打开，请检查目标应用和权限"); }
        });
    }

    private void run(Job job) {
        app.io.execute(() -> {
            try { job.run(); }
            catch (Exception e) { ui(() -> a.feedback(e instanceof IOException ?
                    "操作失败 · "+e.getMessage() : "操作失败，请检查授权或重新获取副本")); }
        });
    }

    View card(JSONObject e,boolean selected) {
        LinearLayout view=new LinearLayout(a);
        view.setOrientation(LinearLayout.VERTICAL);
        view.setFocusable(true);
        view.setPadding(a.dp(12),a.dp(12),a.dp(12),a.dp(12));
        GradientDrawable shape=new GradientDrawable();
        shape.setCornerRadius(a.dp(16));
        boolean light=app.prefs.getBoolean("light",false);
        if (app.prefs.getBoolean("follow",false)) light=(a.getResources().getConfiguration().uiMode
                & android.content.res.Configuration.UI_MODE_NIGHT_MASK)==android.content.res.Configuration.UI_MODE_NIGHT_NO;
        shape.setColor(light ? 0xffffffff : 0xff202a3b);
        if (selected) shape.setStroke(a.dp(3),0xff578eff);
        view.setBackground(shape);
        String name=e.optString("name");
        String kind=e.optString("kind");
        if ("image".equals(kind) && e.optBoolean("available",true)) {
            ImageView image=new ImageView(a);
            image.setContentDescription(name);
            image.setScaleType(ImageView.ScaleType.CENTER_CROP);
            view.addView(image,new LinearLayout.LayoutParams(-1,a.dp(100)));
            image.post(() -> {
                if (!image.isAttachedToWindow()) return;
                images.execute(() -> {
                    try {
                        String path=app.file(e).getPath();
                        BitmapFactory.Options options=new BitmapFactory.Options();
                        options.inJustDecodeBounds=true;
                        BitmapFactory.decodeFile(path,options);
                        if (options.outWidth<=0 || options.outHeight<=0) return;
                        options.inSampleSize=1;
                        while (Math.max(options.outWidth,options.outHeight)/options.inSampleSize>480)
                            options.inSampleSize*=2;
                        options.inJustDecodeBounds=false;
                        Bitmap thumbnail=BitmapFactory.decodeFile(path,options);
                        ui(() -> image.setImageBitmap(thumbnail));
                    } catch (Exception ex) { ui(() -> image.setVisibility(View.GONE)); }
                });
            });
        }
        TextView title=new TextView(a);
        title.setTextSize(16);
        title.setMaxLines(3);
        String type=kind.equals("link") ? "↗ " : kind.equals("file") ? "▤ " : "";
        title.setText((selected ? "✓ " : "")+(e.optBoolean("pinned") ? "★ " : "")+type+name
                +(e.has("text") ? "\n"+e.optString("text") : ""));
        view.addView(title);
        TextView info=new TextView(a);
        String origin=e.optString("origin");
        String from=app.session==null || origin.isEmpty() || origin.equals(app.session.pin) ? "本机" : origin.substring(0,8);
        info.setText((e.optBoolean("available",true) ? android.text.format.Formatter.formatFileSize(a,e.optLong("size"))
                : e.optBoolean("over") ? "超过单文件或缓存上限" : "副本暂不可用")+" · "+from+" · "+android.text.format.DateFormat.format("MM-dd HH:mm",e.optLong("created")));
        info.setTextSize(12);
        view.addView(info);
        return view;
    }

    void menu(JSONObject e) {
        Map<String,Runnable> choices=new LinkedHashMap<>();
        String id=e.optString("id");
        boolean shared=e.optBoolean("shared");
        if (e.optBoolean("available",true)) {
            choices.put("预览",() -> preview(e));
            choices.put("分享",() -> share(Collections.singletonList(e)));
            choices.put("复制",() -> clip(e,false));
            choices.put("跨应用拖出",() -> clip(e,true));
            choices.put("另存为",() -> create(e));
            if (shared) {
                choices.put(e.optBoolean("pinned") ? "取消固定" : "固定至到期",() -> local(id,"pin"));
                if (!e.optBoolean("pinned")) choices.put("清除本机副本",() -> confirm("本机副本可能是最后一份，仍清除？",() -> local(id,"clear")));
            }
        } else choices.put("下次同步重新获取",() -> local(id,"retry"));
        choices.put("详细信息",() -> show(e.optString("name"),e.optLong("size")+" 字节\n"+ExportProvider.mime(e)
                +"\n来源 "+e.optString("origin","旧版本地条目")+"\nSHA-256 "+e.optString("sha256","无")
                +(shared ? "\n到期 "+new Date(e.optLong("expires")) : "")));
        if (shared) {
            choices.put("仅在本机隐藏",() -> local(id,"hide"));
            choices.put("从共享中转栏删除",() -> confirm("删除所有设备上的共享条目？已另存的文件会保留。",
                    () -> run(() -> app.session.shared.delete(id))));
        }
        String[] labels=choices.keySet().toArray(new String[0]);
        new AlertDialog.Builder(a).setTitle(e.optString("name")).setItems(labels,(d,i) -> choices.get(labels[i]).run()).show();
    }

    void local(String id,String action) { run(() -> app.session.shared.local(id,action)); }

    void confirm(String text,Runnable go) {
        new AlertDialog.Builder(a).setMessage(text).setNegativeButton("取消",null)
                .setPositiveButton("确认",(d,i) -> go.run()).show();
    }

    private void show(String title,String value) {
        new AlertDialog.Builder(a).setTitle(title).setMessage(value).setPositiveButton("关闭",null).show();
    }

    private void preview(JSONObject e) {
        run(() -> {
            if (e.has("text")) {
                String value=app.text(e);
                ui(() -> show(e.optString("name"),value));
            } else {
                Uri uri=ExportProvider.prepare(app,e);
                ui(() -> a.startActivity(new Intent(Intent.ACTION_VIEW).setDataAndType(uri,ExportProvider.mime(e))
                        .addFlags(Intent.FLAG_GRANT_READ_URI_PERMISSION)));
            }
        });
    }

    void share(List<JSONObject> group) {
        if (group.size()>128) { a.feedback("一次最多分享 128 项"); return; }
        run(() -> {
            boolean allText=group.stream().allMatch(e -> e.has("text"));
            Intent intent=new Intent(Intent.ACTION_SEND);
            if (allText) {
                StringBuilder out=new StringBuilder();
                for (JSONObject e:group) {
                    if (out.length()>0) out.append('\n');
                    out.append(app.text(e));
                    if (out.length()>200000) throw new IOException("分享文本过长，请另存为文件");
                }
                intent.setType("text/plain").putExtra(Intent.EXTRA_TEXT,out.toString());
            } else {
                ArrayList<Uri> uris=new ArrayList<>();
                for (JSONObject e:group) uris.add(ExportProvider.prepare(app,e));
                ClipData data=ClipData.newUri(a.getContentResolver(),"LanShelf",uris.get(0));
                for (int i=1;i<uris.size();i++) data.addItem(new ClipData.Item(uris.get(i)));
                intent.setClipData(data);
                intent.addFlags(Intent.FLAG_GRANT_READ_URI_PERMISSION);
                if (uris.size()==1) intent.setType(ExportProvider.mime(group.get(0))).putExtra(Intent.EXTRA_STREAM,uris.get(0));
                else intent.setAction(Intent.ACTION_SEND_MULTIPLE).setType("*/*").putParcelableArrayListExtra(Intent.EXTRA_STREAM,uris);
            }
            ui(() -> a.startActivity(Intent.createChooser(intent,"分享至")));
        });
    }

    private void clip(JSONObject e,boolean drag) {
        run(() -> {
            ClipData data=e.has("text") ? ClipData.newPlainText("LanShelf",app.text(e)) :
                    ClipData.newUri(a.getContentResolver(),"LanShelf",ExportProvider.prepare(app,e));
            ui(() -> {
                if (!drag) {
                    a.getSystemService(ClipboardManager.class).setPrimaryClip(data);
                    a.feedback("已复制");
                    return;
                }
                Button handle=new Button(a);
                handle.setText("长按并拖向分屏应用");
                AlertDialog dialog=new AlertDialog.Builder(a).setView(handle).setNegativeButton("关闭",null).show();
                handle.setOnDragListener((v,event) -> {
                    if (event.getAction()==DragEvent.ACTION_DRAG_ENDED) {
                        dialog.dismiss();
                        a.feedback(event.getResult() ? "目标已接受" : "已取消或目标未接受");
                    }
                    return event.getAction()!=DragEvent.ACTION_DROP;
                });
                handle.setOnLongClickListener(v -> {
                    if (!v.startDragAndDrop(data,new View.DragShadowBuilder(v),this,
                            View.DRAG_FLAG_GLOBAL | (e.has("text") ? 0 : View.DRAG_FLAG_GLOBAL_URI_READ)))
                        handle.setText("无法拖出，请使用系统分享");
                    return true;
                });
            });
        });
    }

    private void create(JSONObject e) {
        run(() -> {
            Uri uri=ExportProvider.prepare(app,e);
            ui(() -> {
                pending=uri;
                a.startActivityForResult(new Intent(Intent.ACTION_CREATE_DOCUMENT).addCategory(Intent.CATEGORY_OPENABLE)
                        .setType(ExportProvider.mime(e)).putExtra(Intent.EXTRA_TITLE,e.optString("name")),22);
            });
        });
    }

    void save(Uri target) {
        Uri source=pending;
        pending=null;
        if (source==null || target==null) return;
        run(() -> {
            try (InputStream in=a.getContentResolver().openInputStream(source);
                 OutputStream out=a.getContentResolver().openOutputStream(target,"wt")) {
                if (in==null || out==null) throw new IOException("无法打开文件");
                byte[] buffer=new byte[65536];
                int count;
                while ((count=in.read(buffer))!=-1) out.write(buffer,0,count);
            }
            ui(() -> a.feedback("已保存"));
        });
    }
}
