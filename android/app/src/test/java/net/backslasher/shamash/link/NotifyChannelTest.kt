package net.backslasher.shamash.link

import java.util.concurrent.CopyOnWriteArrayList
import kotlinx.coroutines.DelicateCoroutinesApi
import kotlinx.coroutines.GlobalScope
import kotlinx.coroutines.Job
import kotlinx.coroutines.SupervisorJob
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import mockwebserver3.MockResponse
import mockwebserver3.MockWebServer
import okhttp3.OkHttpClient
import okhttp3.Response
import okhttp3.WebSocket
import okhttp3.WebSocketListener
import org.junit.After
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Before
import org.junit.Test

@OptIn(DelicateCoroutinesApi::class)
class NotifyChannelTest {
    private lateinit var server: MockWebServer
    private val received = CopyOnWriteArrayList<String>()
    private val notifies = CopyOnWriteArrayList<LinkMessage.Notify>()
    private val sockets = CopyOnWriteArrayList<WebSocket>()
    private val scope = CoroutineScope(SupervisorJob() + Dispatchers.IO)
    private var channel: NotifyChannel? = null

    @Before fun setUp() {
        server = MockWebServer().also { it.start() }
    }

    @After fun tearDown() {
        channel?.stop()
        scope.coroutineContext[Job]?.cancel()
        server.close()
    }

    private fun enqueueSocket(onHello: (WebSocket) -> Unit = {}) {
        server.enqueue(
            MockResponse.Builder().webSocketUpgrade(object : WebSocketListener() {
                override fun onOpen(webSocket: WebSocket, response: Response) { sockets += webSocket }
                override fun onMessage(webSocket: WebSocket, text: String) {
                    received += text
                    if (text.contains("\"hello\"")) onHello(webSocket)
                }
                override fun onClosing(webSocket: WebSocket, code: Int, reason: String) { webSocket.close(1000, null) }
            }).build(),
        )
    }

    private val serverUrl get() = server.url("/").toString().replaceFirst("http", "ws")

    private fun start(retryMs: Long = 50) = NotifyChannel(
        scope = scope,
        endpoint = { LinkEndpoint(listOf(serverUrl), "secret-token", TlsPolicy.Platform) },
        client = OkHttpClient(),
        onNotify = { notifies += it },
        device = "TestPhone",
        connectTimeoutMs = 1_500,
        retryDelaysMs = listOf(retryMs),
    ).also { channel = it; it.start() }

    private fun waitFor(cond: () -> Boolean) {
        val end = System.currentTimeMillis() + 5_000
        while (!cond() && System.currentTimeMillis() < end) Thread.sleep(10)
        assertTrue("condition not met in time", cond())
    }

    @Test fun sendsAListenHelloWithTheToken_ReceivesNotifies_AndAcks() {
        enqueueSocket { ws ->
            ws.send("""{"type":"notify","id":11,"jobId":3,"text":"סיימתי: מצאתי 12 כפילויות"}""")
        }
        val c = start()
        waitFor { notifies.isNotEmpty() }
        assertEquals(1, received.size)
        assertEquals("""{"type":"hello","token":"secret-token","mode":"listen","device":"TestPhone"}""", received[0])
        assertEquals(11, notifies[0].id)
        assertEquals("סיימתי: מצאתי 12 כפילויות", notifies[0].text)
        assertTrue(c.connected)
        assertTrue(c.ack(11))
        waitFor { received.size == 2 }
        assertEquals("""{"type":"notify_ack","id":11}""", received[1])
    }

    @Test fun reconnectsAfterTheSocketDropsAndGetsTheResentNotify() {
        enqueueSocket { ws -> ws.send("""{"type":"notify","id":1,"text":"ראשון"}""") }
        enqueueSocket { ws -> ws.send("""{"type":"notify","id":1,"text":"ראשון"}""") }
        start()
        waitFor { notifies.size == 1 }
        sockets[0].close(1000, "bye")
        waitFor { notifies.size == 2 }
        assertEquals(listOf(1, 1), notifies.map { it.id })
        assertEquals(2, received.count { it.contains("\"listen\"") })
    }

    @Test fun ackWithoutASocketReturnsFalse() {
        val c = NotifyChannel(scope, { null }, OkHttpClient(), {})
        assertFalse(c.ack(1))
    }

    @Test fun noEndpointMeansNoConnectionAttempt() {
        val c = NotifyChannel(scope, { null }, OkHttpClient(), { notifies += it }, retryDelaysMs = listOf(50))
        channel = c
        c.start()
        Thread.sleep(200)
        assertFalse(c.connected)
        assertEquals(0, server.requestCount)
    }

    @Test fun tracksAddressUpSinceAndFailures() {
        val dead = server.url("/").toString().replaceFirst("http", "ws")
        val url = dead
        server.close() // nothing listens: the connect fails
        val c = NotifyChannel(
            scope, { LinkEndpoint(listOf(url), "t", TlsPolicy.Platform) }, OkHttpClient(), {},
            device = "T", connectTimeoutMs = 1_000, retryDelaysMs = listOf(50), nowMs = { 4242L },
        )
        channel = c
        c.start()
        waitFor { c.currentAddress != null }
        assertFalse(c.connected)
        assertEquals(null, c.upSinceMs)
        val end = System.currentTimeMillis() + 5_000
        var f: String? = null
        while (f == null && System.currentTimeMillis() < end) { f = c.takeFailure(); Thread.sleep(10) }
        assertTrue(f != null && f.length <= 200)
        c.stop()
        Thread.sleep(100)
        assertTrue(c.currentAddress != null)
    }

    @Test fun upSinceIsSetWhileOpenAndClearedAfterClose() {
        enqueueSocket()
        val c = NotifyChannel(
            scope, { LinkEndpoint(listOf(serverUrl), "t", TlsPolicy.Platform) }, OkHttpClient(), {},
            device = "T", connectTimeoutMs = 1_500, retryDelaysMs = listOf(5_000), nowMs = { 4242L },
        )
        channel = c
        c.start()
        waitFor { c.connected }
        assertEquals(4242L, c.upSinceMs)
        assertEquals(server.hostName, c.currentAddress)
        sockets[0].close(1000, "bye")
        waitFor { !c.connected }
        assertEquals(null, c.upSinceMs)
        assertEquals("listen socket closed", c.takeFailure())
        assertEquals(null, c.takeFailure())
    }
}
