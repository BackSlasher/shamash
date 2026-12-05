package net.backslasher.shamash.update

import android.content.BroadcastReceiver
import android.content.Context
import android.content.Intent
import android.os.Handler
import android.os.Looper
import android.util.Log
import net.backslasher.shamash.DebugHooks

/** Debug-only trigger: adb shell am broadcast -a net.backslasher.shamash.UPDATE -p net.backslasher.shamash */
class UpdateReceiver : BroadcastReceiver() {
    override fun onReceive(context: Context, intent: Intent) {
        val hook = DebugHooks.update
        if (hook == null) {
            Log.w("Shamash", "update: UPDATE ignored (app not open)")
            return
        }
        Log.i("Shamash", "update: UPDATE received, running Update now")
        Handler(Looper.getMainLooper()).post { hook() }
    }
}
