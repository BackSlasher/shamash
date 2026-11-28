package net.backslasher.shamash.ui

import android.content.BroadcastReceiver
import android.content.Context
import android.content.Intent
import android.os.Handler
import android.os.Looper
import android.util.Log
import net.backslasher.shamash.DebugHooks

/** Debug-only trigger: adb shell am broadcast -a net.backslasher.shamash.MAINTENANCE -p net.backslasher.shamash */
class MaintenanceReceiver : BroadcastReceiver() {
    override fun onReceive(context: Context, intent: Intent) {
        val hook = DebugHooks.maintenance
        if (hook == null) {
            Log.w("Shamash", "maintenance: MAINTENANCE ignored (app not open)")
            return
        }
        Log.i("Shamash", "maintenance: MAINTENANCE received, opening menu")
        Handler(Looper.getMainLooper()).post { hook() }
    }
}
