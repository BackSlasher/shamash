package net.backslasher.shamash.update

import java.time.ZoneId
import java.time.ZonedDateTime
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test

class UpdateGateTest {
    private val zone = ZoneId.of("Asia/Jerusalem")
    private val gate = UpdateGate { zone }
    private fun at(h: Int, m: Int = 0) = ZonedDateTime.of(2026, 12, 6, h, m, 0, 0, zone).toInstant().toEpochMilli()
    private val ok = GateInputs(deviceOwner = true, candidateCode = 33, runningCode = 32, signersMatch = true, sessionIdle = true)

    @Test fun windowIsThreeToFiveLocal() {
        assertFalse(gate.inWindow(at(2, 59)))
        assertTrue(gate.inWindow(at(3, 0)))
        assertTrue(gate.inWindow(at(4, 59)))
        assertFalse(gate.inWindow(at(5, 0)))
        assertFalse(gate.inWindow(at(14)))
    }

    @Test fun installsInWindowWhenEverythingHolds() {
        assertTrue(gate.decide(ok, at(3, 30), force = false).allowed)
    }

    @Test fun waitsOutsideWindowButForceSkipsOnlyTheWindow() {
        val d = gate.decide(ok, at(14), force = false)
        assertFalse(d.allowed); assertFalse(d.permanent)
        assertTrue(gate.decide(ok, at(14), force = true).allowed)
        // force never skips the idle check or the permanent refusals
        assertFalse(gate.decide(ok.copy(sessionIdle = false), at(14), force = true).allowed)
        assertFalse(gate.decide(ok.copy(signersMatch = false), at(4), force = true).allowed)
        assertFalse(gate.decide(ok.copy(deviceOwner = false), at(4), force = true).allowed)
    }

    @Test fun refusesWithTheReason() {
        assertEquals("signer mismatch", gate.decide(ok.copy(signersMatch = false), at(4), false).reason)
        assertTrue(gate.decide(ok.copy(signersMatch = false), at(4), false).permanent)
        assertEquals("not device owner", gate.decide(ok.copy(deviceOwner = false), at(4), false).reason)
        assertFalse(gate.decide(ok.copy(candidateCode = 32), at(4), false).allowed) // same code
        assertFalse(gate.decide(ok.copy(candidateCode = 31), at(4), false).allowed) // downgrade
        val busy = gate.decide(ok.copy(sessionIdle = false), at(4), false)
        assertFalse(busy.allowed); assertFalse(busy.permanent)
    }

    @Test fun followsTheClockNotTheDate() {
        // 03:30 local in summer time too
        val summer = ZonedDateTime.of(2026, 7, 1, 3, 30, 0, 0, zone).toInstant().toEpochMilli()
        assertTrue(gate.inWindow(summer))
    }
}
