package net.backslasher.shamash

/** Process-wide handles the debug-only broadcast receivers use to reach the live controller. */
object DebugHooks {
    /** Set by MainActivity while it exists; call on the main thread. */
    @Volatile var speak: ((String) -> Unit)? = null

    /** Opens the maintenance menu as the three-finger hold does; call on the main thread. */
    @Volatile var maintenance: (() -> Unit)? = null

    /** Starts a link turn with this transcript instead of recording (needs allowTextTurns on the PC); call on the main thread. */
    @Volatile var textTurn: ((String) -> Unit)? = null

    /** Shows a fixed screen model (state name, transcript, reply) until the next tap; call on the main thread. */
    @Volatile var show: ((String, String, String) -> Unit)? = null

    /** Runs the maintenance menu's "Update now" and logs the result; call on the main thread. */
    @Volatile var update: (() -> Unit)? = null
}
