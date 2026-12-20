package net.backslasher.shamash.kiosk

import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test

class UpsideDownTest {
    @Test fun upsideDownSwitchesToReverse() {
        assertTrue(UpsideDown.next(false, 180))
        assertTrue(UpsideDown.next(false, 150))
        assertTrue(UpsideDown.next(false, 210))
    }

    @Test fun uprightSwitchesBack() {
        assertFalse(UpsideDown.next(true, 0))
        assertFalse(UpsideDown.next(true, 330))
        assertFalse(UpsideDown.next(true, 30))
    }

    @Test fun hysteresisKeepsChoiceInBetween() {
        for (a in listOf(31, 90, 120, 149, 211, 270, 329)) {
            assertFalse("upright at $a", UpsideDown.next(false, a))
            assertTrue("reverse at $a", UpsideDown.next(true, a))
        }
    }

    @Test fun unknownKeepsChoice() {
        assertFalse(UpsideDown.next(false, -1))
        assertTrue(UpsideDown.next(true, -1))
    }
}
