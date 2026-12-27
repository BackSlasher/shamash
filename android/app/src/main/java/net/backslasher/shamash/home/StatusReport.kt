package net.backslasher.shamash.home

import net.backslasher.shamash.core.BatteryReading

/** Inputs of the maintenance menu's Status page. */
data class StatusInputs(
    val appVersion: String,
    val pairing: Pairing?,
    val battery: BatteryReading?,
    val deviceOwner: Boolean,
    val lockTaskActive: Boolean,
    val lockTaskConfigured: Boolean,
    val wifiSsid: String?,
    val nowMs: Long,
    /** [net.backslasher.shamash.update.UpdateState.text]. */
    val update: String = "idle",
    /** [net.backslasher.shamash.kiosk.AdbWifiState.text]. */
    val adbWifi: String = "unknown",
)

object StatusReport {
    fun ago(thenMs: Long?, nowMs: Long): String {
        if (thenMs == null) return "never"
        val s = ((nowMs - thenMs) / 1000).coerceAtLeast(0)
        return when {
            s < 90 -> "${s}s ago"
            s < 90 * 60 -> "${s / 60} min ago"
            s < 48 * 3600 -> "${s / 3600} h ago"
            else -> "${s / 86400} days ago"
        }
    }

    /** Label/value rows, owner-facing English. */
    fun rows(i: StatusInputs): List<Pair<String, String>> {
        val p = i.pairing
        val l = p?.link
        return buildList {
            add("App version" to i.appVersion)
            if (p == null) {
                add("Paired PC" to "not paired")
            } else {
                add("Paired PC" to "${p.pcName.ifBlank { "(unnamed)" }} (${p.pcClientId})")
                add("Phone id" to p.phoneId)
                add("Home server" to p.homeUrl)
                add("PC addresses" to (l?.addresses?.joinToString(", ")?.ifBlank { null } ?: "none yet"))
                add("Link port" to (l?.port?.toString() ?: "-"))
                add("Pinned certificate" to (l?.certSha256?.take(8)?.ifBlank { null } ?: "-"))
                add("PC record age" to ago(p.fetchedAt, i.nowMs))
                add("Last home contact" to ago(p.lastHomeContactAt, i.nowMs))
                add("Last home error" to (p.lastHomeError ?: "none"))
            }
            add("Battery" to (i.battery?.let { "${it.level}%, ${if (!it.charging) "not charging" else if (it.notWell) "on charger, draining" else "charging"}" } ?: "unknown"))
            add("Device owner" to if (i.deviceOwner) "yes" else "no")
            add("Lock task" to "${if (i.lockTaskActive) "active" else "not active"} (configured: ${if (i.lockTaskConfigured) "on" else "off"})")
            add("Update" to i.update)
            add("Wireless debugging" to i.adbWifi)
            add("Wi-Fi" to (i.wifiSsid ?: "not readable"))
        }
    }
}
