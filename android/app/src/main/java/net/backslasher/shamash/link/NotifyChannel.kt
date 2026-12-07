package net.backslasher.shamash.link

import android.os.Build
import android.util.Log
import java.util.concurrent.TimeUnit
import kotlinx.coroutines.CompletableDeferred
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Job
import kotlinx.coroutines.delay
import kotlinx.coroutines.isActive
import kotlinx.coroutines.launch
import kotlinx.coroutines.withTimeoutOrNull
import okhttp3.OkHttpClient
import okhttp3.Request
import okhttp3.Response
import okhttp3.WebSocket
import okhttp3.WebSocketListener
import okio.ByteString

private const val TAG = "Shamash"

/**
 * The idle side of the link: one long-lived socket to the PC in `listen` mode (docs/link-protocol.md, "Notify"). The PC
 * pushes `notify` messages on it (a background job finished) and this class hands each to [onNotify] (called on an OkHttp
 * thread; the owner moves it to the main thread). [ack] answers `notify_ack` once the phone has played or dismissed one.
 * Reconnects with a growing pause while the PC is unreachable; the PC keeps every unacked notify for the next connection.
 */
class NotifyChannel(
    private val scope: CoroutineScope,
    /** Read at every connection attempt from the pairing store; null or empty: nothing to connect to yet. */
    private val endpoint: () -> LinkEndpoint?,
    private val client: OkHttpClient,
    private val onNotify: (LinkMessage.Notify) -> Unit,
    private val device: String = Build.MODEL ?: "unknown",
    private val connectTimeoutMs: Long = 5_000L,
    private val retryDelaysMs: List<Long> = listOf(5_000L, 15_000L, 30_000L, 60_000L),
    private val pingIntervalSec: Long = 30L,
) {
    @Volatile private var socket: WebSocket? = null
    private var loop: Job? = null

    /** True while the socket is open. */
    val connected: Boolean get() = socket != null

    fun start() {
        if (loop?.isActive == true) return
        loop = scope.launch { run() }
    }

    fun stop() {
        loop?.cancel()
        loop = null
        socket?.cancel()
        socket = null
    }

    /** Sends `notify_ack`; false when no socket is open (the PC then resends the notify on the next connection). */
    fun ack(id: Int): Boolean {
        val ws = socket ?: return false
        return try {
            ws.send(LinkMessages.notifyAck(id))
        } catch (_: Exception) {
            false
        }
    }

    private suspend fun run() {
        var failures = 0
        while (scope.isActive) {
            val target = endpoint()
            var connectedOnce = false
            if (target != null && target.urls.isNotEmpty()) {
                val http = try {
                    client.withTlsPolicy(target.tls).newBuilder().pingInterval(pingIntervalSec, TimeUnit.SECONDS).build()
                } catch (e: Exception) {
                    Log.w(TAG, "notify: TLS setup failed: ${e.message}")
                    null
                }
                if (http != null) {
                    for (url in target.urls) {
                        if (session(http, url, target.token)) { connectedOnce = true; break }
                    }
                }
            }
            failures = if (connectedOnce) 0 else failures + 1
            val pause = if (connectedOnce) retryDelaysMs.first() else retryDelaysMs[minOf(failures - 1, retryDelaysMs.size - 1)]
            delay(pause)
        }
    }

    /** One connection to [url]; returns true if it got as far as open. Suspends until the socket is gone. */
    private suspend fun session(http: OkHttpClient, url: String, token: String): Boolean {
        val opened = CompletableDeferred<Unit>()
        val closed = CompletableDeferred<Unit>()
        val listener = object : WebSocketListener() {
            override fun onOpen(webSocket: WebSocket, response: Response) {
                opened.complete(Unit)
            }

            override fun onMessage(webSocket: WebSocket, text: String) {
                val m = LinkMessages.parse(text)
                if (m is LinkMessage.Notify) {
                    Log.i(TAG, "notify: received ${m.id} for job ${m.jobId}, ${m.audio?.size ?: 0} audio bytes")
                    onNotify(m)
                }
            }

            override fun onMessage(webSocket: WebSocket, bytes: ByteString) = Unit

            override fun onClosing(webSocket: WebSocket, code: Int, reason: String) {
                webSocket.close(1000, null)
                closed.complete(Unit)
            }

            override fun onClosed(webSocket: WebSocket, code: Int, reason: String) {
                closed.complete(Unit)
            }

            override fun onFailure(webSocket: WebSocket, t: Throwable, response: Response?) {
                opened.completeExceptionally(t)
                closed.complete(Unit)
            }
        }
        val ws = try {
            http.newWebSocket(Request.Builder().url(url).build(), listener)
        } catch (e: IllegalArgumentException) {
            Log.w(TAG, "notify: bad URL: ${e.message}")
            return false
        }
        val ok = try {
            withTimeoutOrNull(connectTimeoutMs) { opened.await() } != null
        } catch (_: Exception) {
            false
        }
        if (!ok || !ws.send(LinkMessages.listenHello(device, token))) {
            ws.cancel()
            return false
        }
        socket = ws
        Log.i(TAG, "notify: listening on $url")
        try {
            closed.await()
        } finally {
            socket = null
            ws.cancel()
            Log.i(TAG, "notify: listen socket closed")
        }
        return true
    }
}
