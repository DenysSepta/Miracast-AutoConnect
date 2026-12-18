package io.github.denyssepta.miracastautoconnect

import android.content.BroadcastReceiver
import android.content.Context
import android.content.Intent
import android.util.Log
import android.os.Handler
import android.os.Looper

/**
 * Configuration bridge for the Windows manager.
 * Only Android's shell/root identities (used by an explicitly authorized ADB session)
 * may change the companion configuration.
 */
class CompanionConfigReceiver : BroadcastReceiver() {
    override fun onReceive(context: Context, intent: Intent) {
        if (intent.action == NetworkConfig.CAPTURE_KEY_ACTION) {
            val enabled = intent.getBooleanExtra("enabled", false)
            val preferences = context.getSharedPreferences(NetworkConfig.PREFS_NAME, Context.MODE_PRIVATE)
            if (enabled) {
                // Use a persisted wall-clock deadline as well as a delayed callback.
                // Older callbacks must not disable a newer capture session, and
                // the deadline still expires if Android kills the process.
                val deadline = System.currentTimeMillis() + 15_000L
                val committed = preferences.edit()
                    .putBoolean(NetworkConfig.PREF_CAPTURE_KEY_LOGGING, true)
                    .putLong(NetworkConfig.PREF_CAPTURE_KEY_LOGGING_UNTIL, deadline)
                    .commit()
                if (!committed) return
                Handler(Looper.getMainLooper()).postDelayed({
                    if (preferences.getLong(NetworkConfig.PREF_CAPTURE_KEY_LOGGING_UNTIL, 0L) == deadline &&
                        System.currentTimeMillis() >= deadline
                    ) {
                        preferences.edit()
                            .putBoolean(NetworkConfig.PREF_CAPTURE_KEY_LOGGING, false)
                            .putLong(NetworkConfig.PREF_CAPTURE_KEY_LOGGING_UNTIL, 0L)
                            .apply()
                        Log.i(TAG, "Remote-key capture logging auto-disabled after timeout")
                    }
                }, 15_000L)
            } else {
                val committed = preferences.edit()
                    .putBoolean(NetworkConfig.PREF_CAPTURE_KEY_LOGGING, false)
                    .putLong(NetworkConfig.PREF_CAPTURE_KEY_LOGGING_UNTIL, 0L)
                    .commit()
                if (!committed) return
            }
            if (isOrderedBroadcast) setResultCode(CAPTURE_ACK)
            Log.i(TAG, "Remote-key capture logging ${if (enabled) "enabled" else "disabled"} by ADB")
            return
        }
        if (intent.action != NetworkConfig.CONFIG_ACTION) return

        val secret = intent.getStringExtra(NetworkConfig.PREF_TRIGGER_SECRET) ?: return
        if (!Trigger.keyPattern.matches(secret)) return
        val editor = context.getSharedPreferences(
            NetworkConfig.PREFS_NAME, Context.MODE_PRIVATE
        ).edit().putString(NetworkConfig.PREF_TRIGGER_SECRET, secret)

        if (intent.hasExtra(NetworkConfig.PREF_RECEIVER_PACKAGE)) {
            val packageName = intent.getStringExtra(NetworkConfig.PREF_RECEIVER_PACKAGE)?.trim().orEmpty()
            if (packageName.isEmpty()) {
                editor.remove(NetworkConfig.PREF_RECEIVER_PACKAGE)
            } else if (PACKAGE_PATTERN.matches(packageName)) {
                editor.putString(NetworkConfig.PREF_RECEIVER_PACKAGE, packageName)
            } else {
                Log.w(TAG, "Ignored invalid receiver package")
                return
            }
        }

        if (intent.hasExtra(NetworkConfig.PREF_PC_IP)) {
            val ip = intent.getStringExtra(NetworkConfig.PREF_PC_IP)?.trim().orEmpty()
            if (isValidIpv4(ip)) {
                editor.putString(NetworkConfig.PREF_PC_IP, ip)
            } else {
                Log.w(TAG, "Ignored invalid PC IPv4 address")
                return
            }
        }

        if (intent.hasExtra(NetworkConfig.PREF_UDP_PORT)) {
            val port = intent.getIntExtra(NetworkConfig.PREF_UDP_PORT, -1)
            if (port in 1..65535) {
                editor.putInt(NetworkConfig.PREF_UDP_PORT, port)
            } else {
                Log.w(TAG, "Ignored invalid UDP port")
                return
            }
        }

        if (intent.hasExtra(NetworkConfig.PREF_TRIGGER_KEYS)) {
            val keys = intent.getStringExtra(NetworkConfig.PREF_TRIGGER_KEYS)?.trim().orEmpty()
            if (keys.isNotEmpty() && keys.split(',').all {
                    it.trim().toIntOrNull()?.let { code -> code in 0..65535 } == true
                }) {
                editor.putString(NetworkConfig.PREF_TRIGGER_KEYS, keys)
            } else {
                Log.w(TAG, "Ignored invalid Android KeyEvent key-code list")
                return
            }
        }

        if (!editor.commit()) return
        if (isOrderedBroadcast) setResultCode(CONFIG_ACK)
        Log.i(TAG, "Configuration updated through authorized ADB shell")
    }

    private fun isValidIpv4(value: String): Boolean {
        val parts = value.split('.')
        return parts.size == 4 && parts.all {
            val number = it.toIntOrNull()
            number != null && number in 0..255 && it.isNotEmpty()
        }
    }

    companion object {
        // ADB's default ordered-broadcast result is 0, even with no recipient.
        private const val CONFIG_ACK = 43
        private const val CAPTURE_ACK = 42
        private const val TAG = "MiracastAutoConnect"
        private val PACKAGE_PATTERN = Regex("^[A-Za-z0-9_]+(?:\\.[A-Za-z0-9_]+)+$")
    }
}
