package net.backslasher.shamash.core

import android.content.BroadcastReceiver
import android.content.Context
import android.content.Intent
import android.content.IntentFilter
import android.os.BatteryManager
import android.util.Log
import androidx.core.content.ContextCompat
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.delay
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asStateFlow
import kotlinx.coroutines.launch

private const val TAG = "Shamash"
private const val TICK_MS = 15_000L

/**
 * Android side of [ChargingWatchdog]: reads ACTION_BATTERY_CHANGED (sticky, so the first read is
 * immediate), ticks the watchdog, publishes [charge] and the latest [reading], and calls [onWarn]
 * once per outage. Lives in the ViewModel (application context), so it keeps watching whichever screen is up.
 */
class BatteryMonitor(
    private val context: Context,
    scope: CoroutineScope,
    private val onWarn: () -> Unit,
    /** Called once each time the phone enters "plugged but draining". */
    private val onPoorCharge: () -> Unit = {},
    private val watchdog: ChargingWatchdog = ChargingWatchdog(SystemClock),
) {
    private val _charge = MutableStateFlow<ChargeState>(ChargeState.Ok)
    val charge: StateFlow<ChargeState> = _charge.asStateFlow()

    private val prefs = context.getSharedPreferences("shamash_battery", Context.MODE_PRIVATE)
    private val detector = ChargeQualityDetector(
        prefs.getInt(KEY_SIGN, 0).takeIf { it != 0 },
    ) { sign -> prefs.edit().putInt(KEY_SIGN, sign).apply(); Log.i(TAG, "charging: learned discharge sign $sign") }
    private val batteryManager = context.getSystemService(Context.BATTERY_SERVICE) as? BatteryManager

    @Volatile private var base: BatteryReading? = null
    @Volatile private var plugged = false
    @Volatile private var currentAvg: Int? = null
    @Volatile private var poor = false

    /** Latest level/plug state plus the current-based quality (see [ChargeQualityDetector]). */
    val reading: BatteryReading?
        get() = base?.copy(notWell = poor && base!!.charging, currentAvg = currentAvg, dischargeSign = detector.dischargeSign)

    private val receiver = object : BroadcastReceiver() {
        override fun onReceive(c: Context, intent: Intent) = handle(intent)
    }

    init {
        val sticky = ContextCompat.registerReceiver(
            context, receiver, IntentFilter(Intent.ACTION_BATTERY_CHANGED), ContextCompat.RECEIVER_NOT_EXPORTED,
        )
        if (sticky != null) handle(sticky)
        scope.launch {
            while (true) {
                delay(TICK_MS)
                publish(watchdog.tick())
            }
        }
        scope.launch { sampleCurrent() }
    }

    private fun handle(intent: Intent) {
        val level = intent.getIntExtra(BatteryManager.EXTRA_LEVEL, -1)
        val scale = intent.getIntExtra(BatteryManager.EXTRA_SCALE, 100)
        if (level < 0 || scale <= 0) return
        val pct = (level * 100 / scale).coerceIn(0, 100)
        val status = intent.getIntExtra(BatteryManager.EXTRA_STATUS, -1)
        val r = BatteryReading(pct, intent.getIntExtra(BatteryManager.EXTRA_PLUGGED, 0) != 0, full = status == BatteryManager.BATTERY_STATUS_FULL || pct >= 100)
        base = r
        plugged = r.charging
        if (!plugged || r.full) { poor = false; poorSpoken = false }
        publish(watchdog.onBattery(r))
    }

    private var poorSpoken = false

    private fun publish(result: ChargingWatchdog.Result) {
        val r = base
        val state: ChargeState = if (poor && r != null && r.charging) ChargeState.ChargingNotWell(r.level) else result.state
        if (_charge.value != state) Log.i(TAG, "charging: $state")
        _charge.value = state
        if (result.speak) onWarn()
        if (state is ChargeState.ChargingNotWell && !poorSpoken) { poorSpoken = true; onPoorCharge() }
        if (state !is ChargeState.ChargingNotWell) poorSpoken = false
    }

    /** Reads the battery current every second and feeds the detector one 5 s average at a time. */
    private suspend fun sampleCurrent() {
        val bm = batteryManager ?: return
        var sum = 0L
        var n = 0
        var bad = 0
        var warned = false
        while (true) {
            delay(1_000)
            val v = try { bm.getIntProperty(BatteryManager.BATTERY_PROPERTY_CURRENT_NOW) } catch (_: Exception) { Int.MIN_VALUE }
            if (v == Int.MIN_VALUE) bad++ else { sum += v; n++ }
            if (n + bad < ChargeQualityDetector.WINDOW_SECONDS) continue
            val avg = if (n > 0) (sum / n).toInt() else null
            if (avg == null && !warned && ++unsupportedWindows >= 3) {
                warned = true
                Log.i(TAG, "charging: battery current not supported, charge-quality check inert")
            }
            sum = 0; n = 0; bad = 0
            currentAvg = avg
            val r = base ?: continue
            val was = poor
            poor = detector.onWindow(avg, r.charging, r.level, r.full)
            if (poor != was) publish(watchdog.state.let { ChargingWatchdog.Result(it, false) })
        }
    }

    private var unsupportedWindows = 0

    private companion object {
        const val KEY_SIGN = "dischargeSign"
    }
}
