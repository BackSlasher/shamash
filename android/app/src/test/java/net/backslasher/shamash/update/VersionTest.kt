package net.backslasher.shamash.update

import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test

class VersionTest {
    @Test fun ordersNumerically() {
        assertTrue(Version.compare("0.1.31", "0.1.32") < 0)
        assertTrue(Version.compare("0.1.32", "0.2.0") < 0)
        assertTrue(Version.compare("0.1.9", "0.1.10") < 0) // not a string comparison
        assertTrue(Version.compare("1.0", "0.9.9") > 0)
        assertEquals(0, Version.compare("1.2", "1.2.0"))
        assertEquals(0, Version.compare("v1.2.3", "1.2.3"))
    }

    @Test fun neverCrashesOnJunk() {
        assertEquals(0, Version.compare("", ""))
        assertEquals(0, Version.compare("abc", "x.y"))
        assertTrue(Version.compare("1.2.3+sha", "1.2.2") > 0)
        assertEquals(listOf(999999999999999L), Version.parse("99999999999999999999999"))
        assertTrue(Version.isNewer("0.1.32", "0.1.31"))
        assertFalse(Version.isNewer("0.1.31", "0.1.31"))
    }

    @Test fun safeNamesOnly() {
        assertTrue(Version.isSafe("0.1.32"))
        assertFalse(Version.isSafe("../1.0"))
        assertFalse(Version.isSafe("1.0/x"))
        assertFalse(Version.isSafe(""))
    }
}
