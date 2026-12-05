package net.backslasher.shamash.update

import java.io.File
import kotlinx.coroutines.runBlocking
import mockwebserver3.MockResponse
import mockwebserver3.MockWebServer
import org.junit.After
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Assert.fail
import org.junit.Before
import org.junit.Test

class UpdateClientTest {
    private val server = MockWebServer()
    private lateinit var dir: File

    @Before fun setUp() { server.start(); dir = File.createTempFile("upd", "").also { it.delete(); it.mkdirs() } }
    @After fun tearDown() { server.close(); dir.deleteRecursively() }

    private fun client(max: Long = 1000, debug: Boolean = true, feed: String = server.url("/latest.json").toString()) =
        UpdateClient(dir, feed, "shamash-phone/test", debug, maxBytes = max)

    @Test fun feedSendsGenericHeadersAndParses() = runBlocking {
        server.enqueue(MockResponse.Builder().body("""{"tag_name":"v1.2.3","assets":[{"name":"shamash-1.2.3.apk","browser_download_url":"https://h/a.apk"}]}""").build())
        val r = client().fetchLatest()
        assertEquals("1.2.3", r.version)
        val req = server.takeRequest()
        assertEquals("application/vnd.github+json", req.headers["Accept"])
        assertEquals("shamash-phone/test", req.headers["User-Agent"])
    }

    @Test fun rateLimitIsAReadableFailure() = runBlocking {
        server.enqueue(MockResponse.Builder().code(403).body("""{"message":"API rate limit exceeded"}""").build())
        try { client().fetchLatest(); fail() } catch (e: UpdateException) { assertTrue(e.message!!, e.message!!.contains("403")) }
    }

    @Test fun releaseBuildRefusesCleartextFeed() = runBlocking {
        try { client(debug = false).fetchLatest(); fail() } catch (e: UpdateException) { assertTrue(e.message!!.contains("https")) }
    }

    @Test fun downloadsOnceAndDeletesOlderFiles() = runBlocking {
        File(dir, "shamash-1.0.0.apk").writeText("old")
        server.enqueue(MockResponse.Builder().body("apk-bytes").build())
        val rel = Release("1.2.3", server.url("/a.apk").toString())
        val c = client()
        val f = c.download(rel)
        assertEquals("apk-bytes", f.readText())
        assertEquals(listOf("shamash-1.2.3.apk"), dir.list()!!.toList())
        c.download(rel) // already there: no second request
        assertEquals(1, server.requestCount)
    }

    @Test fun oversizeDownloadIsRejectedAndLeavesNothing() = runBlocking {
        server.enqueue(MockResponse.Builder().body("x".repeat(2000)).build())
        try { client(max = 1000).download(Release("1.2.3", server.url("/a.apk").toString())); fail() } catch (e: UpdateException) { }
        assertFalse(File(dir, "shamash-1.2.3.apk").exists())
        assertEquals(0, dir.list()!!.size)
    }

    @Test fun releaseBuildRefusesCleartextApk() = runBlocking {
        try { client(debug = false).download(Release("1.2.3", "http://h/a.apk")); fail() } catch (e: UpdateException) { }
    }
}
