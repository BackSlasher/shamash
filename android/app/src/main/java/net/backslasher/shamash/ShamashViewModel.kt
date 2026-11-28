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
import net.backslasher.shamash.home.StatusInputs
import net.backslasher.shamash.home.StatusReport
import net.backslasher.shamash.home.WifiName
import net.backslasher.shamash.kiosk.KioskPolicy
import net.backslasher.shamash.link.LinkMode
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
    private val startedAtNanos = System.nanoTime()
    private val sync = HomeSync(
        scope = viewModelScope,
        client = homeClient,
        store = store,
        appVersion = BuildConfig.VERSION_NAME,
        battery = { battery.reading },
        uptimeSeconds = { (System.nanoTime() - startedAtNanos) / 1_000_000_000L },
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
        sync.start()
    }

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
        speaker = if (config.useFakeTranscriber) {
            FakeSpeaker()
        } else {
            ElevenLabsSpeaker(BuildConfig.ELEVENLABS_KEY, config, OkHttpClient())
        },
    )

    override fun onCleared() {
        warning.stop()
    }
}
