package net.backslasher.shamash.ui

import android.content.BroadcastReceiver
import android.content.Context
import android.content.Intent
import android.os.Handler
import android.os.Looper
import android.util.Log
import net.backslasher.shamash.DebugHooks

/**
 * Debug-only screen preview:
 * adb shell am broadcast -a net.backslasher.shamash.SHOW -p net.backslasher.shamash --es state SPEAKING --es transcript "..." --es reply "..."
 */
class ShowReceiver : BroadcastReceiver() {
    override fun onReceive(context: Context, intent: Intent) {
        val hook = DebugHooks.show
        if (hook == null) {
            Log.w("Shamash", "show: SHOW ignored (app not open)")
            return
        }
        val state = intent.getStringExtra("state") ?: "IDLE"
        val transcript = intent.getStringExtra("transcript") ?: ""
        val reply = intent.getStringExtra("reply") ?: ""
        Handler(Looper.getMainLooper()).post { hook(state, transcript, reply) }
    }
}
