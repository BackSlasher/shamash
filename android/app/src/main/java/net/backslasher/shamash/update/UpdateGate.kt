package net.backslasher.shamash.update

import java.time.Instant
import java.time.LocalTime
import java.time.ZoneId

/** What the gate looks at for one candidate APK. */
data class GateInputs(
    val deviceOwner: Boolean,
    val candidateCode: Long,
    val runningCode: Long,
    val signersMatch: Boolean,
    val sessionIdle: Boolean,
    /** When this candidate version was first seen (ms); null when unknown. */
    val firstSeenMs: Long? = null,
)

/**
 * [allowed] false with [permanent] true means this candidate can never install (wrong signer, not newer, not owner);
 * false with [permanent] false means "not now" (outside the night window, a turn in progress).
 */
data class GateDecision(val allowed: Boolean, val reason: String, val permanent: Boolean = false) {
    companion object {
        val ALLOW = GateDecision(true, "ok")
    }
}

/** Pure decision whether to install now. [force] (the maintenance menu) skips only the window check. */
class UpdateGate(
    /** Hard rule: a candidate first seen this long ago installs at the next idle moment, whatever the window. */
    val hardMs: Long = 48 * 3_600_000L,
    private val zone: () -> ZoneId = { ZoneId.systemDefault() },
) {
    /** Whole hours a candidate has been pending when that reaches the hard threshold, else null. */
    fun hardPendingHours(firstSeenMs: Long?, nowMs: Long): Long? =
        firstSeenMs?.takeIf { nowMs - it >= hardMs }?.let { (nowMs - it) / 3_600_000L }

    fun inWindow(nowMs: Long): Boolean {
        val t = Instant.ofEpochMilli(nowMs).atZone(zone()).toLocalTime()
        return !t.isBefore(WINDOW_START) && t.isBefore(WINDOW_END)
    }

    fun decide(i: GateInputs, nowMs: Long, force: Boolean): GateDecision = when {
        !i.deviceOwner -> GateDecision(false, "not device owner", permanent = true)
        i.candidateCode <= i.runningCode ->
            GateDecision(false, "versionCode ${i.candidateCode} is not above running ${i.runningCode}", permanent = true)
        !i.signersMatch -> GateDecision(false, "signer mismatch", permanent = true)
        !i.sessionIdle -> GateDecision(false, "a session is in progress")
        hardPendingHours(i.firstSeenMs, nowMs) != null ->
            GateDecision(true, "pending ${hardPendingHours(i.firstSeenMs, nowMs)} h (hard rule)")
        !force && !inWindow(nowMs) -> GateDecision(false, "outside the 03:00-05:00 window")
        else -> GateDecision.ALLOW
    }

    companion object {
        val WINDOW_START: LocalTime = LocalTime.of(3, 0)
        val WINDOW_END: LocalTime = LocalTime.of(5, 0)
    }
}
