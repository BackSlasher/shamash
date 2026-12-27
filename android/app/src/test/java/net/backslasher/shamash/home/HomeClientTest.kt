package net.backslasher.shamash.home

import java.io.File
import java.security.Signature
import java.util.Base64
import kotlinx.coroutines.runBlocking
import mockwebserver3.MockResponse
import mockwebserver3.MockWebServer
import net.backslasher.shamash.core.BatteryReading
import okhttp3.OkHttpClient
import org.junit.After
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNotNull
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Assert.fail
import org.junit.Before
import org.junit.Rule
import org.junit.Test
import org.junit.rules.TemporaryFolder

class HomeClientTest {
    @get:Rule val tmp = TemporaryFolder()
    private lateinit var server: MockWebServer
    private lateinit var store: PairingStore
    private lateinit var keyPair: java.security.KeyPair
    private lateinit var client: HomeClient
    private var now = 1_800_000_000L

    @Before fun setUp() {
        server = MockWebServer().also { it.start() }
        store = PairingStore(File(tmp.root, "pairing.json"))
        val gen = java.security.KeyPairGenerator.getInstance("EC").apply { initialize(java.security.spec.ECGenParameterSpec("secp256r1")) }
        keyPair = gen.generateKeyPair()
        client = HomeClient(OkHttpClient(), JcaSigner(keyPair), store, "Test Phone", "9.9.9", nowUnix = { now }, nowMs = { now * 1000 })
    }

    @After fun tearDown() { server.close() }

    private val base get() = server.url("/").toString().trimEnd('/')

    private fun pair() {
        server.enqueue(MockResponse.Builder().body("""{"phoneId":"p_abc","pcClientId":"c_pc","pcName":"Saba PC"}""").build())
        runBlocking { client.register(base, "ABCD2345") }
        server.takeRequest() // the registration
    }

    private fun verifies(ts: String, body: String, sigB64: String): Boolean = Signature.getInstance("SHA256withECDSA").run {
        initVerify(keyPair.public)
        update("$ts\n${HomeSigning.hexSha256(body.toByteArray())}".toByteArray())
        verify(Base64.getDecoder().decode(sigB64))
    }

    @Test fun signedMessageFormat() {
        // sha256("") is the well-known e3b0c442...
        assertEquals(
            "1800000000\ne3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855",
            String(HomeSigning.message(1_800_000_000, ByteArray(0))),
        )
        val h = HomeSigning.headers(JcaSigner(keyPair), "p_1", 42, "{}".toByteArray())
        assertEquals(setOf("X-Shamash-Client", "X-Shamash-Timestamp", "X-Shamash-Signature"), h.keys)
        assertEquals("p_1", h["X-Shamash-Client"])
        assertEquals("42", h["X-Shamash-Timestamp"])
        assertTrue(verifies("42", "{}", h["X-Shamash-Signature"]!!))
        assertFalse(verifies("43", "{}", h["X-Shamash-Signature"]!!))
    }

    @Test fun registerSendsTheKeyAndStoresThePairing() {
        server.enqueue(MockResponse.Builder().body("""{"phoneId":"p_abc","pcClientId":"c_pc","pcName":"Saba PC"}""").build())
        val p = runBlocking { client.register(base + "/", " ABCD2345 ") }
        val req = server.takeRequest()
        assertEquals("/api/phones/register", req.url.encodedPath)
        assertNull(req.headers["X-Shamash-Signature"]) // unsigned
        val body = req.body!!.utf8()
        assertTrue(body.contains("\"code\":\" ABCD2345 \"") || body.contains("\"code\":\"ABCD2345\""))
        assertTrue(body.contains("BEGIN PUBLIC KEY"))
        assertTrue(body.contains("\"name\":\"Test Phone\""))
        assertEquals(Pairing(base, "p_abc", "c_pc", "Saba PC", lastHomeContactAt = now * 1000), p)
        assertEquals(p, PairingStore(File(tmp.root, "pairing.json")).current)
    }

