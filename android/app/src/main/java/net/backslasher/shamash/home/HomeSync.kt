package net.backslasher.shamash.home

import android.util.Log
import java.time.Instant
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.channels.Channel
import kotlinx.coroutines.delay
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.launch
import kotlinx.coroutines.withContext
import net.backslasher.shamash.core.BatteryReading

private const val TAG = "Shamash"

/**
 * Background chatter with the home server, in the ViewModel scope: refreshes the PC record at start, every
 * [refreshEveryMs] and after a link failure; sends the phone heartbeat at start and every [heartbeatEveryMs].
 * Every failure is logged and kept in the pairing store (`lastHomeError`); nothing here ever reaches the screen.
 */
class HomeSync(
    private val scope: CoroutineScope,
    private val client: HomeClient,
    private val store: PairingStore,
    private val appVersion: String,
    private val battery: () -> BatteryReading?,
    private val uptimeSeconds: () -> Long,
    private val update: () -> String? = { null },
    private val refreshEveryMs: Long = 10 * 60_000L,
    private val heartbeatEveryMs: Long = 5 * 60_000L,
    private val minRefreshGapMs: Long = 20_000L,
    private val nowMs: () -> Long = { System.currentTimeMillis() },
    /** Pending status samples; uploaded after each heartbeat attempt that got an HTTP answer. */
    private val samples: SampleQueue? = null,
    private val sampleBatch: Int = 500,
) {
    private val wake = Channel<Unit>(Channel.CONFLATED)
    @Volatile private var lastError: HomeError? = null
    @Volatile private var lastRefreshAt = 0L

    /** The most recent problem to report in the next heartbeat (link failures, failed home calls). */
    fun noteError(stage: String, message: String) {
        lastError = HomeError(Instant.ofEpochMilli(nowMs()).toString(), stage, message.take(300))
    }

    /** A turn failed on the link: refresh the PC record soon (rate-limited). Never blocks. */
    fun onLinkFailure(reason: String) {
        noteError("link", reason)
        wake.trySend(Unit)
    }

    /** Refreshes now (the maintenance menu); returns the result for display. */
    suspend fun refreshNow(): Result<PcFetch> = try {
        lastRefreshAt = nowMs()
        Result.success(client.fetchPc())
    } catch (e: kotlinx.coroutines.CancellationException) {
        throw e
    } catch (e: Exception) {
        noteError("home", e.message ?: "refresh failed")
        Result.failure(e)
    }

    fun start() {
        scope.launch {
            while (true) {
                if (store.current != null) refreshQuietly()
                // Sleep until the next period, or until a link failure asks for an earlier refresh.
                kotlinx.coroutines.withTimeoutOrNull(refreshEveryMs) { wake.receive() }
                val gap = lastRefreshAt + minRefreshGapMs - nowMs()
                if (gap > 0) delay(gap)
            }
        }
        scope.launch {
            while (true) {
                if (store.current != null) {
                    var reached = false
                    try {
                        client.heartbeat(appVersion, uptimeSeconds(), battery(), lastError, update())
                        reached = true
                    } catch (e: kotlinx.coroutines.CancellationException) {
                        throw e
                    } catch (e: Exception) {
                        Log.w(TAG, "home: heartbeat failed: ${e.message}")
                        noteError("home", e.message ?: "heartbeat failed")
                        reached = e is HomeReachedException
                    }
                    if (reached) uploadSamples()
                }
                delay(heartbeatEveryMs)
            }
        }
    }

    /** Sends the oldest pending samples in batches; a batch leaves the queue only after its 200; stops at a failure. */
    suspend fun uploadSamples() {
        val q = samples ?: return
        while (true) {
            val batch = withContext(Dispatchers.IO) { q.peek(sampleBatch) }
            if (batch.isEmpty()) return
            try {
                client.postSamples(batch)
            } catch (e: kotlinx.coroutines.CancellationException) {
                throw e
            } catch (e: Exception) {
                Log.w(TAG, "home: sample upload failed: ${e.message}")
                return
            }
            withContext(Dispatchers.IO) { q.removeFirst(batch.size) }
        }
    }

    private suspend fun refreshQuietly() {
        refreshNow().onFailure { Log.w(TAG, "home: PC record refresh failed: ${it.message}") }
    }
}
