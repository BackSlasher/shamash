package net.backslasher.shamash

import android.Manifest
import android.app.AlarmManager
import android.app.PendingIntent
import android.content.Intent
import android.os.Process
import android.provider.Settings
import com.journeyapps.barcodescanner.ScanContract
import com.journeyapps.barcodescanner.ScanOptions
import net.backslasher.shamash.home.PairingUri
import net.backslasher.shamash.ui.MaintenanceActions
import net.backslasher.shamash.ui.MaintenanceMenu
import android.content.pm.PackageManager
import android.os.Bundle
import android.content.pm.ActivityInfo
import android.util.Log
import android.view.OrientationEventListener
import net.backslasher.shamash.kiosk.UpsideDown
import android.view.WindowManager
import androidx.activity.ComponentActivity
import androidx.activity.compose.BackHandler
import androidx.activity.compose.setContent
import androidx.activity.enableEdgeToEdge
import androidx.activity.result.contract.ActivityResultContracts
import androidx.activity.viewModels
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.setValue
import androidx.core.content.ContextCompat
import androidx.core.view.WindowInsetsCompat
import androidx.core.view.WindowInsetsControllerCompat
import java.io.File
import net.backslasher.shamash.kiosk.AdbKeeper
import net.backslasher.shamash.update.UpdateNoticeCleaner
import net.backslasher.shamash.kiosk.AdbWifiState
import net.backslasher.shamash.kiosk.DeviceInfo
import net.backslasher.shamash.kiosk.KioskPolicy
import net.backslasher.shamash.kiosk.ScreenKeeper
import net.backslasher.shamash.kiosk.WifiWatcher
import net.backslasher.shamash.config.ShamashConfig
import androidx.lifecycle.compose.collectAsStateWithLifecycle
import net.backslasher.shamash.audio.AndroidCues
import net.backslasher.shamash.core.ChargeState
import net.backslasher.shamash.core.ErrorKind
import net.backslasher.shamash.core.ScreenModel
import net.backslasher.shamash.core.ShamashState
import net.backslasher.shamash.ui.ShamashScreen
import net.backslasher.shamash.tts.PlaybackProgress

/** Set by "Leave kiosk" in the maintenance menu; survives activity recreation, cleared when the process dies. */
private var maintenanceUnlocked = false

class MainActivity : ComponentActivity() {
    private val viewModel: ShamashViewModel by viewModels()
    private var micGranted by mutableStateOf(false)
    private var maintenance by mutableStateOf(false)
    private var menuOpen by mutableStateOf(false)
    /** Debug-only SHOW broadcast preview; always null in release. */
    private var debugModel by mutableStateOf<ScreenModel?>(null)
    // Application context and create/destroy lifetime: the screen-off broadcast arrives after the
    // activity has already been stopped, so a start/stop-scoped receiver never sees it.
    private val screenKeeper by lazy { ScreenKeeper(applicationContext) }

    private val micPermission =
        registerForActivityResult(ActivityResultContracts.RequestPermission()) { micGranted = it }

    private val cameraPermission =
        registerForActivityResult(ActivityResultContracts.RequestPermission()) { granted ->
            if (granted) launchScan() else viewModel.setNotice("Camera permission denied. Enter the code by hand instead.")
        }

    private val scanner = registerForActivityResult(ScanContract()) { result ->
        val text = result.contents ?: return@registerForActivityResult // cancelled
        val req = PairingUri.parse(text)
        if (req == null) viewModel.setNotice("That QR code is not a Shamash pairing code.") else viewModel.pair(req)
    }

    private fun launchScan() {
        scanner.launch(
            ScanOptions()
                .setDesiredBarcodeFormats(ScanOptions.QR_CODE)
                .setPrompt("Scan the QR code shown on the PC")
                .setBeepEnabled(false) // no loud media
                .setOrientationLocked(false),
        )
    }