    @Test fun badCodeFailsAndStoresNothing() {
        server.enqueue(MockResponse.Builder().code(403).body("""{"error":"bad code"}""").build())
        try {
            runBlocking { client.register(base, "NOPE") }
            fail()
        } catch (e: HomeException) {
            assertTrue(e.message!!.contains("code"))
        }
        assertNull(store.current)
    }

    @Test fun fetchPcIsSignedAndReplacesTheCachedLink() {
        pair()
        server.enqueue(MockResponse.Builder().body(
            """{"serverTime":"2027-01-15T08:00:00Z","pcClientId":"c_pc","pcName":"Saba PC","pcLastSeenAt":null,
               "link":{"addresses":["192.168.1.50"],"port":8777,"certSha256":"${"cd".repeat(32)}","token":"tk"}}""",
        ).build())
        val r = runBlocking { client.fetchPc() }
        val req = server.takeRequest()
        assertEquals("GET", req.method)
        assertEquals("/api/phones/me/pc", req.url.encodedPath)
        assertEquals("p_abc", req.headers["X-Shamash-Client"])
        assertEquals(now.toString(), req.headers["X-Shamash-Timestamp"])
        assertTrue(verifies(now.toString(), "", req.headers["X-Shamash-Signature"]!!))
        assertTrue(r.linkReported)
        assertEquals(listOf("192.168.1.50"), store.current!!.link!!.addresses)
        assertEquals("tk", store.current!!.link!!.token)
        assertNull(store.current!!.lastHomeError)
    }

    @Test fun failedFetchKeepsTheOldLinkAndRecordsTheError() {
        pair()
        val good = LinkRecord(listOf("1.1.1.1"), 8777, "ab".repeat(32), "t")
        store.update { it.copy(link = good) }
        server.enqueue(MockResponse.Builder().code(500).body("""{"error":"oops"}""").build())
        try {
            runBlocking { client.fetchPc() }
            fail()
        } catch (_: HomeException) {
        }
        assertEquals(good, store.current!!.link)
        assertNotNull(store.current!!.lastHomeError)
    }

    @Test fun staleClockIsCorrectedAndTheCallRetriedOnce() {
        pair()
        val serverNow = now + 4000
        server.enqueue(MockResponse.Builder().code(401).body("""{"error":"stale timestamp","serverTime":"x","serverUnix":$serverNow}""").build())
        server.enqueue(MockResponse.Builder().body("""{"serverTime":"2027-01-15T08:00:00Z"}""").build())
        runBlocking { client.heartbeat("0.1.26", 123, BatteryReading(71, true), HomeError("2027-01-15T07:00:00Z", "link", "no PC")) }
        val first = server.takeRequest()
        val second = server.takeRequest()
        assertEquals(now.toString(), first.headers["X-Shamash-Timestamp"])
        assertEquals(serverNow.toString(), second.headers["X-Shamash-Timestamp"])
        val body = second.body!!.utf8()
        assertTrue(verifies(serverNow.toString(), body, second.headers["X-Shamash-Signature"]!!))
        assertTrue(body.contains("\"battery\":{\"level\":71,\"charging\":true}"))
        assertFalse(body.contains("chargingNotWell"))
        assertTrue(body.contains("\"lastError\":{\"at\":\"2027-01-15T07:00:00Z\",\"stage\":\"link\",\"message\":\"no PC\"}"))
        assertTrue(body.contains("\"uptimeSeconds\":123"))
        assertEquals(0, server.requestCount - 3) // register + two attempts, no third
    }

    @Test fun aSecondStaleAnswerGivesUp() {
        pair()
        repeat(2) { server.enqueue(MockResponse.Builder().code(401).body("""{"error":"stale timestamp","serverUnix":${now + 9999}}""").build()) }
        try {
            runBlocking { client.heartbeat("v", 1, null, null) }
            fail()
        } catch (_: HomeException) {
        }
    }

    @Test fun unknownClientDeletesThePairing() {
        pair()
        server.enqueue(MockResponse.Builder().code(401).body("""{"error":"unknown client"}""").build())
        try {
            runBlocking { client.fetchPc() }
            fail()
        } catch (_: HomeNotPairedException) {
        }
        assertNull(store.current)
        assertFalse(File(tmp.root, "pairing.json").exists())
    }
}
