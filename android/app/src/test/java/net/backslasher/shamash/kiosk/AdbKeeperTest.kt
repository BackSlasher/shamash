package net.backslasher.shamash.kiosk

import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test

class AdbKeeperTest {
    private class FakeStore(var permitted: Boolean, var value: Int, val sticky: Boolean = false, val throwOnPut: Boolean = false) : AdbKeeper.Store {
        var writes = 0
        override fun permitted() = permitted
        override fun getInt(key: String) = value
        override fun putInt(key: String, value: Int): Boolean {
            if (throwOnPut) throw SecurityException("denied")
            writes++
            if (!sticky) this.value = value // sticky: Android reverts it (no Wi-Fi)
            return true
        }
    }

    @Test fun decision() {
        assertEquals(AdbAction.NOT_PERMITTED, AdbKeeper.decide(false, 0))
        assertEquals(AdbAction.NOT_PERMITTED, AdbKeeper.decide(false, 1))
        assertEquals(AdbAction.WRITE, AdbKeeper.decide(true, 0))
        assertEquals(AdbAction.ALREADY_ON, AdbKeeper.decide(true, 1))
    }

    @Test fun stateMapping() {
        assertEquals(AdbWifiState.NOT_PERMITTED, AdbKeeper.mapState(false, 0))
        assertEquals(AdbWifiState.ON, AdbKeeper.mapState(false, 1)) // on is on, whoever turned it on
        assertEquals(AdbWifiState.OFF, AdbKeeper.mapState(true, 0))
        assertEquals(AdbWifiState.ON, AdbKeeper.mapState(true, 1))
        assertEquals("not permitted", AdbWifiState.NOT_PERMITTED.text)
    }

    @Test fun writesWhenPermittedAndOff() {
        val s = FakeStore(true, 0)
        val lines = mutableListOf<String>()
        assertTrue(AdbKeeper.ensureOn(s) { l, _ -> lines += l })
        assertEquals(1, s.value)
        assertEquals(listOf("adb: wireless debugging turned on"), lines)
    }

    @Test fun leavesItAloneWhenAlreadyOn() {
        val s = FakeStore(true, 1)
        assertTrue(AdbKeeper.ensureOn(s) { _, _ -> })
        assertEquals(0, s.writes)
    }

    @Test fun neverWritesWithoutPermission() {
        val s = FakeStore(false, 0)
        assertFalse(AdbKeeper.ensureOn(s) { _, _ -> })
        assertEquals(0, s.writes)
    }

    @Test fun reportsRevertedWrite() {
        val s = FakeStore(true, 0, sticky = true)
        val lines = mutableListOf<String>()
        assertFalse(AdbKeeper.ensureOn(s) { l, _ -> lines += l })
        assertEquals(1, s.writes)
        assertTrue(lines.single().contains("reads 0 again"))
    }

    @Test fun securityExceptionIsSwallowed() {
        assertFalse(AdbKeeper.ensureOn(FakeStore(true, 0, throwOnPut = true)) { _, _ -> })
    }

    @Test fun wifiConnectedEventWritesOnlyWhenOffAndPermitted() {
        assertTrue(AdbKeeper.shouldWrite(true, 0, AdbEvent.WIFI_CONNECTED))
        assertFalse(AdbKeeper.shouldWrite(true, 1, AdbEvent.WIFI_CONNECTED))
        assertFalse(AdbKeeper.shouldWrite(false, 0, AdbEvent.WIFI_CONNECTED))
        assertTrue(AdbKeeper.shouldWrite(true, 0, AdbEvent.START))
    }

    @Test fun connectWritesOnceThenLeavesItAlone() {
        val s = FakeStore(true, 0)
        val lines = mutableListOf<String>()
        assertTrue(AdbKeeper.ensureOn(s, "wifi connected") { l, _ -> lines += l })
        assertTrue(AdbKeeper.ensureOn(s, "wifi connected") { l, _ -> lines += l })
        assertEquals(1, s.writes)
        assertEquals(listOf("adb: wireless debugging turned on (wifi connected)", "adb: wireless debugging already on"), lines)
    }
}
