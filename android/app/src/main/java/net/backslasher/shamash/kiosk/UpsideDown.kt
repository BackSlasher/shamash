package net.backslasher.shamash.kiosk

/** Portrait that follows gravity between upright and upside down only (never landscape). */
object UpsideDown {
    /**
     * Next choice for an OrientationEventListener angle (0..359, or -1 = unknown).
     * Switches to reverse within 150..210, back to upright within 330..30; anything else keeps [reverse].
     */
    fun next(reverse: Boolean, angle: Int): Boolean = when {
        angle < 0 || angle > 359 -> reverse
        angle in 150..210 -> true
        angle >= 330 || angle <= 30 -> false
        else -> reverse
    }
}
