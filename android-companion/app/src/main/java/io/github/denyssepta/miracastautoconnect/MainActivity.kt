package io.github.denyssepta.miracastautoconnect

import android.app.Activity
import android.os.Bundle
import android.widget.Toast

class MainActivity : Activity() {
    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        val manager = MiracastDirectManager(this)
        val message = if (manager.startDirectMiracastSession()) "Miracast connection requested"
            else "On your PC, open AutoConnect 1.3 or later and choose Sync to TV."
        Toast.makeText(this, message, Toast.LENGTH_SHORT).show()
        finish()
    }
}
