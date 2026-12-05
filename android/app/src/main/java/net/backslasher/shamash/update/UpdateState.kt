package net.backslasher.shamash.update

import java.time.Instant

/** The last known update status; [text] is what the Status page and the phone heartbeat show. */
sealed class UpdateState {
    abstract val text: String

    object Idle : UpdateState() { override val text = "idle" }
    data class Downloaded(val version: String) : UpdateState() { override val text get() = "downloaded $version" }
    data class Installed(val version: String, val atMs: Long) : UpdateState() {
        override val text get() = "installed $version at ${Instant.ofEpochMilli(atMs)}"
    }
    data class Failed(val why: String) : UpdateState() { override val text get() = "failed $why" }
}
