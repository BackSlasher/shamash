package net.backslasher.shamash.home

import net.backslasher.shamash.core.BatteryReading
import org.junit.Assert.assertEquals
import org.junit.Assert.assertTrue
import org.junit.Test

class StatusReportTest {
    @Test fun showsPinPrefixAndAges() {
        val p = Pairing("https://h", "p_1", "c_1", "PC", LinkRecord(listOf("1.2.3.4", "5.6.7.8"), 8777, "0123456789abcdef", "secret"), 0, 600_000, "boom")
        val rows = StatusReport.rows(StatusInputs("1.0", p, BatteryReading(50, false), true, false, true, null, 1_200_000)).toMap()
        assertEquals("01234567", rows["Pinned certificate"])
        assertEquals("1.2.3.4, 5.6.7.8", rows["PC addresses"])
        assertEquals("20 min ago", rows["PC record age"])
        assertEquals("10 min ago", rows["Last home contact"])
        assertEquals("50%, not charging", rows["Battery"])
        assertEquals("not readable", rows["Wi-Fi"])
        assertTrue(rows.values.none { it.contains("secret") })
    }

    @Test fun unpaired() {
        val rows = StatusReport.rows(StatusInputs("1.0", null, null, false, false, false, "Home", 0)).toMap()
        assertEquals("not paired", rows["Paired PC"])
        assertEquals("Home", rows["Wi-Fi"])
    }

    @Test fun showsUpdateState() {
        val rows = StatusReport.rows(StatusInputs("1.0", null, null, true, false, false, null, 0, update = "downloaded 1.1")).toMap()
        assertEquals("downloaded 1.1", rows["Update"])
        assertEquals("idle", StatusReport.rows(StatusInputs("1.0", null, null, true, false, false, null, 0)).toMap()["Update"])
    }

    @Test fun showsWirelessDebugging() {
        val rows = StatusReport.rows(StatusInputs("1.0", null, null, true, false, false, null, 0, adbWifi = "not permitted")).toMap()
        assertEquals("not permitted", rows["Wireless debugging"])
        assertEquals("unknown", StatusReport.rows(StatusInputs("1.0", null, null, true, false, false, null, 0)).toMap()["Wireless debugging"])
    }
}
