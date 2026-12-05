package net.backslasher.shamash.kiosk

import android.app.Activity
import android.content.ComponentName
import android.content.Context
import android.content.Intent
import android.content.pm.PackageManager
import android.provider.Settings
import android.os.Handler
import android.os.Looper
import android.util.Log

/** Wireless debugging as the app sees it. */
enum class AdbWifiState(val text: String) {
    ON("on"),
    OFF("off"),
    NOT_PERMITTED("not permitted"),
}

/** What [AdbKeeper.ensureOn] should do, given the permission and the current setting. */
enum class AdbAction { WRITE, ALREADY_ON, NOT_PERMITTED }

/** Why [AdbKeeper.ensureOn] runs: the app starting, or Wi-Fi having just connected. */
enum class AdbEvent { START, WIFI_CONNECTED }

/**
 * Keeps wireless debugging on after every reboot, so a later visit can `adb connect` without touching the phone's
 * settings. Needs `WRITE_SECURE_SETTINGS`, which only `adb shell pm grant` can give; independent of device owner.
 * Only re-asserts the setting; it never turns adb on for a phone whose owner never enabled it (ADB_ENABLED is the
 * kiosk policy's job).
 */
object AdbKeeper {
    private const val TAG = "Shamash"
    const val PERMISSION = "android.permission.WRITE_SECURE_SETTINGS"
    /** `Settings.Global.ADB_WIFI_ENABLED` is hidden API. */
    const val KEY_WIFI = "adb_wifi_enabled"
    const val GRANT_COMMAND = "adb shell pm grant net.backslasher.shamash $PERMISSION"

    /** Tried in this order by [openPairingPage]. */
    private val PAIRING_PAGES = listOf(
        "Settings\$WirelessDebuggingActivity" to Intent().setComponent(
            ComponentName("com.android.settings", "com.android.settings.Settings\$WirelessDebuggingActivity"),
        ),
        "ACTION_APPLICATION_DEVELOPMENT_SETTINGS" to Intent(Settings.ACTION_APPLICATION_DEVELOPMENT_SETTINGS),
        "ACTION_SETTINGS" to Intent(Settings.ACTION_SETTINGS),
    )

    /** Where the setting is read and written; replaced in tests. */
    interface Store {
        fun permitted(): Boolean
        fun getInt(key: String): Int
        fun putInt(key: String, value: Int): Boolean
    }

    private class ContextStore(private val context: Context) : Store {
        override fun permitted() = context.checkSelfPermission(PERMISSION) == PackageManager.PERMISSION_GRANTED
        override fun getInt(key: String) = Settings.Global.getInt(context.contentResolver, key, 0)
        override fun putInt(key: String, value: Int) = Settings.Global.putInt(context.contentResolver, key, value)
    }

    fun decide(permitted: Boolean, wifiValue: Int): AdbAction = when {
        !permitted -> AdbAction.NOT_PERMITTED
        wifiValue != 0 -> AdbAction.ALREADY_ON
        else -> AdbAction.WRITE
    }

    /** Whether one event leads to a write: only when permitted and the setting is off; never a retry loop. */
    fun shouldWrite(permitted: Boolean, wifiValue: Int, @Suppress("UNUSED_PARAMETER") event: AdbEvent): Boolean =
        decide(permitted, wifiValue) == AdbAction.WRITE

    fun mapState(permitted: Boolean, wifiValue: Int): AdbWifiState = when {
        wifiValue != 0 -> AdbWifiState.ON
        !permitted -> AdbWifiState.NOT_PERMITTED
        else -> AdbWifiState.OFF
    }

    fun state(context: Context): AdbWifiState = state(ContextStore(context))

    fun state(store: Store): AdbWifiState =
        mapState(store.permitted(), runCatching { store.getInt(KEY_WIFI) }.getOrDefault(0))

    /** USB debugging (`adb_enabled`) as a bare on/off for the menu. */
    fun usbDebugging(context: Context): Boolean =
        runCatching { Settings.Global.getInt(context.contentResolver, Settings.Global.ADB_ENABLED, 0) != 0 }.getOrDefault(false)

    private var loggedNotGranted = false

    /** True when wireless debugging is on afterwards. Never throws. */
    fun ensureOn(context: Context, reason: String? = null): Boolean {
        val store = ContextStore(context)
        val wasOff = runCatching { store.permitted() && store.getInt(KEY_WIFI) == 0 }.getOrDefault(false)
        val ok = ensureOn(store, reason, ::log)
        // Android reverts the setting a moment later when no Wi-Fi network is connected; the immediate
        // re-read above cannot see that, so look again.
        if (wasOff && ok) {
            Handler(Looper.getMainLooper()).postDelayed({
                if (state(store) == AdbWifiState.ON) log("adb: wireless debugging still on after $RECHECK_MS ms", false)
                else log("adb: Android turned wireless debugging off again (Wi-Fi not connected?)", true)
            }, RECHECK_MS)
        }
        return ok
    }

    const val RECHECK_MS = 1500L

    fun ensureOn(store: Store, reason: String? = null, log: (String, Boolean) -> Unit): Boolean {
        val why = if (reason == null) "" else " ($reason)"
        return try {
            when (decide(store.permitted(), store.getInt(KEY_WIFI))) {
                AdbAction.NOT_PERMITTED -> {
                    if (!loggedNotGranted) {
                        loggedNotGranted = true
                        log("adb: WRITE_SECURE_SETTINGS not granted; run pm grant over adb", true)
                    }
                    false
                }
                AdbAction.ALREADY_ON -> {
                    log("adb: wireless debugging already on", false)
                    true
                }
                AdbAction.WRITE -> {
                    val wrote = store.putInt(KEY_WIFI, 1)
                    val now = store.getInt(KEY_WIFI) != 0
                    when {
                        now -> log("adb: wireless debugging turned on$why", false)
                        wrote -> log("adb: wrote adb_wifi_enabled=1 but it reads 0 again (Wi-Fi not connected?)", true)
                        else -> log("adb: could not write adb_wifi_enabled", true)
                    }
                    now
                }
            }
        } catch (e: SecurityException) {
            log("adb: ${e.message}", true)
            false
        } catch (e: Exception) {
            log("adb: ${e.javaClass.simpleName}: ${e.message}", true)
            false
        }
    }

    private fun log(line: String, warn: Boolean) {
        if (warn) Log.w(TAG, line) else Log.i(TAG, line)
    }

    /** Starts Android's own Wireless debugging page (the only place showing the port and pairing code). Returns what worked, or null. */
    fun openPairingPage(activity: Activity): String? {
        for ((name, intent) in PAIRING_PAGES) {
            try {
                activity.startActivity(Intent(intent))
                Log.i(TAG, "adb: pairing page opened via $name")
                return name
            } catch (e: Exception) {
                Log.i(TAG, "adb: $name did not open: ${e.message}")
            }
        }
        return null
    }
}
