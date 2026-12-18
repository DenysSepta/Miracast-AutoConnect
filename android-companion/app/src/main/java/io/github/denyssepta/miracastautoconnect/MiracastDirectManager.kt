package io.github.denyssepta.miracastautoconnect

import android.content.Context
import android.content.Intent
import android.provider.Settings
import android.util.Log
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.delay
import kotlinx.coroutines.launch
import java.net.DatagramPacket
import java.net.DatagramSocket
import java.net.InetAddress

class MiracastDirectManager(private val context: Context) {
    companion object {
        private const val TAG = "MiracastAutoConnect"
        private const val DEBOUNCE_MS = 2000L
        private const val BURST_COUNT = 3
        private const val BURST_DELAY_MS = 100L

        @Volatile
        private var lastSessionTimestamp = 0L

    }

    @Synchronized
    fun startDirectMiracastSession(): Boolean {
        val now = System.currentTimeMillis()
        if (now - lastSessionTimestamp < DEBOUNCE_MS) {
            Log.d(TAG, "Ignoring duplicate trigger (debounce active)")
            return true
        }
        val prefs = context.getSharedPreferences(NetworkConfig.PREFS_NAME, Context.MODE_PRIVATE)
        val key = prefs.getString(NetworkConfig.PREF_TRIGGER_SECRET, null).orEmpty()
        val pc = prefs.getString(NetworkConfig.PREF_PC_IP, null).orEmpty()
        val port = prefs.getInt(NetworkConfig.PREF_UDP_PORT, 0)
        if (!Trigger.keyPattern.matches(key) || pc.isBlank() || port !in 1..65535) {
            Log.w(TAG, "Use Sync to TV in AutoConnect 1.3 or later before connecting")
            return false
        }
        lastSessionTimestamp = now
        Log.i(TAG, "Receiver launch attempt result: ${openSystemMiracastReceiver()}")
        sendOOBTriggerToPC(pc, port, key)
        return true
    }

    fun openSystemMiracastReceiver(): Boolean {
        val preferences = context.getSharedPreferences(NetworkConfig.PREFS_NAME, Context.MODE_PRIVATE)
        val selectedPackage = preferences.getString(NetworkConfig.PREF_RECEIVER_PACKAGE, null)

        // An explicit user choice always wins. Never silently substitute another vendor app.
        if (!selectedPackage.isNullOrBlank()) {
            return try {
                val launchIntent = getReceiverLaunchIntent(selectedPackage)
                    ?: throw IllegalStateException("Selected package has no launchable activity")
                launchIntent.addFlags(Intent.FLAG_ACTIVITY_NEW_TASK or Intent.FLAG_ACTIVITY_REORDER_TO_FRONT)
                context.startActivity(launchIntent)
                Log.i(TAG, "Launched explicitly selected receiver package: $selectedPackage")
                true
            } catch (e: Exception) {
                Log.e(TAG, "Could not launch selected receiver package: $selectedPackage", e)
                false
            }
        }

        val vendorPackages = listOf(
            "com.xiaomi.mitv.smartshare",
            "com.samsung.android.smartmirroring",
            "com.mediatek.ww.wifidisplay",
            "com.mstar.android.miracast",
            "com.realtek.miracast",
            "com.actions.wifidisplay",
            "com.eostek.tv.player",
            "com.cvte.tv.miracast"
        )

        for (pkg in vendorPackages) {
            try {
                val launchIntent = getReceiverLaunchIntent(pkg)
                if (launchIntent != null) {
                    launchIntent.addFlags(Intent.FLAG_ACTIVITY_NEW_TASK or Intent.FLAG_ACTIVITY_REORDER_TO_FRONT)
                    context.startActivity(launchIntent)
                    Log.i(TAG, "Launched fallback vendor receiver package: $pkg")
                    return true
                }
            } catch (e: Exception) {
                Log.w(TAG, "Could not launch package: $pkg", e)
            }
        }

        val fallbackIntents = listOf(
            Intent(Settings.ACTION_CAST_SETTINGS).addFlags(Intent.FLAG_ACTIVITY_NEW_TASK),
            Intent().setClassName("com.android.settings", "com.android.settings.wfd.WifiDisplaySettings")
                .addFlags(Intent.FLAG_ACTIVITY_NEW_TASK),
            Intent("android.settings.WIFI_DISPLAY_SETTINGS").addFlags(Intent.FLAG_ACTIVITY_NEW_TASK),
            Intent("android.settings.CAST_SETTINGS").addFlags(Intent.FLAG_ACTIVITY_NEW_TASK)
        )

        for (intent in fallbackIntents) {
            try {
                context.startActivity(intent)
                Log.i(TAG, "Opened receiver/settings via intent: ${intent.action ?: intent.component}")
                return true
            } catch (e: Exception) {
                Log.w(TAG, "Fallback receiver intent failed", e)
            }
        }

        Log.w(TAG, "No compatible Miracast receiver activity was found")
        return false
    }

    private fun getReceiverLaunchIntent(packageName: String): Intent? {
        val packageManager = context.packageManager
        return packageManager.getLaunchIntentForPackage(packageName)
            ?: packageManager.getLeanbackLaunchIntentForPackage(packageName)
    }

    private fun sendOOBTriggerToPC(pc: String, port: Int, key: String) {
        CoroutineScope(Dispatchers.IO).launch {
            try {
                val data = Trigger.packet(key)
                val packet = DatagramPacket(data, data.size, InetAddress.getByName(pc), port)
                DatagramSocket().use { socket ->
                    socket.broadcast = false
                    repeat(BURST_COUNT) {
                        socket.send(packet)
                        if (it + 1 < BURST_COUNT) delay(BURST_DELAY_MS)
                    }
                }
                Log.i(TAG, "UDP trigger burst sent; target=$pc; port=$port")
            } catch (e: Exception) {
                Log.e(TAG, "Failed to send UDP trigger", e)
            }
        }
    }
}
