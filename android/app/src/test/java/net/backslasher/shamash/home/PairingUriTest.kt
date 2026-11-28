package net.backslasher.shamash.home

import org.junit.Assert.assertEquals
import org.junit.Assert.assertNull
import org.junit.Test

class PairingUriTest {
    @Test fun parsesTheQrPayload() {
        val r = PairingUri.parse("shamash://pair?home=https%3A%2F%2Fhome.example.org%2F&pc=c_7f3a&code=ABCD2345")
        assertEquals(PairingRequest("https://home.example.org", "c_7f3a", "ABCD2345"), r)
    }

    @Test fun keepsAPathInTheHomeUrlAndNormalisesTheCode() {
        val r = PairingUri.parse(" shamash://pair?code=abcd-2345&pc=c_1&home=http%3A%2F%2F10.0.0.5%3A8080%2Fshamash ")!!
        assertEquals("http://10.0.0.5:8080/shamash", r.homeUrl)
        assertEquals("ABCD2345", r.code)
    }

    @Test fun rejectsOtherThings() {
        assertNull(PairingUri.parse("https://example.org/?code=ABCD"))
        assertNull(PairingUri.parse("shamash://other?home=https%3A%2F%2Fh&code=A"))
        assertNull(PairingUri.parse("shamash://pairing?home=https%3A%2F%2Fh.example&code=A"))
        assertNull(PairingUri.parse("shamash://pair?pc=c_1&code=ABCD"))                       // no home
        assertNull(PairingUri.parse("shamash://pair?home=ftp%3A%2F%2Fh.example&code=ABCD"))   // not http(s)
        assertNull(PairingUri.parse("shamash://pair?home=https%3A%2F%2Fh.example&pc=c_1"))    // no code
        assertNull(PairingUri.parse("shamash://pair?home=%ZZ&code=A"))                        // bad escape
        assertNull(PairingUri.parse(""))
    }

    @Test fun manualEntryHasNoPc() {
        val r = PairingUri.build(" https://home.example.org/ ", null, " ab cd ")!!
        assertEquals(PairingRequest("https://home.example.org", null, "ABCD"), r)
        assertNull(PairingUri.build("", null, "ABCD"))
        assertNull(PairingUri.build("https://home.example.org", null, "  "))
    }
}