    private fun openSettings(action: String, fallback: String? = null) {
        try {
            startActivity(Intent(action))
        } catch (e: Exception) {
            if (fallback != null) openSettings(fallback) else viewModel.setNotice("Could not open that screen: ${e.message}")
        }
    }

    /** Relaunches the app from a fresh process (the alarm fires after this one is gone). */
    private fun restartApp() {
        val launch = packageManager.getLaunchIntentForPackage(packageName)?.addFlags(Intent.FLAG_ACTIVITY_NEW_TASK or Intent.FLAG_ACTIVITY_CLEAR_TASK)
        if (launch == null) {
            viewModel.setNotice("No launch intent found.")
            return
        }
        val pi = PendingIntent.getActivity(this, 0, launch, PendingIntent.FLAG_IMMUTABLE or PendingIntent.FLAG_CANCEL_CURRENT)
        getSystemService(AlarmManager::class.java).set(AlarmManager.RTC, System.currentTimeMillis() + 700, pi)
        finishAffinity()
        Process.killProcess(Process.myPid())
    }

    private val menuActions = object : MaintenanceActions {
        override val defaultHomeUrl: String get() = BuildConfig.HOME_URL_DEFAULT
        override val deviceOwner: Boolean get() = KioskPolicy.isDeviceOwner(this@MainActivity)
        override val lockTaskActive: Boolean get() = !maintenance && KioskPolicy.isInLockTask(this@MainActivity)
        override fun wifi() = openSettings(Settings.Panel.ACTION_INTERNET_CONNECTIVITY, Settings.ACTION_WIFI_SETTINGS)
        override fun scanQr() {
            if (ContextCompat.checkSelfPermission(this@MainActivity, Manifest.permission.CAMERA) == PackageManager.PERMISSION_GRANTED) {
                launchScan()
            } else {
                cameraPermission.launch(Manifest.permission.CAMERA)
            }
        }
        override fun pair(homeUrl: String, code: String) {
            val req = PairingUri.build(homeUrl, null, code)
            if (req == null) viewModel.setNotice("Enter the home server address (https://...) and the code.") else viewModel.pair(req)
        }
        override fun refreshPc() = viewModel.refreshPc()
        override fun statusRows() = viewModel.statusRows()
        override fun testSpeaker() = viewModel.testSpeaker()
        override fun checkUpdates() {
            if (KioskPolicy.isDeviceOwner(this@MainActivity)) {
                viewModel.updateNow()
                return
            }
            val i = packageManager.getLaunchIntentForPackage(KioskPolicy.OBTAINIUM_PACKAGE)
            if (i == null) {
                viewModel.setNotice("Obtainium is not installed on this phone.")
            } else {
                try { startActivity(i) } catch (e: Exception) { viewModel.setNotice("Could not start Obtainium: ${e.message}") }
            }
        }
        override fun androidSettings() = openSettings(Settings.ACTION_SETTINGS)
        override fun adbState(): String = when (val s = AdbKeeper.state(this@MainActivity)) {
            AdbWifiState.NOT_PERMITTED -> "${s.text}. Over adb once: ${AdbKeeper.GRANT_COMMAND}"
            else -> s.text
        }
        override fun adbUsbState(): String = if (AdbKeeper.usbDebugging(this@MainActivity)) "on" else "off"
        override fun adbTurnOn() {
            val ok = AdbKeeper.ensureOn(this@MainActivity)
            // Android may revert it a moment later (no Wi-Fi network); say what is true after that.
            window.decorView.postDelayed({
                if (AdbKeeper.state(this@MainActivity) == AdbWifiState.OFF) {
                    viewModel.setNotice("Android turned it off again. It stays off while Wi-Fi is not connected.")
                }
            }, AdbKeeper.RECHECK_MS + 500)
            viewModel.setNotice(
                when {
                    ok -> "Wireless debugging is on."
                    AdbKeeper.state(this@MainActivity) == AdbWifiState.NOT_PERMITTED -> "Not permitted: run the pm grant command over adb first."
                    else -> "Could not turn it on. Android keeps it off while Wi-Fi is not connected."
                },
            )
        }
        override fun adbOpenPairingPage() {
            val used = AdbKeeper.openPairingPage(this@MainActivity)
            viewModel.setNotice(
                when (used) {
                    null -> "Could not open any settings screen."
                    "Settings\$WirelessDebuggingActivity" -> "Opened the Wireless debugging page."
                    else -> "Opened Android settings ($used). Scroll to Wireless debugging, tap it, then \"Pair device with pairing code\"."
                },
            )
        }
        override fun unpair() = viewModel.unpair()
        override fun leaveKiosk() {
            maintenanceUnlocked = true
            maintenance = true
            try { stopLockTask() } catch (_: Exception) { }
            viewModel.setNotice("Kiosk left. It stays off until the app restarts.")
        }
        override fun releaseDeviceOwner() {
            try { stopLockTask() } catch (_: Exception) { }
            val ok = KioskPolicy.release(this@MainActivity)
            viewModel.setNotice(if (ok) "Released; restarting." else "Release failed; see the log (kiosk: ...).")
            // Not restartApp(): its alarm-started launch is a background start, which only a device owner may
            // do, and the owner flag is gone by now. This activity is in front, so start the fresh one directly.
            if (ok) {
                startActivity(Intent(this@MainActivity, MainActivity::class.java).addFlags(Intent.FLAG_ACTIVITY_NEW_TASK or Intent.FLAG_ACTIVITY_CLEAR_TASK))
                finish()
            }
        }
        override fun restartApp() = this@MainActivity.restartApp()
        override fun close() { menuOpen = false; viewModel.setNotice(null) }
    }

