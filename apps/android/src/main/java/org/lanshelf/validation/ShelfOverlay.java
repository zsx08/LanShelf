package org.lanshelf.validation;

import android.content.Intent;
import android.graphics.PixelFormat;
import android.view.*;
import android.widget.*;
import org.json.JSONObject;
import java.util.List;

final class ShelfOverlay {
    private final ShelfActivity owner;
    private final WindowManager manager;
    private final WindowManager.LayoutParams params=new WindowManager.LayoutParams(-2,-2,
            WindowManager.LayoutParams.TYPE_APPLICATION_OVERLAY,WindowManager.LayoutParams.FLAG_NOT_FOCUSABLE,
            PixelFormat.TRANSLUCENT);
    private final LinearLayout panel;
    private final Button handle;
    private float start;
    private int before;
    private boolean moved;

    ShelfOverlay(ShelfActivity a) {
        owner=a;
        manager=a.getSystemService(WindowManager.class);
        params.gravity=Gravity.END|Gravity.TOP;
        params.y=a.app.prefs.getInt("y",a.dp(160));
        panel=new LinearLayout(a);
        panel.setOrientation(LinearLayout.VERTICAL);
        android.graphics.drawable.GradientDrawable shell=new android.graphics.drawable.GradientDrawable();
        shell.setCornerRadius(a.dp(a.app.prefs.getBoolean("edge",false) ? 8 : 26));
        shell.setColor(0xf51c283c);
        panel.setBackground(shell);
        handle=button(a.app.prefs.getBoolean("edge",false) ? "‹" : "LS",this::toggle);
        handle.setBackgroundColor(0);
        handle.setMinWidth(0);
        handle.setMinimumWidth(0);
        handle.setWidth(a.dp(a.app.prefs.getBoolean("edge",false) ? 34 : 52));
        handle.setHeight(a.dp(52));
        handle.setPadding(0,0,0,0);
        handle.setContentDescription("展开中转栏，拖动调整位置");
        handle.setOnTouchListener((v,e) -> {
            switch (e.getActionMasked()) {
                case MotionEvent.ACTION_DOWN:
                    start=e.getRawY(); before=params.y; moved=false; break;
                case MotionEvent.ACTION_MOVE:
                    if (Math.abs(e.getRawY()-start)>a.dp(6)) moved=true;
                    if (moved) {
                        params.y=Math.max(0,Math.min(a.getResources().getDisplayMetrics().heightPixels-panel.getHeight(),
                                before+Math.round(e.getRawY()-start)));
                        manager.updateViewLayout(panel,params);
                    }
                    break;
                case MotionEvent.ACTION_UP:
                    if (!moved) v.performClick();
                    else a.app.prefs.edit().putInt("y",params.y).apply();
                    break;
                default: break;
            }
            return true;
        });
        manager.addView(panel,params);
    }

    private Button button(String label,Runnable click) {
        Button b=new Button(owner);
        b.setText(label);
        b.setTextColor(0xffffffff);
        b.setMaxWidth(owner.dp(240));
        b.setSingleLine(true);
        b.setBackgroundColor(0xff293750);
        b.setOnClickListener(v -> click.run());
        panel.addView(b);
        return b;
    }

    private void toggle() {
        if (panel.getChildCount()>1) panel.removeViews(1,panel.getChildCount()-1);
        else {
            button("打开中转栏",() -> owner.startActivity(new Intent(owner,ShelfActivity.class)));
            button("添加文件",() -> owner.startActivity(new Intent(owner,ShelfActivity.class).setAction("pick")));
            button("关闭悬浮栏",owner::hideOverlay);
            update(owner.entries);
        }
    }

    void update(List<JSONObject> entries) {
        if (panel.getChildCount()<4) return;
        panel.removeViews(4,panel.getChildCount()-4);
        TextView status=new TextView(owner);
        status.setTextColor(0xffffffff);
        status.setText(owner.app.transfer.isEmpty() ? "最近内容" : owner.app.transfer);
        panel.addView(status);
        for (int i=0;i<Math.min(3,entries.size());i++) {
            JSONObject item=entries.get(i);
            button(item.optString("name"),() -> owner.startActivity(new Intent(owner,ShelfActivity.class)
                    .setAction("item").putExtra("id",item.optString("id"))));
        }
    }

    void close() { manager.removeViewImmediate(panel); }
}
