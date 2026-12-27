package net.backslasher.shamash.home

import java.io.File
import kotlinx.serialization.json.JsonNull
import kotlinx.serialization.json.boolean
import kotlinx.serialization.json.int
import kotlinx.serialization.json.Json
import kotlinx.serialization.json.jsonObject
import kotlinx.serialization.json.jsonPrimitive
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import net.backslasher.shamash.core.BatteryReading
import org.junit.Assert.assertEquals
import org.junit.Assert.assertTrue
import org.junit.Rule
import org.junit.Test
import org.junit.rules.TemporaryFolder

class StatusSamplerTest {
    @get:Rule val tmp = TemporaryFolder()
    private val pairing = Pairing("https://h", "p_1", "c_1", "PC", lastHomeContactAt = 1L)

    private fun sampler(
        p: Pairing? = pairing,
        link: PcLinkStatus = PcLinkStatus(true, "10.0.0.4", null, 1_800_000_000_000L),
        screen: ScreenStatus = ScreenStatus("idle", null, 1_800_000_000_000L),
        battery: BatteryReading? = BatteryReading(71, true),
    ) = StatusSampler(
        scope = CoroutineScope(Dispatchers.Unconfined),
        queue = SampleQueue(File(tmp.root, "s.jsonl")),
        version = "9.9.9",
        pairing = { p },
        pcLink = { link },
        wifi = { WifiStatus(true, "Home", "10.0.0.7") },
        screen = { screen },
        battery = { battery },
        clockOffsetSeconds = { 5 },
        nowMs = { 1_800_000_060_000L },
    )

    private fun parse(s: String) = Json.parseToJsonElement(s).jsonObject

    @Test fun chargingNotWellSample() {
        val o = parse(sampler(battery = BatteryReading(60, true, notWell = true, currentAvg = -420_000, dischargeSign = -1)).build())
        assertTrue(o["charging"]!!.jsonPrimitive.boolean)
        assertEquals("charging_not_well", o["charge"]!!.jsonPrimitive.content)
        assertEquals(-420_000, o["currentAvg"]!!.jsonPrimitive.int)
        assertEquals(-1, o["dischargeSign"]!!.jsonPrimitive.int)
        assertEquals("full", parse(sampler(battery = BatteryReading(100, true, full = true)).build())["charge"]!!.jsonPrimitive.content)
        assertEquals("not_charging", parse(sampler(battery = BatteryReading(50, false)).build())["charge"]!!.jsonPrimitive.content)
    }

    @Test fun shapeWhenUp() {
        val o = parse(sampler().build())
        assertEquals("2027-01-15T08:01:05Z", o["at"]!!.jsonPrimitive.content)
        assertEquals("9.9.9", o["v"]!!.jsonPrimitive.content)
        assertEquals("up", o["pc"]!!.jsonPrimitive.content)
        assertEquals("10.0.0.4", o["pcAddr"]!!.jsonPrimitive.content)
        assertEquals(JsonNull, o["pcError"])
        assertEquals("2027-01-15T08:00:05Z", o["pcUpSince"]!!.jsonPrimitive.content)
        val w = o["wifi"]!!.jsonObject
        assertTrue(w["connected"]!!.jsonPrimitive.boolean)
        assertEquals("Home", w["ssid"]!!.jsonPrimitive.content)
        assertEquals("10.0.0.7", w["ip"]!!.jsonPrimitive.content)
        assertEquals("idle", o["screen"]!!.jsonPrimitive.content)
        assertEquals(JsonNull, o["errorKind"])
        assertEquals("2027-01-15T08:00:05Z", o["screenSince"]!!.jsonPrimitive.content)
        assertEquals(71, o["battery"]!!.jsonPrimitive.int)
        assertTrue(o["charging"]!!.jsonPrimitive.boolean)
        assertEquals("charging", o["charge"]!!.jsonPrimitive.content)
        assertEquals(JsonNull, o["currentAvg"])
        assertEquals(JsonNull, o["dischargeSign"])
        assertTrue(o["homeOk"]!!.jsonPrimitive.boolean)
    }

    @Test fun downWithErrorAndGreyScreen() {
        val o = parse(sampler(
            link = PcLinkStatus(false, "10.0.0.4", "x".repeat(300), null),
            screen = ScreenStatus("error", "no_network", 1_800_000_000_000L),
            p = pairing.copy(lastHomeError = "boom"),
        ).build())
        assertEquals("down", o["pc"]!!.jsonPrimitive.content)
        assertEquals(200, o["pcError"]!!.jsonPrimitive.content.length)
        assertEquals(JsonNull, o["pcUpSince"])
        assertEquals("no_network", o["errorKind"]!!.jsonPrimitive.content)
        assertEquals(false, o["homeOk"]!!.jsonPrimitive.boolean)
    }

    @Test fun unpairedHasNoAddress() {
        val o = parse(sampler(p = null, battery = null).build())
        assertEquals("unpaired", o["pc"]!!.jsonPrimitive.content)
        assertEquals(JsonNull, o["pcAddr"])
        assertEquals(JsonNull, o["battery"])
        assertEquals(false, o["homeOk"]!!.jsonPrimitive.boolean)
    }

    @Test fun sampleNowQueues() {
        val s = sampler()
        s.sampleNow()
        s.sampleNow()
        assertEquals(2, SampleQueue(File(tmp.root, "s.jsonl")).size)
    }
}
