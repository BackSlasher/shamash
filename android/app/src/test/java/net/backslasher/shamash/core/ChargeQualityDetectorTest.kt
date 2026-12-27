package net.backslasher.shamash.core

import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test

class ChargeQualityDetectorTest {
    private val out = -500_000   // 500 mA out, documented sign
    private val inn = 800_000

    private fun ChargeQualityDetector.feed(v: Int?, n: Int = 1, plugged: Boolean = true, level: Int = 70, full: Boolean = false): Boolean {
        var r = poor
        repeat(n) { r = onWindow(v, plugged, level, full) }
        return r
    }

    @Test fun steadyDrainEntersAfterSixtySeconds() {
        val d = ChargeQualityDetector(-1)
        assertFalse(d.feed(out, 11))
        assertTrue(d.feed(out))
    }

    @Test fun onePositiveWindowResetsEntryCount() {
        val d = ChargeQualityDetector(-1)
        d.feed(out, 11)
        d.feed(inn)
        assertFalse(d.feed(out, 11))
        assertTrue(d.feed(out))
    }

    @Test fun deadBandCountsAsFine() {
        val d = ChargeQualityDetector(-1)
        d.feed(out, 5)
        d.feed(-30_000)  // 30 mA out: inside the 50 mA dead-band (µA device)
        assertFalse(d.feed(out, 11))
    }

    @Test fun milliampDeviceDeadBand() {
        val d = ChargeQualityDetector(-1)
        assertFalse(d.feed(-40, 30))   // 40 mA out is noise
        assertTrue(d.feed(-300, 12))
    }

    @Test fun exitNeedsDwellAndSixtySecondsOfNotOut() {
        val d = ChargeQualityDetector(-1)
        d.feed(out, 12)
        assertTrue(d.poor)
        // 12 fine windows right after entering: dwell (24 windows) not reached yet
        assertTrue(d.feed(inn, 11))
        assertTrue(d.feed(inn))  // 12th fine window, dwell is 12 of 24
        assertTrue(d.feed(inn, 11))
        assertFalse(d.feed(inn))  // dwell 24 reached
    }

    @Test fun zeroCurrentCountsAsFineForExit() {
        val d = ChargeQualityDetector(-1)
        d.feed(out, 12)
        assertFalse(d.feed(0, 24))
    }

    @Test fun flappingNeverOscillatesFasterThanDwell() {
        val d = ChargeQualityDetector(-1)
        var last = false
        var lastChange = 0
        var minGap = Int.MAX_VALUE
        // 5 out then 5 in, repeatedly: never 12 in a row either way
        for (i in 0 until 600) {
            val v = if ((i / 5) % 2 == 0) out else inn
            val now = d.onWindow(v, true, 70, false)
            if (now != last) { minGap = minOf(minGap, i - lastChange); lastChange = i; last = now }
        }
        assertEquals(Int.MAX_VALUE, minGap)
        // long out then touched: 12 in 12 out repeating
        val e = ChargeQualityDetector(-1)
        var enteredAt = -1
        var gaps = mutableListOf<Int>()
        var prev = false
        for (i in 0 until 1200) {
            val v = if ((i / 12) % 2 == 0) out else inn
            val now = e.onWindow(v, true, 70, false)
            if (now && !prev) enteredAt = i
            if (!now && prev) gaps += i - enteredAt
            prev = now
        }
        assertTrue(gaps.isNotEmpty())
        assertTrue(gaps.all { it >= ChargeQualityDetector.MIN_DWELL_WINDOWS })
    }

    @Test fun reentryNeedsFullSixtySecondsAfterExit() {
        val d = ChargeQualityDetector(-1)
        d.feed(out, 12)
        d.feed(inn, 24)
        assertFalse(d.poor)
        assertFalse(d.feed(out, 11))
        assertTrue(d.feed(out))
    }

    @Test fun fullBatteryNeverEnters() {
        val d = ChargeQualityDetector(-1)
        assertFalse(d.feed(out, 50, level = 99))
        assertFalse(d.feed(out, 50, level = 80, full = true))
    }

    @Test fun reachingFullExitsAtOnce() {
        val d = ChargeQualityDetector(-1)
        d.feed(out, 12)
        assertFalse(d.feed(out, level = 99))
    }

    @Test fun unplugExitsAndRestartsCount() {
        val d = ChargeQualityDetector(-1)
        d.feed(out, 12)
        assertFalse(d.feed(out, plugged = false))
        assertFalse(d.feed(out, 11))
        assertTrue(d.feed(out))
    }

    @Test fun unsupportedNullNeverEnters() {
        val d = ChargeQualityDetector(-1)
        assertFalse(d.feed(null, 100))
        assertFalse(d.feed(0, 100))
    }

    @Test fun noEntryBeforeCalibration() {
        val d = ChargeQualityDetector()
        assertFalse(d.feed(out, 100))
        assertNull(d.dischargeSign)
    }

    @Test fun calibrationViaLevelRiseWhilePlugged() {
        var learned = 0
        val d = ChargeQualityDetector { learned = it }
        d.feed(inn, 5, level = 50)
        assertNull(d.dischargeSign)
        d.feed(inn, 1, level = 51)   // 6th consistent window, level rose by 1
        assertEquals(-1, learned)    // positive is into the battery -> discharge is negative
        assertTrue(d.feed(out, 12, level = 51))
    }

    @Test fun levelRiseWithInvertedDevice() {
        val d = ChargeQualityDetector()
        d.feed(-400_000, 6, level = 40)
        d.feed(-400_000, 1, level = 41)
        assertEquals(1, d.dischargeSign)
    }

    @Test fun noCalibrationWithoutLevelRiseOrConsistency() {
        val d = ChargeQualityDetector()
        d.feed(inn, 30, level = 50)
        assertNull(d.dischargeSign)
        for (i in 0 until 30) d.feed(if (i % 2 == 0) inn else out, level = 50 + i)
        assertNull(d.dischargeSign)
    }

    @Test fun firstLearnedValueWinsAndNeverFlips() {
        val d = ChargeQualityDetector()
        d.feed(inn, 7, level = 50)
        d.feed(inn, 1, level = 51)
        assertEquals(-1, d.dischargeSign)
        d.feed(500_000, 40, plugged = false)   // conflicting unplugged evidence
        d.feed(-400_000, 8, level = 52)
        d.feed(-400_000, 1, level = 53)
        assertEquals(-1, d.dischargeSign)
    }

    @Test fun invertedSignDeviceAfterCalibration() {
        var learned = 0
        val d = ChargeQualityDetector { learned = it }
        // before calibration, positive = into the battery, so a positive drain looks fine
        assertFalse(d.feed(500_000, 20))
        // unplugged: this device reports discharge as positive
        d.feed(500_000, 6, plugged = false)
        assertEquals(1, learned)
        assertEquals(1, d.dischargeSign)
        assertFalse(d.feed(-500_000, 30))      // negative = charging on this device
        assertTrue(d.feed(500_000, 12))
    }

    @Test fun calibrationNeedsConsistentSignAndStoredSignIsUsed() {
        var learned = 0
        val d = ChargeQualityDetector { learned = it }
        d.feed(500_000, 5, plugged = false)
        d.feed(-500_000, 5, plugged = false)
        assertEquals(0, learned)
        assertNull(d.dischargeSign)
        val stored = ChargeQualityDetector(1)
        assertTrue(stored.feed(500_000, 12))
    }
}
