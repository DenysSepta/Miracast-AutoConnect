package dev.miracast.lab;

import android.app.Activity;
import android.content.Intent;
import android.graphics.Color;
import android.os.Bundle;
import android.util.Log;
import android.view.Gravity;
import android.widget.LinearLayout;
import android.widget.TextView;

/** A visible assertion inside the guest, with no network or casting capability. */
public final class Receiver extends Activity {
    private void label(LinearLayout layout, String text, int size, int color) {
        TextView item = new TextView(this);
        item.setText(text);
        item.setTextSize(size);
        item.setTextColor(color);
        item.setGravity(Gravity.CENTER);
        item.setPadding(0, 10, 0, 10);
        layout.addView(item);
    }

    @Override public void onCreate(Bundle state) {
        super.onCreate(state);
        LinearLayout page = new LinearLayout(this);
        page.setOrientation(LinearLayout.VERTICAL);
        page.setGravity(Gravity.CENTER);
        page.setBackgroundColor(Color.rgb(21, 24, 32));
        label(page, "MIRACAST  /  DEV     +     ANDROID TV LAB", 15, 0xff9baeff);
        label(page, "Test receiver opened", 34, 0xfff1f4fa);
        label(page, "Virtual TV   •   No screen projection", 17, 0xff85e5cf);
        setContentView(page);
        Log.i("LabReceiver", "Opened");
    }

    @Override protected void onNewIntent(Intent intent) {
        super.onNewIntent(intent);
        Log.i("LabReceiver", "Reopened");
    }
}
