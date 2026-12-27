package net.backslasher.shamash.core

/**
 * Pure state machine for "plugged in but the battery is still draining" (a phone sitting slightly off
 * its Qi coil: Android says charging, the coil delivers less than the screen uses). Fed one
 * [onWindow] call per [WINDOW_SECONDS]-second average of BATTERY_PROPERTY_CURRENT_NOW.
 *
 * - Enter [poor]: plugged, not full (status FULL or level >= [FULL_LEVEL]) and [ENTER_WINDOWS] consecutive
 *   windows (60 s) of net current OUT of the battery beyond the dead-band.
 * - Exit: unplugged or full (at once), or [EXIT_WINDOWS] consecutive windows (60 s) with net current not
 *   out (zero or in; slight outflow inside the dead-band counts as fine) AND at least [MIN_DWELL_WINDOWS]
 *   (2 min) spent in the state. After any exit the entry run starts from zero again.
 * - Never entered before the discharge sign is known.
 * - A null average (property unsupported) is ignored: the state is never entered.
 *
 * Sign: Android documents positive = into the battery, some devices invert it. While unplugged the battery
 * can only drain, so [SIGN_WINDOWS] consecutive unplugged windows with the same sign beyond the dead-band
 * teach the device's discharge sign ([dischargeSign], reported through [onSignLearned] for persistence).
 * Second path, while plugged: a consistent nonzero sign over [SIGN_WINDOWS] windows during which the level rose
 * by at least one point means "into the battery", so the discharge sign is its opposite. The first learned value
 * wins and never flips. Until a sign is learned the state is never entered (no guessing from the documented
 * convention: a wrong guess would raise false alarms on healthy charging).
 *
 * Dead-band: units differ (µA on most devices, mA on some). Once any |value| >= [MICRO_THRESHOLD] is seen the
 * device is taken to report µA (a mA device cannot read 20 A) and the dead-band is 50 mA = 50 000; otherwise
 * it is 50.
 */
class ChargeQualityDetector(
    initialDischargeSign: Int? = null,
    private val onSignLearned: (Int) -> Unit = {},
) {
    var dischargeSign: Int? = initialDischargeSign?.takeIf { it == 1 || it == -1 }
        private set
    var poor = false
        private set

    private var micro = false
    private var outRun = 0
    private var okRun = 0
    private var dwell = 0
    private var signRun = 0
    private var signRunSign = 0

    fun deadBand(): Int = if (micro) 50_000 else 50

    /** Feeds one window; returns whether the state is now [poor]. */
    fun onWindow(avg: Int?, plugged: Boolean, level: Int, full: Boolean): Boolean {
        if (avg == null) return poor
        if (Math.abs(avg.toLong()) >= MICRO_THRESHOLD) micro = true
        val sign = when {
            Math.abs(avg.toLong()) <= deadBand() -> 0
            avg > 0 -> 1
            else -> -1
        }
        if (!plugged) {
            learn(sign)
            reset()
            return false
        }
        learnFromLevel(sign, level)
        if (full || level >= FULL_LEVEL) {
            reset()
            return false
        }
        val ds = dischargeSign
        val out = ds != null && sign != 0 && sign == ds
        if (out) { outRun++; okRun = 0 } else { okRun++; outRun = 0 }
        if (!poor) {
            if (outRun >= ENTER_WINDOWS) { poor = true; dwell = 0; okRun = 0 }
        } else {
            dwell++
            if (okRun >= EXIT_WINDOWS && dwell >= MIN_DWELL_WINDOWS) { poor = false; outRun = 0; okRun = 0 }
        }
        return poor
    }

    private var plugSign = 0
    private var plugRun = 0
    private var plugStartLevel = 0

    /** Plugged calibration: a consistent sign over >= SIGN_WINDOWS windows while the level rose by >= 1 point is "into the battery". */
    private fun learnFromLevel(sign: Int, level: Int) {
        if (sign == 0) { plugSign = 0; plugRun = 0; return }
        if (sign != plugSign) { plugSign = sign; plugRun = 1; plugStartLevel = level; return }
        plugRun++
        if (plugRun >= SIGN_WINDOWS && level >= plugStartLevel + 1) setSign(-sign)
    }

    private fun setSign(sign: Int) {
        if (dischargeSign != null) return  // the first learned value wins; it never flips
        dischargeSign = sign
        onSignLearned(sign)
    }

    private fun reset() { poor = false; outRun = 0; okRun = 0; dwell = 0 }

    private fun learn(sign: Int) {
        if (sign == 0) { signRun = 0; return }
        if (sign == signRunSign) signRun++ else { signRunSign = sign; signRun = 1 }
        if (signRun >= SIGN_WINDOWS) setSign(sign)
    }

    companion object {
        const val WINDOW_SECONDS = 5
        const val ENTER_WINDOWS = 12
        const val EXIT_WINDOWS = 12
        const val MIN_DWELL_WINDOWS = 24
        const val SIGN_WINDOWS = 6
        const val FULL_LEVEL = 99
        const val MICRO_THRESHOLD = 20_000L
    }
}
