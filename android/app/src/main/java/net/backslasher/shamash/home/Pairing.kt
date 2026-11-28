package net.backslasher.shamash.home

import android.util.Log
import java.io.File
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asStateFlow
import kotlinx.serialization.Serializable
import kotlinx.serialization.json.Json

private const val TAG = "Shamash"

/** The PC's link record as the home server relays it (docs/home-protocol.md, "What the PC reports"). */
@Serializable
data class LinkRecord(
    val addresses: List<String> = emptyList(),
    val port: Int = 8777,
    val certSha256: String = "",
    val token: String = "",
) {
    /** `wss://<addr>:<port>/` per address, in the order the PC gave them (IPv6 literals get brackets). */
    fun urls(): List<String> = addresses.filter { it.isNotBlank() }.map {
        val host = if (it.contains(':') && !it.startsWith("[")) "[$it]" else it
        "wss://$host:$port/"
    }
}

/** What `pairing.json` holds. Times are epoch milliseconds. */
@Serializable
data class Pairing(
    val homeUrl: String,
    val phoneId: String,
    val pcClientId: String,
    val pcName: String = "",
    val link: LinkRecord? = null,
    val fetchedAt: Long? = null,
    val lastHomeContactAt: Long? = null,
    val lastHomeError: String? = null,
)

/** `filesDir/pairing.json`; "unpaired" is the absence of the file. Thread-safe, written atomically. */
class PairingStore(private val file: File) {
    private val json = Json { ignoreUnknownKeys = true; encodeDefaults = true }
    private val lock = Any()
    private val _state = MutableStateFlow(read())

    /** Current pairing; null when unpaired. */
    val state: StateFlow<Pairing?> = _state.asStateFlow()
    val current: Pairing? get() = _state.value

    private fun read(): Pairing? {
        if (!file.exists()) return null
        return try {
            json.decodeFromString(Pairing.serializer(), file.readText())
        } catch (e: Exception) {
            Log.w(TAG, "pairing: unreadable ${file.name}, treating as unpaired: ${e.message}")
            null
        }
    }

    fun save(p: Pairing) = synchronized(lock) {
        file.parentFile?.mkdirs()
        val tmp = File(file.parentFile, file.name + ".tmp")
        tmp.writeText(json.encodeToString(Pairing.serializer(), p))
        if (!tmp.renameTo(file)) {
            file.writeText(tmp.readText())
            tmp.delete()
        }
        _state.value = p
    }

    /** Applies [change] to the current pairing; does nothing when unpaired. Returns the new value. */
    fun update(change: (Pairing) -> Pairing): Pairing? = synchronized(lock) {
        val cur = _state.value ?: return null
        val next = change(cur)
        if (next != cur) save(next)
        next
    }

    fun clear() = synchronized(lock) {
        file.delete()
        File(file.parentFile, file.name + ".tmp").delete()
        _state.value = null
    }

    fun encode(p: Pairing): String = json.encodeToString(Pairing.serializer(), p)
    fun decode(text: String): Pairing = json.decodeFromString(Pairing.serializer(), text)
}
