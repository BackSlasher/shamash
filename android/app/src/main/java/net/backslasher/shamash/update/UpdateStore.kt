package net.backslasher.shamash.update

import android.content.Context

/** What must survive the restart after an install. */
interface UpdateMemory {
    val pendingVersion: String?
    val pendingAtMs: Long
    val installedVersion: String?
    val installedAtMs: Long
    fun markPending(version: String, atMs: Long)
    fun clearPending()
    fun markInstalled(version: String, atMs: Long)
}

/** [UpdateMemory] in SharedPreferences (written synchronously: the process may be killed right after). */
class UpdateStore(context: Context) : UpdateMemory {
    private val prefs = context.applicationContext.getSharedPreferences("update", Context.MODE_PRIVATE)

    override val pendingVersion: String? get() = prefs.getString("pendingVersion", null)
    override val pendingAtMs: Long get() = prefs.getLong("pendingAtMs", 0)
    override val installedVersion: String? get() = prefs.getString("installedVersion", null)
    override val installedAtMs: Long get() = prefs.getLong("installedAtMs", 0)

    override fun markPending(version: String, atMs: Long) {
        prefs.edit().putString("pendingVersion", version).putLong("pendingAtMs", atMs).commit()
    }

    override fun clearPending() { prefs.edit().remove("pendingVersion").remove("pendingAtMs").commit() }

    override fun markInstalled(version: String, atMs: Long) {
        prefs.edit().putString("installedVersion", version).putLong("installedAtMs", atMs).commit()
    }
}
