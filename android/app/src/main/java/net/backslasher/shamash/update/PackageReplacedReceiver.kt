package net.backslasher.shamash.update

import android.content.BroadcastReceiver
import android.content.Context
import android.content.Intent
import android.util.Log
import net.backslasher.shamash.MainActivity
import net.backslasher.shamash.kiosk.KioskPolicy

/**
 * After an update the system kills the app and does not start it again by itself (the launcher that was already
 * running simply comes to the front). Under device owner the app is the phone's only screen, so bring it back.
 * Ordinary installs are left alone: the person who installed an update sees the system's own screen.
 */
class PackageReplacedReceiver : BroadcastReceiver() {
    override fun onReceive(context: Context, intent: Intent) {
        if (intent.action != Intent.ACTION_MY_PACKAGE_REPLACED) return
        if (!KioskPolicy.isDeviceOwner(context)) {
            Log.i("Shamash", "update: package replaced, not device owner: leaving the screen alone")
            return
        }
        Log.i("Shamash", "update: package replaced, starting the app")
        try {
            context.startActivity(Intent(context, MainActivity::class.java).addFlags(Intent.FLAG_ACTIVITY_NEW_TASK))
        } catch (e: Exception) {
            Log.w("Shamash", "update: could not start the app after the update: ${e.message}")
        }
    }
}
