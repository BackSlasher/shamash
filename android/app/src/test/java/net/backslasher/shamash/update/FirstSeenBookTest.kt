package net.backslasher.shamash.update

import org.junit.Assert.assertEquals
import org.junit.Assert.assertNull
import org.junit.Test

class FirstSeenBookTest {
    @Test fun looksUpTheStoredTimeForTheSameVersionOnly() {
        val raw = FirstSeenBook.encode("0.1.32", 1234L)
        assertEquals(1234L, FirstSeenBook.lookup(raw, "0.1.32"))
        assertNull(FirstSeenBook.lookup(raw, "0.1.33")) // another version: the record is replaced, so it is pruned
        assertNull(FirstSeenBook.lookup(null, "0.1.32"))
    }

    @Test fun corruptDataIsEmptyAndNeverThrows() {
        for (bad in listOf("", "|", "garbage", "0.1.32|", "0.1.32|abc", "|12", "\u0000{{{")) {
            assertNull(bad, FirstSeenBook.lookup(bad, "0.1.32"))
        }
    }
}
