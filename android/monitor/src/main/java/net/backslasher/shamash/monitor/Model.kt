package net.backslasher.shamash.monitor

import java.time.Instant
import kotlinx.serialization.Serializable
import kotlinx.serialization.json.Json

/** Everything is nullable/defaulted: the server may add, drop or null any field. Unknown fields are ignored. */
@Serializable
data class StatusDoc(
    val serverTime: String? = null,
    val pcs: List<PcStatus> = emptyList(),
)

@Serializable
data class DeviceError(val at: String? = null, val stage: String? = null, val message: String? = null)

@Serializable
data class Disconnect(
    val start: String? = null,
    val end: String? = null,
    val minutes: Int? = null,
    val pcError: String? = null,
)

@Serializable
data class TodayStats(
    val pcAwakeMin: Int? = null,
    val phoneUpMin: Int? = null,
    val linkedMin: Int? = null,
    val disconnectAwakeMin: Int? = null,
    val disconnects: List<Disconnect> = emptyList(),
)

@Serializable
data class PhoneStatus(
    val id: String? = null,
    val name: String? = null,
    val lastSeenAt: String? = null,
    val version: String? = null,
    val battery: Int? = null,
    val charging: Boolean? = null,
    val update: String? = null,
    val lastError: DeviceError? = null,
    val lastSampleAt: String? = null,
    /** "up", "down", "unpaired" or null. */
    val pc: String? = null,
    val screen: String? = null,
    /** From the latest sample: "charging", "charging_not_well", "not_charging", "full" or null. */
    val charge: String? = null,
)

@Serializable
data class PcStatus(
    val id: String? = null,
    val name: String? = null,
    val lastSeenAt: String? = null,
    val version: String? = null,
    val health: String? = null,
    val update: String? = null,
    val uptimeSeconds: Long? = null,
    val lastError: DeviceError? = null,
    val lastTurnAt: String? = null,
    val turnsToday: Int? = null,
    val costToday: Double? = null,
    val lastSampleAt: String? = null,
    val linkListening: Boolean? = null,
    val phoneListeners: Int? = null,
    val uncleanExitsToday: Int? = null,
    val today: TodayStats? = null,
    val phones: List<PhoneStatus> = emptyList(),
)

object StatusParser {
    private val json = Json {
        ignoreUnknownKeys = true
        isLenient = true
        coerceInputValues = true
        explicitNulls = false
    }

    /** Throws on malformed JSON (caller maps that to a server error). */
    fun parse(text: String): StatusDoc = json.decodeFromString(StatusDoc.serializer(), text)
}

fun parseInstant(s: String?): Instant? =
    if (s.isNullOrBlank()) null else try { Instant.parse(s) } catch (_: Exception) { null }
