package net.backslasher.shamash.home

import java.time.Instant
import java.time.ZoneOffset
import java.time.format.DateTimeFormatter
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.delay
import kotlinx.coroutines.launch
import kotlinx.serialization.json.JsonNull
import kotlinx.serialization.json.JsonPrimitive
import kotlinx.serialization.json.buildJsonObject
import kotlinx.serialization.json.put
import net.backslasher.shamash.core.BatteryReading

/** The idle socket as the sampler sees it. */
data class PcLinkStatus(val up: Boolean, val addr: String?, val error: String?, val upSinceMs: Long?)

/** The active Wi-Fi network. */
data class WifiStatus(val connected: Boolean, val ssid: String?, val ip: String?)

/** The screen state and when it began. */
data class ScreenStatus(val screen: String, val errorKind: String?, val sinceMs: Long)

/**
 * Takes one phone status sample per minute (docs/home-protocol.md, "Status samples") into [queue]. Nothing here touches
 * the screen or the network; the upload is [HomeSync]'s.
 */
class StatusSampler(
    private val scope: CoroutineScope,
    private val queue: SampleQueue,
    private val version: String,
    private val pairing: () -> Pairing?,
    /** Reading it consumes the failure message (the channel forgets it). */
    private val pcLink: () -> PcLinkStatus,
    private val wifi: () -> WifiStatus,
    private val screen: () -> ScreenStatus,
    private val battery: () -> BatteryReading?,
    private val clockOffsetSeconds: () -> Long = { 0 },
    private val nowMs: () -> Long = { System.currentTimeMillis() },
    private val everyMs: Long = 60_000L,
) {
    private fun iso(ms: Long): String = FORMAT.format(Instant.ofEpochMilli(ms + clockOffsetSeconds() * 1000))

    /** Builds the sample JSON line for now. */
    fun build(): String {
        val p = pairing()
        val unpaired = p == null || p.pcClientId.isBlank()
        val link = pcLink()
        val w = wifi()
        val s = screen()
        val b = battery()
        return buildJsonObject {
            put("at", iso(nowMs()))
            put("v", version)
            put("pc", if (unpaired) "unpaired" else if (link.up) "up" else "down")
            put("pcAddr", if (unpaired) JsonNull else link.addr?.let { JsonPrimitive(it) } ?: JsonNull)
            put("pcError", link.error?.take(200)?.let { JsonPrimitive(it) } ?: JsonNull)
            put("pcUpSince", if (link.up) link.upSinceMs?.let { JsonPrimitive(iso(it)) } ?: JsonNull else JsonNull)
            put("wifi", buildJsonObject {
                put("connected", w.connected)
                put("ssid", w.ssid?.let { JsonPrimitive(it) } ?: JsonNull)
                put("ip", w.ip?.let { JsonPrimitive(it) } ?: JsonNull)
            })
            put("screen", s.screen)
            put("errorKind", s.errorKind?.let { JsonPrimitive(it) } ?: JsonNull)
            put("screenSince", iso(s.sinceMs))
            put("battery", b?.let { JsonPrimitive(it.level) } ?: JsonNull)
            put("charging", b?.let { JsonPrimitive(it.charging) } ?: JsonNull)
            put("charge", b?.let { JsonPrimitive(it.charge) } ?: JsonNull)
            put("currentAvg", b?.currentAvg?.let { JsonPrimitive(it) } ?: JsonNull)
            put("dischargeSign", b?.dischargeSign?.let { JsonPrimitive(it) } ?: JsonNull)
            put("homeOk", p != null && p.lastHomeContactAt != null && p.lastHomeError == null)
        }.toString()
    }

    fun sampleNow() {
        try {
            queue.append(build())
        } catch (e: CancellationException) {
            throw e
        } catch (_: Exception) {
        }
    }

    fun start() {
        scope.launch(kotlinx.coroutines.Dispatchers.IO) {
            while (true) {
                sampleNow()
                delay(everyMs)
            }
        }
    }

    companion object {
        private val FORMAT: DateTimeFormatter = DateTimeFormatter.ofPattern("yyyy-MM-dd'T'HH:mm:ss'Z'").withZone(ZoneOffset.UTC)
    }
}
