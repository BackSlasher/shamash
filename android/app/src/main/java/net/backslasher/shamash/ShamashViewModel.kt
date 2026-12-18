package net.backslasher.shamash

import android.app.Application
import android.util.Log
import androidx.lifecycle.AndroidViewModel
import androidx.lifecycle.viewModelScope
import java.io.File
import net.backslasher.shamash.audio.AndroidCues
import net.backslasher.shamash.audio.NotChargingWarning
import net.backslasher.shamash.core.BatteryMonitor
import net.backslasher.shamash.audio.AudioRecordCapture
import net.backslasher.shamash.config.ShamashConfig
import net.backslasher.shamash.core.SessionController
import net.backslasher.shamash.link.LinkTranscriber
import net.backslasher.shamash.storage.FileSessionStore
import net.backslasher.shamash.transcribe.ElevenLabsTranscriber
import net.backslasher.shamash.transcribe.FakeTranscriber
import net.backslasher.shamash.tts.ElevenLabsSpeaker
import net.backslasher.shamash.tts.FakeSpeaker
import android.os.Build
import java.util.concurrent.TimeUnit
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asStateFlow
import kotlinx.coroutines.launch
import net.backslasher.shamash.home.AndroidKeyStoreSigner
import net.backslasher.shamash.home.HomeClient
import net.backslasher.shamash.home.HomeSync
import net.backslasher.shamash.home.Pairing
import net.backslasher.shamash.home.PairingRequest
import net.backslasher.shamash.home.PairingStore
import net.backslasher.shamash.home.PcLinkStatus
import net.backslasher.shamash.home.SampleQueue
import net.backslasher.shamash.home.ScreenStatus
import net.backslasher.shamash.home.StatusInputs
import net.backslasher.shamash.home.StatusSampler
import net.backslasher.shamash.home.StatusReport
import net.backslasher.shamash.home.WifiName
import net.backslasher.shamash.kiosk.AdbKeeper
import net.backslasher.shamash.kiosk.KioskPolicy
import net.backslasher.shamash.link.LinkMode
import net.backslasher.shamash.link.NotifyChannel
import net.backslasher.shamash.link.SinkNotifyPlayer
import net.backslasher.shamash.core.ShamashState
import net.backslasher.shamash.update.ApkInspector
import net.backslasher.shamash.update.ReleaseFeed
import net.backslasher.shamash.update.UpdateClient
import net.backslasher.shamash.update.UpdateDeps
import net.backslasher.shamash.update.UpdateInstaller
import net.backslasher.shamash.update.UpdateManager
import net.backslasher.shamash.update.UpdateStore
import okhttp3.OkHttpClient

/** Holds the controller so rotation or recreation does not kill a session. Hand-built dependency graph. */
class ShamashViewModel(app: Application) : AndroidViewModel(app) {
    val config = ShamashConfig.DEFAULT

    private val warning = NotChargingWarning(app)
    private val battery = BatteryMonitor(app, viewModelScope, onWarn = warning::play)

    /** Not charging for longer than the grace period; the screen shows the banner while it is not Ok. */
    val charge = battery.charge

    private val store = PairingStore(File(app.filesDir, "pairing.json"))
    private val homeClient = HomeClient(
        http = OkHttpClient.Builder()
            .connectTimeout(10, TimeUnit.SECONDS).readTimeout(15, TimeUnit.SECONDS).callTimeout(25, TimeUnit.SECONDS)
            .build(),
        signer = AndroidKeyStoreSigner(),
        store = store,
        deviceName = Build.MODEL ?: "phone",
        appVersion = BuildConfig.VERSION_NAME,
    )
    @Volatile private var screenSinceMs = System.currentTimeMillis()
    private val sampleQueue = SampleQueue(File(app.filesDir, "samples.jsonl"))
    private val startedAtNanos = System.nanoTime()
    private val sync = HomeSync(
        scope = viewModelScope,
        client = homeClient,
        store = store,
        appVersion = BuildConfig.VERSION_NAME,
        battery = { battery.reading },
        uptimeSeconds = { (System.nanoTime() - startedAtNanos) / 1_000_000_000L },
        update = { updateManager.state.value.text },
        samples = sampleQueue,
    )

