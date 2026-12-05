package net.backslasher.shamash.update

import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test

class ApkInspectorTest {
    @Test fun signersMatchNeedsEqualNonEmptySets() {
        assertTrue(ApkInspector.signersMatch(setOf("aa"), setOf("aa")))
        assertTrue(ApkInspector.signersMatch(setOf("aa", "bb"), setOf("bb", "aa")))
        assertFalse(ApkInspector.signersMatch(setOf("aa"), setOf("bb")))
        assertFalse(ApkInspector.signersMatch(setOf("aa"), setOf("aa", "bb")))
        assertFalse(ApkInspector.signersMatch(emptySet(), emptySet())) // unreadable signers never match
    }

    @Test fun sha256HexIsLowerCaseHex() {
        assertEquals("e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855", ApkInspector.sha256Hex(ByteArray(0)))
    }
}
