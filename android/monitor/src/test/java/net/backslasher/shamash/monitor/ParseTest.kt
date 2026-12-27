package net.backslasher.shamash.monitor

import org.junit.Assert.assertEquals
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test

class ParseTest {
    private val sample = """
    { "serverTime": "2026-12-20T14:10:00Z", "futureField": {"x": 1},
      "pcs": [ {
        "id": "c_1", "name": "DESKTOP-ABC", "lastSeenAt": "2026-12-20T14:09:00Z", "version": "0.1.43", "health": "idle",
        "update": "up to date", "uptimeSeconds": 7356, "lastError": { "at": "2026-12-20T10:00:00Z", "stage": "turn", "message": "boom", "extra": 1 },
        "lastTurnAt": null, "turnsToday": 3, "costToday": null,
        "lastSampleAt": null, "linkListening": null, "phoneListeners": null,
        "uncleanExitsToday": 0, "brandNew": [1,2],
        "today": { "pcAwakeMin": 412, "phoneUpMin": 600, "linkedMin": 400, "disconnectAwakeMin": 7,
                   "disconnects": [ { "start": "2026-12-20T08:00:00Z", "end": "2026-12-20T08:07:00Z", "minutes": 7, "pcError": null } ] },
        "phones": [ { "id": "p_1", "name": "Pixel 7 Pro", "lastSeenAt": "2026-12-20T14:08:00Z", "version": "0.1.42",
                      "battery": 35, "charging": true, "update": "downloaded 0.1.43",
                      "lastError": null, "lastSampleAt": null, "pc": null, "screen": "idle", "charge": "charging_not_well" } ]
      } ] }
    """

    @Test fun parsesSample() {
        val d = StatusParser.parse(sample)
        val pc = d.pcs.single()
        assertEquals("DESKTOP-ABC", pc.name)
        assertEquals(3, pc.turnsToday)
        assertNull(pc.lastTurnAt)
        assertNull(pc.costToday)
        assertNull(pc.linkListening)
        assertEquals("boom", pc.lastError?.message)
        assertEquals(7, pc.today?.disconnects?.single()?.minutes)
        assertNull(pc.today?.disconnects?.single()?.pcError)
        val ph = pc.phones.single()
        assertEquals(35, ph.battery)
        assertEquals(true, ph.charging)
        assertNull(ph.lastError)
        assertNull(ph.pc)
        assertEquals("idle", ph.screen)
        assertEquals("charging_not_well", ph.charge)
    }

    @Test fun emptyAndNullTolerated() {
        assertTrue(StatusParser.parse("{}").pcs.isEmpty())
        val d = StatusParser.parse("""{"serverTime":null,"pcs":[{"phones":null,"today":null}]}""")
        assertEquals(1, d.pcs.size)
        assertTrue(d.pcs[0].phones.isEmpty())
        assertNull(d.pcs[0].today)
    }
}