    /** The pairing, null while unpaired. */
    val pairing: StateFlow<Pairing?> = store.state

    /** Resolved at every press: debug override > paired record > standalone build > unpaired. */
    fun mode(): LinkMode = LinkMode.resolve(
        debugUrl = BuildConfig.PC_LINK_URL, debugToken = BuildConfig.PC_LINK_TOKEN, debugPin = BuildConfig.PC_LINK_PIN,
        debugBuild = BuildConfig.DEBUG, pairing = store.current, standaloneBuild = BuildConfig.STANDALONE,
    )

    /** True while a press would do nothing because there is no PC: the screen shows the "not connected" notice. */
    fun unpaired(): Boolean = mode() is LinkMode.Unpaired

    private val standaloneNow = mode() is LinkMode.Standalone

    private val link: LinkTranscriber? = if (standaloneNow) null else LinkTranscriber(
        endpoint = {
            when (val m = mode()) {
                is LinkMode.Override -> m.endpoint
                is LinkMode.Paired -> m.endpoint
                else -> null
            }
        },
        client = OkHttpClient(),
        config = config,
        battery = { battery.reading },
        onLinkFailure = sync::onLinkFailure,
    )

    init {
        Log.i("Shamash", "link: mode=${mode()::class.java.simpleName}")
    }

    /** The idle socket on which the PC pushes finished background jobs; null in a standalone build. */
    private val notifyChannel: NotifyChannel? = if (link == null) null else NotifyChannel(
        scope = viewModelScope,
        endpoint = {
            when (val m = mode()) {
                is LinkMode.Override -> m.endpoint
                is LinkMode.Paired -> m.endpoint
                else -> null
            }
        },
        client = OkHttpClient(),
        // OkHttp thread -> main thread, where the controller lives.
        onNotify = { n -> viewModelScope.launch { controller.onNotify(n) } },
    )

    // ---- maintenance menu actions; results show inline through [notice] ----

    private val _notice = MutableStateFlow<String?>(null)
    val notice: StateFlow<String?> = _notice.asStateFlow()
    private val _busy = MutableStateFlow(false)
    val busy: StateFlow<Boolean> = _busy.asStateFlow()

    fun setNotice(text: String?) { _notice.value = text }

    private fun launchAction(block: suspend () -> String) {
        if (_busy.value) return
        _busy.value = true
        _notice.value = null
        viewModelScope.launch {
            _notice.value = try {
                block()
            } catch (e: kotlinx.coroutines.CancellationException) {
                throw e
            } catch (e: Exception) {
                e.message ?: e::class.java.simpleName
            } finally {
                _busy.value = false
            }
        }
    }

    fun refreshPc() = launchAction {
        sync.refreshNow().fold(
            onSuccess = {
                val l = it.pairing.link
                if (!it.linkReported) "The PC has not reported an address yet. Is the PC service running?"
                else "OK: ${it.pairing.pcName}, ${l?.addresses?.joinToString(", ")} port ${l?.port}"
            },
            onFailure = { throw it },
        )
    }

    /** From the QR code or the manual form. */
    fun pair(req: PairingRequest) = launchAction {
        val p = homeClient.register(req.homeUrl, req.code)
        if (req.pcClientId != null && req.pcClientId != p.pcClientId) Log.w("Shamash", "pairing: QR named ${req.pcClientId}, server bound ${p.pcClientId}")
        val r = sync.refreshNow()
        "Paired with ${p.pcName.ifBlank { p.pcClientId }}." + (r.exceptionOrNull()?.let { " Address not fetched yet: ${it.message}" } ?: "")
    }

    fun unpair() {
        store.clear()
        _notice.value = "Unpaired. This phone no longer knows any PC."
    }

    fun testSpeaker() = warning.play()

    fun statusRows(): List<Pair<String, String>> {
        val ctx = getApplication<Application>()
        return StatusReport.rows(
            StatusInputs(
                appVersion = BuildConfig.VERSION_NAME,
                pairing = store.current,
                battery = battery.reading,
                deviceOwner = KioskPolicy.isDeviceOwner(ctx),
                lockTaskActive = KioskPolicy.isInLockTask(ctx),
                lockTaskConfigured = config.lockTask,
                wifiSsid = WifiName.read(ctx),
                nowMs = System.currentTimeMillis(),
                update = updateManager.state.value.text,
                adbWifi = AdbKeeper.state(ctx).text,
            ),
        )
    }

