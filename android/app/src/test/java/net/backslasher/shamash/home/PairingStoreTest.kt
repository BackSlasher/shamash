package net.backslasher.shamash.home

import java.io.File
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Rule
import org.junit.Test
import org.junit.rules.TemporaryFolder

class PairingStoreTest {
    @get:Rule val tmp = TemporaryFolder()

    private val link = LinkRecord(listOf("192.168.1.50", "10.8.0.3"), 8777, "ab".repeat(32), "tok-en")
    private val pairing = Pairing("https://home.example.org", "p_1", "c_1", "Saba's PC", link, 1000, 2000, "boom")

    @Test fun recordRoundTripsThroughJson() {
        val store = PairingStore(File(tmp.root, "pairing.json"))
        assertEquals(pairing, store.decode(store.encode(pairing)))
        // The server's own JSON shape, with an unknown field, decodes too.
        val l = store.decode("""{"homeUrl":"h","phoneId":"p","pcClientId":"c","link":{"addresses":["1.2.3.4"],"port":9,"certSha256":"x","token":"t","extra":1}}""").link!!
        assertEquals(listOf("1.2.3.4"), l.addresses)
        assertEquals(9, l.port)
    }

    @Test fun savesReloadsAndClears() {
        val f = File(tmp.root, "pairing.json")
        val store = PairingStore(f)
        assertNull(store.current)
        store.save(pairing)
        assertEquals(pairing, PairingStore(f).current)
        store.update { it.copy(lastHomeError = null) }
        assertNull(PairingStore(f).current!!.lastHomeError)
        store.clear()
        assertFalse(f.exists())
        assertNull(store.state.value)
        assertNull(store.update { it.copy(pcName = "x") }) // unpaired: nothing to update
        assertFalse(f.exists())
    }

    @Test fun garbageFileMeansUnpaired() {
        val f = File(tmp.root, "pairing.json").also { it.writeText("not json") }
        assertNull(PairingStore(f).current)
    }

    @Test fun urlsFollowAddressOrderAndBracketIpv6() {
        assertEquals(listOf("wss://192.168.1.50:8777/", "wss://10.8.0.3:8777/"), link.urls())
        assertEquals(listOf("wss://[fe80::1]:9/"), LinkRecord(listOf("fe80::1"), 9).urls())
        assertTrue(LinkRecord().urls().isEmpty())
    }
}
