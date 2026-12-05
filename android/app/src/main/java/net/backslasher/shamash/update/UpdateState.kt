package net.backslasher.shamash.update

import java.time.Instant

/** The last known update status; [text] is what the Status page and the phone heartbeat show. */
sealed class UpdateState {
    abstract val text: String

    object Idle : UpdateState() { override val text = "idle" }
    data class Downloaded(val version: String, val pendingHours: Long? = null) : UpdateState() {
        override val text get() =
            if (pendingHours == null) "downloaded $version" else "downloaded $version (pending $pendingHours h, installing when idle)"
    }
    data class Installed(val version: String, val atMs: Long) : UpdateState() {
        override val text get() = "installed $version at ${Instant.ofEpochMilli(atMs)}"
    }
    data class Failed(val why: String) : UpdateState() { override val text get() = "failed $why" }
}
