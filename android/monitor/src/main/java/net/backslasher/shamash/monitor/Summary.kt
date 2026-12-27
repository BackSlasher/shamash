package net.backslasher.shamash.monitor

import java.time.Duration
import java.time.Instant
import java.time.ZoneId
import java.time.format.DateTimeFormatter
import java.util.Locale

enum class ErrorKind(val short: String, val plain: String) {
    NO_CERTIFICATE(
        "no certificate chosen",
        "No certificate has been chosen yet. Tap \"Choose certificate\" and pick the family certificate.",
    ),
    CERT_REJECTED(
        "certificate rejected",
        "The server did not accept the certificate. Choose the certificate again, or check that it is the right one and has not expired.",
    ),
    NO_INTERNET(
        "no internet",
        "Could not reach the server. Check that this phone has an internet connection.",
    ),
    SERVER("server error", "The server answered, but with an error. Try again in a few minutes."),
    OTHER("unexpected problem", "Something unexpected went wrong. Try again in a few minutes."),
}

sealed interface FetchResult {
    data class Ok(val status: StatusDoc) : FetchResult
    data class Failed(val kind: ErrorKind, val detail: String? = null) : FetchResult
}

const val OFFLINE_AFTER_MIN = 15L
const val DISCONNECT_NOTICE_MIN = 5

private val timeFmt = DateTimeFormatter.ofPattern("HH:mm", Locale.ENGLISH)
private val dateTimeFmt = DateTimeFormatter.ofPattern("d MMM HH:mm", Locale.ENGLISH)

/** "14:02" if on the same local day as [now], otherwise "3 Dec 14:02". */
fun clock(t: Instant, now: Instant, zone: ZoneId): String {
    val lt = t.atZone(zone)
    return if (lt.toLocalDate() == now.atZone(zone).toLocalDate()) timeFmt.format(lt) else dateTimeFmt.format(lt)
}

/** "7 min", "2 h", "3 d". */
fun durationText(d: Duration): String {
    val min = d.toMinutes().coerceAtLeast(0)
    return when {
        min < 60 -> "$min min"
        min < 48 * 60 -> "${min / 60} h"
        else -> "${min / (24 * 60)} d"
    }
}

/** "just now", "3 min ago", "2 h ago", "never". */
fun ago(t: Instant?, now: Instant): String {
    if (t == null) return "never"
    val d = Duration.between(t, now)
    return if (d.toMinutes() < 1) "just now" else durationText(d) + " ago"
}

fun isOffline(lastSeen: Instant?, now: Instant): Boolean =
    lastSeen == null || Duration.between(lastSeen, now).toMinutes() >= OFFLINE_AFTER_MIN

/** The reference "now" for a status document: the server's own clock if it sent one (phone clock skew is harmless). */
fun referenceTime(status: StatusDoc, fallback: Instant): Instant = parseInstant(status.serverTime) ?: fallback

/** One-line notification text. Problems come first, then the good news. */
fun summarize(result: FetchResult, now: Instant, zone: ZoneId): String = when (result) {
    is FetchResult.Failed -> "Can't reach Athena: ${result.kind.short}"
    is FetchResult.Ok -> {
        val ref = referenceTime(result.status, now)
        val pcs = result.status.pcs
        when {
            pcs.isEmpty() -> "No PC registered yet"
            pcs.size == 1 -> summarizePc(pcs[0], ref, zone)
            else -> pcs.joinToString(" | ") { (it.name ?: "PC") + ": " + summarizePc(it, ref, zone) }
        }
    }
}

private fun summarizePc(pc: PcStatus, now: Instant, zone: ZoneId): String {
    val problems = mutableListOf<String>()
    val good = mutableListOf<String>()

    val pcSeen = parseInstant(pc.lastSeenAt)
    val pcOffline = isOffline(pcSeen, now)

    val phone = pc.phones.firstOrNull()
    var phoneOffline = false
    if (phone == null) {
        problems += "No phone paired"
    } else {
        val seen = parseInstant(phone.lastSeenAt)
        phoneOffline = isOffline(seen, now)
        val pct = phone.battery?.let { "$it%" }
        if (phoneOffline) {
            problems += if (seen == null) "Phone never seen" else "Phone offline ${durationText(Duration.between(seen, now))}"
        } else if (phone.charging == false) {
            problems += "Phone not charging" + (pct?.let { " $it" } ?: "")
        } else if (phone.charge == "charging_not_well") {
            problems += "Phone on charger but not charging properly" + (pct?.let { " $it" } ?: "")
        } else {
            good += listOfNotNull("Phone ✓", pct, if (phone.charging == true) "charging" else null).joinToString(" ")
        }
    }

    if (pcOffline) {
        problems += if (pcSeen == null) "PC never seen" else "PC offline since ${clock(pcSeen, now, zone)}"
    } else {
        val disc = pc.today?.disconnectAwakeMin ?: 0
        if (!phoneOffline && phone != null && disc >= DISCONNECT_NOTICE_MIN) {
            problems += "PC awake but phone disconnected $disc min today"
        } else if (!phoneOffline && phone?.pc == "down") {
            problems += "Phone can't reach the PC"
        }
        if ((pc.uncleanExitsToday ?: 0) > 0) problems += "PC restarted unexpectedly ${pc.uncleanExitsToday}× today"
        good += "PC ✓"
        parseInstant(pc.lastTurnAt)?.let { good += "last turn ${clock(it, now, zone)}" }
    }
    return (problems + good).joinToString(" · ")
}
