package net.backslasher.shamash.home

import java.io.File
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.runBlocking
import kotlinx.serialization.json.Json
import kotlinx.serialization.json.jsonArray
import kotlinx.serialization.json.jsonObject
import mockwebserver3.MockResponse
import mockwebserver3.MockWebServer
import okhttp3.OkHttpClient
import org.junit.After
import org.junit.Assert.assertEquals
import org.junit.Assert.assertTrue
import org.junit.Before
import org.junit.Rule
import org.junit.Test
import org.junit.rules.TemporaryFolder

class SampleUploadTest {
    @get:Rule val tmp = TemporaryFolder()
    private lateinit var server: MockWebServer
    private lateinit var store: PairingStore
    private lateinit var client: HomeClient
    private lateinit var queue: SampleQueue
    private lateinit var sync: HomeSync

    @Before fun setUp() {
        server = MockWebServer().also { it.start() }
        store = PairingStore(File(tmp.root, "pairing.json"))
        val gen = java.security.KeyPairGenerator.getInstance("EC").apply { initialize(java.security.spec.ECGenParameterSpec("secp256r1")) }
        client = HomeClient(OkHttpClient(), JcaSigner(gen.generateKeyPair()), store, "T", "9.9.9", nowUnix = { 1_800_000_000L })
        store.save(Pairing(server.url("/").toString().trimEnd('/'), "p_abc", "c_pc"))
        queue = SampleQueue(File(tmp.root, "samples.jsonl"))
        sync = HomeSync(
            CoroutineScope(Dispatchers.Unconfined), client, store, "9.9.9", { null }, { 0L }, samples = queue,
        )
    }

    @After fun tearDown() { server.close() }

    private fun ok() = MockResponse.Builder().body("""{"accepted":1,"duplicates":0}""").build()

    @Test fun batchesOf500OldestFirst() {
        repeat(1200) { queue.append("""{"at":"s$it"}""") }
        repeat(3) { server.enqueue(ok()) }
        runBlocking { sync.uploadSamples() }
        val sizes = (1..3).map {
            val r = server.takeRequest()
            assertEquals("/api/samples", r.url.encodedPath)
            Json.parseToJsonElement(r.body!!.utf8()).jsonObject["samples"]!!.jsonArray
        }
        assertEquals(listOf(500, 500, 200), sizes.map { it.size })
        assertEquals("""{"at":"s0"}""", sizes[0][0].toString())
        assertEquals("""{"at":"s1199"}""", sizes[2][199].toString())
        assertEquals(0, queue.size)
    }

    @Test fun aFailureKeepsTheRest() {
        repeat(1200) { queue.append("""{"at":"s$it"}""") }
        server.enqueue(ok())
        server.enqueue(MockResponse.Builder().code(500).body("""{"error":"x"}""").build())
        runBlocking { sync.uploadSamples() }
        assertEquals(2, server.requestCount)
        assertEquals(700, queue.size)
        assertEquals("""{"at":"s500"}""", queue.peek(1)[0])
    }

    @Test fun signedHeadersAndBody() {
        queue.append("""{"at":"a"}""")
        server.enqueue(ok())
        runBlocking { client.postSamples(queue.peek(10)) }
        val r = server.takeRequest()
        assertEquals("p_abc", r.headers["X-Shamash-Client"])
        assertEquals("1800000000", r.headers["X-Shamash-Timestamp"])
        assertTrue(r.headers["X-Shamash-Signature"]!!.isNotEmpty())
        assertEquals("""{"samples":[{"at":"a"}]}""", r.body!!.utf8())
    }

    @Test fun emptyQueueSendsNothing() {
        runBlocking { sync.uploadSamples() }
        assertEquals(0, server.requestCount)
    }
}