    val controller = SessionController(
        scope = viewModelScope,
        config = config,
        capture = AudioRecordCapture(config.sampleRate),
        transcriber = if (link != null) {
            link
        } else if (config.useFakeTranscriber) {
            FakeTranscriber()
        } else {
            ElevenLabsTranscriber(BuildConfig.ELEVENLABS_KEY, config, OkHttpClient())
        },
        store = FileSessionStore(File(app.getExternalFilesDir(null) ?: app.filesDir, "recordings")),
        cues = AndroidCues(app),
        replyProvider = link,
        notifyPlayer = if (link != null) SinkNotifyPlayer() else null,
        notifyAck = { id -> notifyChannel?.ack(id) },
        speaker = if (config.useFakeTranscriber) {
            FakeSpeaker()
        } else {
            ElevenLabsSpeaker(BuildConfig.ELEVENLABS_KEY, config, OkHttpClient())
        },
    )

    /** Self-update under device owner (see README "Self-update under device owner"). */
    val updateManager: UpdateManager = run {
        val ctx: android.content.Context = app
        val client = UpdateClient(
            dir = File(app.cacheDir, "updates"),
            feedUrl = ReleaseFeed.feedUrl(BuildConfig.UPDATE_FEED_URL, BuildConfig.DEBUG),
            userAgent = "shamash-phone/${BuildConfig.VERSION_NAME}",
            debugBuild = BuildConfig.DEBUG,
        )
        val installer = UpdateInstaller(ctx)
        val own = ApkInspector.own(ctx)
        UpdateManager(
            scope = viewModelScope,
            deps = UpdateDeps(
                runningVersion = BuildConfig.VERSION_NAME,
                runningCode = own.versionCode,
                isDeviceOwner = { KioskPolicy.isDeviceOwner(ctx) },
                // Error counts as idle: it is a screen waiting for a tap, nothing is recording, working or speaking.
                sessionIdle = { controller.model.value.state.let { it == ShamashState.IDLE || it == ShamashState.ERROR } },
                fetchLatest = client::fetchLatest,
                download = client::download,
                inspect = { ApkInspector.inspect(ctx, it) },
                own = { ApkInspector.own(ctx) },
                install = installer::install,
                nowMs = System::currentTimeMillis,
                memory = UpdateStore(ctx),
            ),
        )
    }

    // Started last: the heartbeat reads the update state, and the idle check reads the controller.
    init {
        updateManager.start()
        sync.start()
        notifyChannel?.start()
        viewModelScope.launch {
            var last: ShamashState? = null
            controller.model.collect { m ->
                if (m.state != last) { last = m.state; screenSinceMs = System.currentTimeMillis() }
            }
        }
        StatusSampler(
            scope = viewModelScope,
            queue = sampleQueue,
            version = BuildConfig.VERSION_NAME,
            pairing = { store.current },
            pcLink = {
                val n = notifyChannel
                if (n == null) PcLinkStatus(false, null, null, null)
                else PcLinkStatus(n.connected, n.currentAddress, n.takeFailure(), n.upSinceMs)
            },
            wifi = { WifiName.status(app) },
            screen = {
                val m = controller.model.value
                ScreenStatus(
                    m.state.name.lowercase(),
                    if (m.state == ShamashState.ERROR) m.errorKind.name.lowercase() else null,
                    screenSinceMs,
                )
            },
            battery = { battery.reading },
            clockOffsetSeconds = { homeClient.clockOffsetSeconds },
        ).start()
    }


    /** The maintenance menu's "Update now" (device owner only). */
    fun updateNow() = launchAction { updateManager.updateNow() }

    /** Debug broadcast: same as the menu, result in the log. */
    fun updateNowLogged() {
        viewModelScope.launch { Log.i("Shamash", "update: UPDATE result: ${updateManager.updateNow()}") }
    }

    override fun onCleared() {
        notifyChannel?.stop()
        warning.stop()
    }
}
