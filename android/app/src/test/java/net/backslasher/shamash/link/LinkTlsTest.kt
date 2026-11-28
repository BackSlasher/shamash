package net.backslasher.shamash.link

import java.security.cert.CertificateException
import mockwebserver3.MockResponse
import mockwebserver3.MockWebServer
import net.backslasher.shamash.home.LinkRecord
import net.backslasher.shamash.home.Pairing
import okhttp3.OkHttpClient
import okhttp3.Request
import okhttp3.tls.HandshakeCertificates
import okhttp3.tls.HeldCertificate
import org.junit.Assert.assertEquals
import org.junit.Assert.assertTrue
import org.junit.Assert.fail
import org.junit.Test

class LinkTlsTest {
    private fun selfSigned() = HeldCertificate.Builder().commonName("shamash-pc").ecdsa256().build()
    private fun pinOf(c: HeldCertificate) = PinnedTrustManager.fingerprint(c.certificate)

    @Test fun pinAcceptsTheRightLeafAndRejectsAnother() {
        val a = selfSigned()
        val b = selfSigned()
        val tm = PinnedTrustManager(pinOf(a).uppercase()) // case does not matter
        tm.checkServerTrusted(arrayOf(a.certificate), "ECDHE_ECDSA")
        try {
            tm.checkServerTrusted(arrayOf(b.certificate), "ECDHE_ECDSA")
            fail("accepted the wrong certificate")
        } catch (_: CertificateException) {
        }
        try {
            tm.checkServerTrusted(emptyArray(), "x")
            fail("accepted an empty chain")
        } catch (_: CertificateException) {
        }
    }

    private fun httpsServer(cert: HeldCertificate): MockWebServer {
        val server = MockWebServer()
        server.useHttps(HandshakeCertificates.Builder().heldCertificate(cert).build().sslSocketFactory())
        server.enqueue(MockResponse.Builder().body("hi").build())
        server.start()
        return server
    }

    private fun get(client: OkHttpClient, server: MockWebServer): String =
        client.newCall(Request.Builder().url("https://127.0.0.1:${server.port}/").build()).execute().use { it.body.string() }

    @Test fun handshakeSucceedsOnlyForThePinnedCertificate() {
        val cert = selfSigned()
        val server = httpsServer(cert)
        try {
            // The certificate says nothing about 127.0.0.1: the pin replaces the hostname check.
            assertEquals("hi", get(OkHttpClient().withTlsPolicy(TlsPolicy.Pinned(pinOf(cert))), server))
            server.enqueue(MockResponse.Builder().body("hi").build())
            try {
                get(OkHttpClient().withTlsPolicy(TlsPolicy.Pinned(pinOf(selfSigned()))), server)
                fail("connected with the wrong pin")
            } catch (_: javax.net.ssl.SSLException) {
            }
            server.enqueue(MockResponse.Builder().body("hi").build())
            assertEquals("hi", get(OkHttpClient().withTlsPolicy(TlsPolicy.TrustAny), server)) // debug override
        } finally {
            server.close()
        }
    }

    // ---- mode resolution: debug override > paired > unpaired (or standalone build) ----

    private val paired = Pairing("https://h", "p_1", "c_1", "PC", LinkRecord(listOf("10.0.0.2"), 8777, "ff".repeat(32), "t"))

    private fun resolve(url: String? = null, pin: String = "", debug: Boolean = true, p: Pairing? = null, standalone: Boolean = false) =
        LinkMode.resolve(url, "dbg-token", pin, debug, p, standalone)

    @Test fun overrideBeatsPairing() {
        val m = resolve("wss://dev:8777/", p = paired) as LinkMode.Override
        assertEquals(listOf("wss://dev:8777/"), m.endpoint.urls)
        assertEquals("dbg-token", m.endpoint.token)
        assertEquals(TlsPolicy.TrustAny, m.endpoint.tls) // no pin given
        assertEquals(TlsPolicy.Pinned("ab"), (resolve("wss://dev:8777/", pin = "ab") as LinkMode.Override).endpoint.tls)
    }

    @Test fun releaseBuildsIgnoreTheOverride() {
        assertTrue(resolve("wss://dev:8777/", debug = false, p = paired) is LinkMode.Paired)
        assertEquals(LinkMode.Unpaired, resolve("wss://dev:8777/", debug = false))
    }

    @Test fun pairedUsesTheCachedRecordWithItsPin() {
        val m = resolve(p = paired) as LinkMode.Paired
        assertEquals(LinkEndpoint(listOf("wss://10.0.0.2:8777/"), "t", TlsPolicy.Pinned("ff".repeat(32))), m.endpoint)
    }

    @Test fun pairedWithoutARecordHasNoEndpoint() {
        assertEquals(LinkMode.Paired(null), resolve(p = paired.copy(link = null)))
        assertEquals(LinkMode.Paired(null), resolve(p = paired.copy(link = paired.link!!.copy(addresses = emptyList()))))
        assertEquals(LinkMode.Paired(null), resolve(p = paired.copy(link = paired.link!!.copy(certSha256 = ""))))
    }

    @Test fun unpairedIsUnpairedUnlessTheBuildIsStandalone() {
        assertEquals(LinkMode.Unpaired, resolve())
        assertEquals(LinkMode.Standalone, resolve(standalone = true))
        assertTrue(resolve(p = paired, standalone = true) is LinkMode.Paired)
        assertEquals(LinkMode.Unpaired, resolve(url = "  "))
    }
}
