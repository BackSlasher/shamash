package net.backslasher.shamash.monitor

import android.content.Context
import java.time.Instant
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.update
import kotlinx.coroutines.sync.Mutex
import kotlinx.coroutines.sync.withLock
import kotlinx.coroutines.withContext

data class Snapshot(val result: FetchResult? = null, val at: Instant? = null, val loading: Boolean = false)

/** Process-wide latest result, shared by the service (notification) and the stats screen. */
object StatusRepo {
    private val _state = MutableStateFlow(Snapshot())
    val state: StateFlow<Snapshot> = _state
    private val lock = Mutex()

    suspend fun refresh(context: Context): Snapshot = lock.withLock {
        _state.update { it.copy(loading = true) }
        val result = withContext(Dispatchers.IO) { StatusClient.fetch(context, Settings(context)) }
        val snap = Snapshot(result, Instant.now(), false)
        _state.value = snap
        snap
    }
}
