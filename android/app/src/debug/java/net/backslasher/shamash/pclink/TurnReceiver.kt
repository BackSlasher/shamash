package net.backslasher.shamash.pclink

import android.content.BroadcastReceiver
import android.content.Context
import android.content.Intent
import android.os.Handler
import android.os.Looper
import android.util.Log
import net.backslasher.shamash.DebugHooks

/**
 * Debug-only text turn over the PC link, no microphone and no STT:
 * adb shell "am broadcast -a net.backslasher.shamash.TURN -p net.backslasher.shamash --es text 'שלום'"
 */
class TurnReceiver : BroadcastReceiver() {
    override fun onReceive(context: Context, intent: Intent) {
        val hook = DebugHooks.textTurn
        val text = intent.getStringExtra("text").orEmpty()
        if (hook == null || text.isBlank()) {
            Log.w("Shamash", "turn: TURN ignored (app not open or no text)")
            return
        }
        Log.i("Shamash", "turn: TURN received, ${text.length} chars")
        Handler(Looper.getMainLooper()).post { hook(text) }
    }
}