    /** Sets the media stream to `ShamashConfig.mediaVolume` (fraction of max); the volume keys then adjust that stream. */
    private fun applyMediaVolume() {
        val fraction = ShamashConfig.DEFAULT.mediaVolume ?: return
        volumeControlStream = android.media.AudioManager.STREAM_MUSIC
        val am = getSystemService(android.media.AudioManager::class.java) ?: return
        val stream = android.media.AudioManager.STREAM_MUSIC
        val max = am.getStreamMaxVolume(stream)
        val target = (max * fraction).toInt().coerceIn(0, max)
        val current = am.getStreamVolume(stream)
        if (current == target) return
        try {
            am.setStreamVolume(stream, target, 0)
            Log.i("Shamash", "volume: media $current -> $target of $max")
        } catch (e: Exception) {
            Log.w("Shamash", "volume: could not set media volume: ${e.message}")
        }
    }

    private val wifiWatcher by lazy { WifiWatcher(applicationContext) }

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        KioskPolicy.applyIfDeviceOwner(this) // before the permission check: it pre-grants the microphone
        AdbKeeper.ensureOn(this) // needs only WRITE_SECURE_SETTINGS, not device owner; never throws
        UpdateNoticeCleaner.logAccess(this) // the "updated by your device owner" cleanup needs a one-time adb grant
        wifiWatcher.start() // and again whenever Wi-Fi connects: at boot Android reverts the setting until then
        setShowWhenLocked(true)
        setTurnScreenOn(true)
        screenKeeper.start()
        enableEdgeToEdge()
        window.addFlags(WindowManager.LayoutParams.FLAG_KEEP_SCREEN_ON)
        // Immersive sticky, so an ordinary install looks the same as lock task mode.
        WindowInsetsControllerCompat(window, window.decorView).apply {
            systemBarsBehavior = WindowInsetsControllerCompat.BEHAVIOR_SHOW_TRANSIENT_BARS_BY_SWIPE
            hide(WindowInsetsCompat.Type.systemBars())
        }
        DeviceInfo.probeOnce(this, File(getExternalFilesDir(null) ?: filesDir, "recordings"))

        micGranted = hasMic()
        if (!micGranted) micPermission.launch(Manifest.permission.RECORD_AUDIO)

