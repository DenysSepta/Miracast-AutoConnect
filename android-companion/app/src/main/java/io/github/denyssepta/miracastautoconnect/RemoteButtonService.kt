package io.github.denyssepta.miracastautoconnect

import android.accessibilityservice.AccessibilityService
import android.os.SystemClock
import android.util.Log
import android.view.KeyEvent
import android.view.accessibility.AccessibilityEvent

class RemoteButtonService : AccessibilityService() {
    private lateinit var miracastDirectManager: MiracastDirectManager

    // Some TV remotes generate repeated ACTION_DOWN events while a key is held.
    // Trigger once per physical press and debounce firmware-level duplicate events.
    private var lastTriggerAt = 0L
    private var hasTriggered = false
    private val triggerDebounceMs = 1_500L

    override fun onCreate() {
        super.onCreate()
        miracastDirectManager = MiracastDirectManager(this)
    }

    override fun onAccessibilityEvent(event: AccessibilityEvent?) = Unit
    override fun onInterrupt() = Unit

    override fun onKeyEvent(event: KeyEvent): Boolean {
        val preferences = getSharedPreferences(NetworkConfig.PREFS_NAME, MODE_PRIVATE)
        val captureLoggingRequested = preferences.getBoolean(NetworkConfig.PREF_CAPTURE_KEY_LOGGING, false)
        val captureLoggingUntil = preferences.getLong(NetworkConfig.PREF_CAPTURE_KEY_LOGGING_UNTIL, 0L)
        val captureLoggingActive = captureLoggingRequested && System.currentTimeMillis() < captureLoggingUntil
        if (captureLoggingActive) {
            Log.i(
                "MiracastAutoConnect",
                "REMOTE_KEY keyCode=${event.keyCode} keyName=${KeyEvent.keyCodeToString(event.keyCode)} action=${event.action} repeat=${event.repeatCount}"
            )
            // Capture observes only. Do not send UDP or launch a receiver for
            // an already-configured key while the user is still selecting it.
            return super.onKeyEvent(event)
        }
        if (captureLoggingRequested && !captureLoggingActive) {
            preferences.edit()
                .putBoolean(NetworkConfig.PREF_CAPTURE_KEY_LOGGING, false)
                .putLong(NetworkConfig.PREF_CAPTURE_KEY_LOGGING_UNTIL, 0L)
                .apply()
        }

        // A newly installed or upgraded companion has no authenticated destination yet.
        if (!preferences.contains(NetworkConfig.PREF_TRIGGER_SECRET)) return super.onKeyEvent(event)
        val configured = preferences.getString(
            NetworkConfig.PREF_TRIGGER_KEYS, NetworkConfig.DEFAULT_TRIGGER_KEYS
        ) ?: NetworkConfig.DEFAULT_TRIGGER_KEYS
        val triggerCodes = configured.split(',').mapNotNull { it.trim().toIntOrNull() }.toSet()

        if (event.keyCode in triggerCodes) {
            if (event.action == KeyEvent.ACTION_DOWN && event.repeatCount == 0) {
                val now = SystemClock.elapsedRealtime()
                if (!hasTriggered || now - lastTriggerAt >= triggerDebounceMs) {
                    lastTriggerAt = now
                    hasTriggered = true
                    miracastDirectManager.startDirectMiracastSession()
                }
            }
            // Consume both DOWN and UP so the TV's original key handler cannot
            // also launch the vendor app after our Accessibility service handles it.
            return true
        }
        return super.onKeyEvent(event)
    }
}
