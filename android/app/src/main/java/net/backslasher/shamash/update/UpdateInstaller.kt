package net.backslasher.shamash.update

import android.app.PendingIntent
import android.content.Context
import android.content.Intent
import android.content.pm.PackageInstaller
import android.util.Log
import java.io.File
import kotlinx.coroutines.CompletableDeferred
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.withContext
import kotlinx.coroutines.withTimeoutOrNull

private const val TAG = "Shamash"

/** Hands the receiver's verdict to the coroutine that committed the session (process-wide). */
object InstallResults {
    @Volatile var waiter: CompletableDeferred<String?>? = null
}

/** One `PackageInstaller` session per install; the result goes to [UpdateResultReceiver]. */
class UpdateInstaller(private val context: Context) {
    /**
     * Writes and commits [apk]. Returns null when the install went through or is still running after
     * [waitMs] (on success the system kills this process), else the failure text.
     */
    suspend fun install(apk: File, version: String, waitMs: Long = 60_000): String? {
        val waiter = CompletableDeferred<String?>()
        InstallResults.waiter = waiter
        withContext(Dispatchers.IO) { commit(apk, version) }
        return withTimeoutOrNull(waitMs) { waiter.await() }
    }

    private fun commit(apk: File, version: String) {
        val installer = context.packageManager.packageInstaller
        val params = PackageInstaller.SessionParams(PackageInstaller.SessionParams.MODE_FULL_INSTALL).apply {
            setAppPackageName(context.packageName)
            setRequireUserAction(PackageInstaller.SessionParams.USER_ACTION_NOT_REQUIRED)
        }
        val id = installer.createSession(params)
        var committed = false
        try {
            installer.openSession(id).use { session ->
                apk.inputStream().use { input ->
                    session.openWrite("shamash-$version.apk", 0, apk.length()).use { out ->
                        input.copyTo(out)
                        session.fsync(out)
                    }
                }
                // Mutable: the system fills in the status extras. The intent is explicit (required on API 34+).
                val pi = PendingIntent.getBroadcast(
                    context, id, Intent(context, UpdateResultReceiver::class.java).setPackage(context.packageName),
                    PendingIntent.FLAG_MUTABLE or PendingIntent.FLAG_UPDATE_CURRENT,
                )
                Log.i(TAG, "update: committing install session $id for $version")
                session.commit(pi.intentSender)
                committed = true
            }
        } finally {
            if (!committed) try { installer.abandonSession(id) } catch (_: Exception) { }
        }
    }
}
