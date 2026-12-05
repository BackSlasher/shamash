package net.backslasher.shamash.update

import android.content.BroadcastReceiver
import android.content.Context
import android.content.Intent
import android.content.pm.PackageInstaller
import android.util.Log

private const val TAG = "Shamash"

/**
 * Result of the install session. On success the system normally kills the process before this runs; the
 * running app notices the new version at its next start ([UpdateStore]). The confirmation intent of
 * STATUS_PENDING_USER_ACTION is never started: the app is not (or no longer) device owner, so the update waits.
 */
class UpdateResultReceiver : BroadcastReceiver() {
    override fun onReceive(context: Context, intent: Intent) {
        val status = intent.getIntExtra(PackageInstaller.EXTRA_STATUS, PackageInstaller.STATUS_FAILURE)
        val message = intent.getStringExtra(PackageInstaller.EXTRA_STATUS_MESSAGE).orEmpty()
        val sessionId = intent.getIntExtra(PackageInstaller.EXTRA_SESSION_ID, -1)
        val failure: String? = when (status) {
            PackageInstaller.STATUS_SUCCESS -> {
                Log.i(TAG, "update: install session $sessionId reported success")
                null
            }
            PackageInstaller.STATUS_PENDING_USER_ACTION -> {
                Log.w(TAG, "update: failed needs user action (not device owner)")
                if (sessionId >= 0) try { context.packageManager.packageInstaller.abandonSession(sessionId) } catch (_: Exception) { }
                "needs user action (not device owner)"
            }
            else -> {
                Log.w(TAG, "update: failed install status $status: $message")
                "install status $status${if (message.isBlank()) "" else ": $message"}"
            }
        }
        InstallResults.waiter?.complete(failure)
    }
}