        val controller = viewModel.controller
        DebugHooks.speak = controller::speak
        DebugHooks.maintenance = { viewModel.setNotice(null); menuOpen = true }
        DebugHooks.textTurn = controller::startTextTurn
        DebugHooks.update = viewModel::updateNowLogged
        DebugHooks.show = { state, transcript, reply ->
            PlaybackProgress.clear()
            debugModel = ScreenModel(
                runCatching { ShamashState.valueOf(state) }.getOrDefault(ShamashState.IDLE),
                transcript, isFinal = true, reply = reply,
            )
        }
        val cues = AndroidCues(this)
        maintenance = maintenanceUnlocked
        setContent {
            BackHandler { } // absorb the back gesture
            val model by controller.model.collectAsStateWithLifecycle()
            val levelState = controller.level.collectAsStateWithLifecycle()
            val shown = if (debugModel != null) {
                debugModel!!
            } else if (micGranted) {
                model
            } else {
                ScreenModel(
                    ShamashState.ERROR, "", false,
                    "Microphone permission denied. Tap to ask again.", ErrorKind.MICROPHONE,
                )
            }
            val charge by viewModel.charge.collectAsStateWithLifecycle()
            val pairing by viewModel.pairing.collectAsStateWithLifecycle()
            val unpaired = pairing == null && viewModel.unpaired()
            if (menuOpen) {
                val notice by viewModel.notice.collectAsStateWithLifecycle()
                val busy by viewModel.busy.collectAsStateWithLifecycle()
                MaintenanceMenu(menuActions, notice, busy, pairing?.homeUrl)
            } else {
                ShamashScreen(
                    model = shown,
                    notCharging = charge as? ChargeState.NotCharging,
                    chargingNotWell = charge as? ChargeState.ChargingNotWell,
                    unpaired = unpaired,
                    onTap = {
                        if (debugModel != null) debugModel = null
                        else if (unpaired) {
                            // not paired: the button does nothing
                        } else if (micGranted) controller.onTap() else micPermission.launch(Manifest.permission.RECORD_AUDIO)
                    },
                    onPressDown = { if (micGranted && !unpaired) controller.onPressDown() },
                    onPressUp = { if (micGranted && !unpaired) controller.onPressUp() },
                    level = { levelState.value },
                    maintenance = maintenance,
                    onMaintenanceUnlock = {
                        // Three fingers for five seconds: the owner's menu (never reachable by an ordinary tap).
                        viewModel.setNotice(null)
                        menuOpen = true
                        cues.stop() // best-effort haptic and tone
                    },
                )
            }
        }
    }

    override fun onDestroy() {
        DebugHooks.speak = null
        DebugHooks.maintenance = null
        DebugHooks.textTurn = null
        DebugHooks.update = null
        DebugHooks.show = null
        screenKeeper.stop()
        wifiWatcher.stop()
        super.onDestroy()
    }

    private var reversePortrait = false

    // sensorPortrait never reaches 180 degrees on most devices, so follow gravity ourselves.
    private val orientationListener by lazy {
        object : OrientationEventListener(this) {
            override fun onOrientationChanged(angle: Int) {
                val next = UpsideDown.next(reversePortrait, angle)
                if (next == reversePortrait) return
                reversePortrait = next
                requestedOrientation = if (next) ActivityInfo.SCREEN_ORIENTATION_REVERSE_PORTRAIT
                else ActivityInfo.SCREEN_ORIENTATION_PORTRAIT
            }
        }
    }

    override fun onPause() {
        orientationListener.disable()
        super.onPause()
    }

    override fun onResume() {
        super.onResume()
        if (orientationListener.canDetectOrientation()) orientationListener.enable()
        micGranted = hasMic()
        applyMediaVolume()
        if (ShamashConfig.DEFAULT.lockTask && !maintenanceUnlocked) KioskPolicy.enterLockTaskIfPossible(this)
    }

    private fun hasMic() =
        ContextCompat.checkSelfPermission(this, Manifest.permission.RECORD_AUDIO) == PackageManager.PERMISSION_GRANTED
}
