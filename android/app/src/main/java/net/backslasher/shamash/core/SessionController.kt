package net.backslasher.shamash.core

import java.io.IOException
import java.util.concurrent.atomic.AtomicReference
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.CompletableDeferred
import kotlinx.coroutines.CoroutineDispatcher
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.CoroutineStart
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.Job
import kotlinx.coroutines.NonCancellable
import kotlinx.coroutines.TimeoutCancellationException
import kotlinx.coroutines.coroutineScope
import kotlinx.coroutines.delay
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asStateFlow
import kotlinx.coroutines.flow.update
import kotlinx.coroutines.launch
import kotlinx.coroutines.withContext
import kotlinx.coroutines.withTimeout
import kotlinx.coroutines.withTimeoutOrNull
import net.backslasher.shamash.audio.AudioCapture
import net.backslasher.shamash.audio.AudioLevelMeter
import net.backslasher.shamash.audio.Cues
import net.backslasher.shamash.audio.WavWriter
import net.backslasher.shamash.config.ShamashConfig
import net.backslasher.shamash.config.TriggerMode
import net.backslasher.shamash.link.LinkMessage
import net.backslasher.shamash.link.NotifyPlayer
import net.backslasher.shamash.link.ReplyProvider
import net.backslasher.shamash.storage.ConfigInfo
import net.backslasher.shamash.storage.Latency
import net.backslasher.shamash.storage.PartialEntry
import net.backslasher.shamash.storage.SessionFiles
import net.backslasher.shamash.storage.SessionRecord
import net.backslasher.shamash.storage.SessionStore
import net.backslasher.shamash.transcribe.StreamingSession
import net.backslasher.shamash.transcribe.Transcriber
import net.backslasher.shamash.transcribe.TranscriberError
import net.backslasher.shamash.tts.FakeSpeaker
import net.backslasher.shamash.tts.Speaker

/**
 * The one state machine. Call methods from a single thread (the UI thread); [scope] should be
 * a main-thread scope. Blocking file work is moved to [ioDispatcher].
 */
class SessionController(
    private val scope: CoroutineScope,
    private val config: ShamashConfig,
    private val capture: AudioCapture,
    private val transcriber: Transcriber,
    private val store: SessionStore,
    private val cues: Cues,
    private val speaker: Speaker = FakeSpeaker(),
    private val clock: Clock = SystemClock,
    private val ioDispatcher: CoroutineDispatcher = Dispatchers.IO,
    /** Link mode: plays the PC's reply after the transcript. Null in standalone mode. */
    private val replyProvider: ReplyProvider? = null,
    /** Link mode: plays the audio of a background-job notify (null: the text is shown for a moment only). */
    private val notifyPlayer: NotifyPlayer? = null,
    /** Called once a notify has been played or dismissed; the PC keeps it until then. */
    private val notifyAck: (Int) -> Unit = {},
) {
    private val _model = MutableStateFlow(ScreenModel())
    val model: StateFlow<ScreenModel> = _model.asStateFlow()

    private val _level = MutableStateFlow(0f)

    /** Microphone level 0..1 (log scale, smoothed). Moves only while capture runs; 0 otherwise. */
    val level: StateFlow<Float> = _level.asStateFlow()
    private val meter = AudioLevelMeter()

    private var lastFinal = ""
    private var lastReply = ""
    private var sessionJob: Job? = null
    private var stopSignal: CompletableDeferred<Unit>? = null
    private var speakJob: Job? = null
    private var errorTimer: Job? = null
    @Volatile private var replyInFlight = false

    // ---- background-job notifies (docs/link-protocol.md, "Notify") ----
    private val notifyQueue = ArrayDeque<LinkMessage.Notify>()
    private var currentNotify: LinkMessage.Notify? = null
    private val ackedNotifyIds = LinkedHashSet<Int>()

    init {
        // Whenever the screen comes back to idle, speak what is waiting.
        scope.launch { _model.collect { if (it.state == ShamashState.IDLE) playNextNotify() } }
    }

    /**
     * The PC pushed a notify. It is spoken at once when the phone is idle (green reply screen, then back to idle) and
     * otherwise queued until the screen is idle again: never while recording, working or speaking. Acked when played or
     * dismissed by a tap; a resend of one already acked is acked again without playing. Main thread only.
     */
    fun onNotify(n: LinkMessage.Notify) {
        if (n.id in ackedNotifyIds) {
            notifyAck(n.id)
            return
        }
        if (currentNotify?.id == n.id || notifyQueue.any { it.id == n.id }) return
        notifyQueue.addLast(n)
        playNextNotify()
    }

    /** Notifies waiting for the screen to be idle (the one being spoken is not counted). */
    val pendingNotifies: Int get() = notifyQueue.size

    private fun playNextNotify() {
        if (_model.value.state != ShamashState.IDLE || currentNotify != null) return
        val n = notifyQueue.removeFirstOrNull() ?: return
        currentNotify = n
        lastFinal = ""
        lastReply = n.text
        _model.value = ScreenModel(ShamashState.SPEAKING, "", false, reply = n.text)
        speakJob = scope.launch {
            try {
                notifyPlayer?.play(n.audio, n.sampleRate)
            } catch (e: CancellationException) {
                throw e
            } catch (_: Exception) {
                // The text is on screen; an audio failure must not keep the notify in the queue forever.
            }
            if (currentNotify?.id == n.id) {
                finishNotify(n)
                _model.value = idleModel() // the collector then plays the next one
            }
        }
    }

    private fun finishNotify(n: LinkMessage.Notify) {
        currentNotify = null
        ackedNotifyIds.add(n.id)
        while (ackedNotifyIds.size > MAX_REMEMBERED_NOTIFIES) ackedNotifyIds.remove(ackedNotifyIds.first())
        notifyAck(n.id)
    }

    // ---- input ----

    fun onTap() {
        if (config.triggerMode == TriggerMode.HOLD) {
            if (_model.value.state == ShamashState.ERROR) clearError()
            if (_model.value.state == ShamashState.SPEAKING) cancelSpeaking()
            if (_model.value.state == ShamashState.WORKING && replyInFlight) cancelReply()
            return
        }
        when (_model.value.state) {
            ShamashState.IDLE -> startSession()
            ShamashState.LISTENING -> stopSignal?.complete(Unit)
            ShamashState.ERROR -> clearError()
            ShamashState.SPEAKING -> cancelSpeaking()
            ShamashState.WORKING -> if (replyInFlight) cancelReply()
        }
    }

    fun onPressDown() {
        if (config.triggerMode != TriggerMode.HOLD) return
        when (_model.value.state) {
            ShamashState.IDLE -> startSession()
            ShamashState.ERROR -> clearError()
            ShamashState.SPEAKING -> cancelSpeaking()
            else -> Unit
        }
    }

    /** Speak [text] aloud (green). Only from IDLE; a tap while speaking interrupts. Keeps the text on screen. */
    fun speak(text: String) {
        if (_model.value.state != ShamashState.IDLE || text.isBlank()) return
        lastFinal = text
        lastReply = ""
        setModel(ShamashState.SPEAKING, text, isFinal = true)
        speakJob = scope.launch {
            try {
                speaker.speak(text)
                setModel(ShamashState.IDLE, text, isFinal = true)
            } catch (e: CancellationException) {
                throw e
            } catch (e: Exception) {
                fail("Speech failed: ${describe(e)}", classify(e))
            }
        }
    }

    private fun cancelReply() {
        replyInFlight = false
        replyProvider?.cancelReply()
        sessionJob?.cancel()
        _model.value = idleModel()
    }

    private fun cancelSpeaking() {
        if (replyInFlight) {
            cancelReply()
            return
        }
        currentNotify?.let { finishNotify(it) } // a tap dismisses a notify; the text stays on the idle screen
        speakJob?.cancel()
        speakJob = null
        _model.value = idleModel()
    }

    fun onPressUp() {
        if (config.triggerMode != TriggerMode.HOLD) return
        stopSignal?.complete(Unit)
    }

    // ---- state helpers ----

    private fun clearError() {
        _model.value = idleModel()
    }

    private fun idleModel() = ScreenModel(ShamashState.IDLE, lastFinal, lastFinal.isNotEmpty(), reply = lastReply)

    private fun setModel(state: ShamashState, transcript: String, isFinal: Boolean = false) {
        _model.value = ScreenModel(state, transcript, isFinal)
    }

    private fun fail(message: String, kind: ErrorKind) {
        _model.value = ScreenModel(ShamashState.ERROR, "", false, message, kind)
    }

    private fun startSession() {
        if (sessionJob?.isActive == true) return // double-tap guard
        lastReply = ""
        errorTimer?.cancel()
        setModel(ShamashState.WORKING, "") // synchronously, so a second tap is ignored
        val signal = CompletableDeferred<Unit>()
        stopSignal = signal
        sessionJob = scope.launch { runSession(signal) }
    }

    /**
     * Debug aid (reached only through DebugHooks): a link turn whose transcript is [text], with no
     * microphone and no speech-to-text. Only from IDLE and only in link mode.
     */
    fun startTextTurn(text: String) {
        val rp = replyProvider ?: return
        if (_model.value.state != ShamashState.IDLE || text.isBlank() || sessionJob?.isActive == true) return
        lastReply = ""
        lastFinal = text
        setModel(ShamashState.WORKING, text, isFinal = true)
        sessionJob = scope.launch {
            try {
                withTimeout(config.connectTimeoutMs) { rp.openTextTurn(text) }
            } catch (e: TimeoutCancellationException) {
                fail("Timed out opening the link (${config.connectTimeoutMs} ms)", ErrorKind.NO_NETWORK)
                return@launch
            } catch (e: CancellationException) {
                throw e
            } catch (e: Exception) {
                fail("Cannot open the link: ${describe(e)}", classify(e))
                return@launch
            }
            runReply(rp, text, clock.elapsedMs())
        }
    }

    // ---- the session ----

    private suspend fun runSession(signal: CompletableDeferred<Unit>) {
        // Amber (WORKING) while the stream opens; the start cue plays only once capture is running,
        // so everything spoken after the beep is recorded.
        val session: StreamingSession = try {
            withTimeout(config.connectTimeoutMs) { transcriber.openStream() }
        } catch (e: TimeoutCancellationException) {
            fail("Timed out opening the transcription stream (${config.connectTimeoutMs} ms)", ErrorKind.NO_NETWORK)
            return
        } catch (e: CancellationException) {
            throw e
        } catch (e: Exception) {
            fail("Cannot open transcription stream: ${describe(e)}", classify(e))
            return
        }

        val partials = mutableListOf<PartialEntry>()
        val captureError = AtomicReference<Throwable?>(null)
        val streamError = AtomicReference<Throwable?>(null)
        var files: SessionFiles? = null
        var wav: WavWriter? = null
        var partialJob: Job? = null
        var captureJob: Job? = null
        var listeningStartedAt = clock.elapsedMs()
        var listeningWallMs = clock.wallMs()
        var stopAt: Long? = null
        var firstPartialMs: Long? = null
        var stopToFinalMs: Long? = null
        var realtimeFinal: String? = null
        var batchText: String? = null
        var batchRaw: String? = null
        var error: String? = null
        var errorKind = ErrorKind.GENERIC
        var errorType: String? = null
        var cancelled = false

        try {
            listeningWallMs = clock.wallMs()
            val f = withContext(ioDispatcher) { store.create(listeningWallMs) }
            files = f
            val w = withContext(ioDispatcher) { WavWriter(f.wav, config.sampleRate) }
            wav = w

            listeningStartedAt = clock.elapsedMs()

            partialJob = scope.launch(start = CoroutineStart.UNDISPATCHED) {
                session.partials.collect { text ->
                    val t = clock.elapsedMs() - listeningStartedAt
                    partials += PartialEntry(t, text)
                    if (firstPartialMs == null) firstPartialMs = t
                    _model.update {
                        if (it.state == ShamashState.LISTENING || it.state == ShamashState.WORKING) {
                            it.copy(transcript = text, isFinal = false)
                        } else {
                            it
                        }
                    }
                }
            }

            // One collector fans each chunk out to the WAV writer and the streaming session.
            // The first SKIP_STREAM_MS of PCM stay in the WAV but are not streamed: the start cue leaks in there.
            var skipBytes = config.sampleRate * 2 * SKIP_STREAM_MS / 1000
            captureJob = scope.launch(ioDispatcher) {
                try {
                    capture.start().collect { chunk ->
                        _level.value = meter.update(chunk)
                        w.write(chunk)
                        var out = chunk
                        if (skipBytes > 0) {
                            if (chunk.size <= skipBytes) {
                                skipBytes -= chunk.size
                                out = ByteArray(0)
                            } else {
                                out = chunk.copyOfRange(skipBytes, chunk.size)
                                skipBytes = 0
                            }
                        }
                        if (out.isNotEmpty() && streamError.get() == null) {
                            try {
                                session.sendAudio(out)
                            } catch (e: CancellationException) {
                                throw e
                            } catch (e: Exception) {
                                streamError.set(e)
                                signal.complete(Unit)
                            }
                        }
                    }
                } catch (e: CancellationException) {
                    throw e
                } catch (e: Exception) {
                    captureError.set(e)
                    signal.complete(Unit)
                }
            }

            // Capture first, then the cue, then the red screen.
            cues.start()
            setModel(ShamashState.LISTENING, "")

            withTimeoutOrNull(config.maxListeningMs) { signal.await() } // null means max duration reached: auto-stop

            stopAt = clock.elapsedMs()
            capture.stop()
            _level.value = 0f
            cues.stop()
            _model.update { it.copy(state = ShamashState.WORKING) }
            if (withTimeoutOrNull(2_000) { captureJob.join() } == null) captureJob.cancel()
            withContext(ioDispatcher) { w.close() }

            val failure = captureError.get()?.let { Triple("Microphone capture failed: ${describe(it)}", ErrorKind.MICROPHONE, "microphone") }
                ?: streamError.get()?.let { Triple("Streaming failed: ${describe(it)}", classify(it), errorTypeOf(it)) }
            if (failure != null) {
                error = failure.first
                errorKind = failure.second
                errorType = failure.third
            } else {
                try {
                    realtimeFinal = withTimeout(config.realtimeFinishTimeoutMs) { session.finish() }
                    if (stopAt - listeningStartedAt < config.minBatchAudioMs) {
                        // A double tap: nothing to transcribe, and Scribe rejects near-empty files.
                        batchText = ""
                    } else {
                        val result = withTimeout(config.batchTimeoutMs) { transcriber.transcribeBatch(f.wav) }
                        batchText = result.text
                        batchRaw = result.raw
                    }
                    stopToFinalMs = clock.elapsedMs() - stopAt
                } catch (e: TimeoutCancellationException) {
                    error = "Timed out waiting for the final transcript (${e.message})"
                    errorKind = ErrorKind.NO_NETWORK
                    errorType = "timeout"
                } catch (e: CancellationException) {
                    throw e
                } catch (e: Exception) {
                    error = "Transcription failed: ${describe(e)}"
                    errorKind = classify(e)
                    errorType = errorTypeOf(e)
                }
            }
        } catch (e: CancellationException) {
            cancelled = true
            error = "Cancelled"
            throw e
        } catch (e: Exception) {
            error = "Unexpected error: ${describe(e)}"
            errorType = errorTypeOf(e)
        } finally {
            withContext(NonCancellable) {
                partialJob?.cancel()
                captureJob?.cancel()
                meter.reset()
                _level.value = 0f
                try {
                    session.close()
                } catch (_: Exception) {
                }
                withContext(ioDispatcher) {
                    try {
                        wav?.close()
                    } catch (_: Exception) {
                    }
                    val f = files
                    if (f != null) {
                        val end = stopAt ?: clock.elapsedMs()
                        val record = SessionRecord(
                            timestamp = SessionRecord.isoTimestamp(listeningWallMs),
                            durationMs = end - listeningStartedAt,
                            partials = partials.toList(),
                            realtimeFinal = realtimeFinal,
                            batchText = batchText,
                            batchRaw = batchRaw,
                            latency = Latency(firstPartialMs, stopToFinalMs),
                            appVersion = config.appVersion,
                            config = ConfigInfo(
                                config.languageCode, config.realtimeModelId, config.batchModelId, config.sampleRate,
                            ),
                            error = error,
                            errorType = errorType,
                        )
                        try {
                            store.save(f, record)
                        } catch (e: Exception) {
                            if (error == null) error = "Could not save session record: ${describe(e)}"
                        }
                    }
                }
            }
        }

        if (cancelled) return
        val text = batchText
        if (error == null && text != null) {
            lastFinal = text
            val rp = replyProvider
            when {
                rp == null -> setModel(ShamashState.IDLE, text, isFinal = true)
                text.isBlank() -> drainEmptyTurn(rp)
                else -> runReply(rp, text, stopAt ?: clock.elapsedMs())
            }
        } else {
            fail(error ?: "Unknown error", errorKind)
        }
    }

    /** Link mode, nothing heard: the PC sends `done` right away; consume it so the socket closes. */
    private suspend fun drainEmptyTurn(rp: ReplyProvider) {
        try {
            withTimeoutOrNull(5_000) { rp.awaitReply({}, {}) } ?: rp.cancelReply()
        } catch (e: CancellationException) {
            throw e
        } catch (_: Exception) {
        }
        // Say it and show it for a moment, then back to the idle button.
        fail("Nothing heard", ErrorKind.NOTHING_HEARD)
        cues.nothingHeard()
        errorTimer?.cancel()
        errorTimer = scope.launch {
            delay(NOTHING_HEARD_SHOWN_MS)
            val m = _model.value
            if (m.state == ShamashState.ERROR && m.errorKind == ErrorKind.NOTHING_HEARD) _model.value = idleModel()
        }
    }

    /** Link mode: transcript shown, wait for the PC's reply text, then its audio. */
    private suspend fun runReply(rp: ReplyProvider, transcript: String, turnStartMs: Long) {
        replyInFlight = true
        setModel(ShamashState.WORKING, transcript, isFinal = true)
        try {
            var lastActivityMs = clock.elapsedMs()
            // Once audio starts the link is proven alive; only local playback is left, so no idle deadline.
            var speaking = false
            coroutineScope {
                // Idle timer: reset by every message from the PC (working keep-alives included).
                // Hard cap: counted from the end of recording, never reset.
                val watchdog = launch {
                    while (true) {
                        val now = clock.elapsedMs()
                        val capLeft = turnStartMs + config.linkTurnHardCapMs - now
                        if (capLeft <= 0) throw ReplyTooLongException()
                        if (speaking) {
                            delay(capLeft)
                            continue
                        }
                        val idleLeft = lastActivityMs + config.linkIdleTimeoutMs - now
                        if (idleLeft <= 0) throw ReplyIdleException()
                        delay(minOf(capLeft, idleLeft))
                    }
                }
                rp.awaitReply(
                    onReplyText = { reply ->
                        if (replyInFlight) {
                            lastReply = reply
                            _model.update { it.copy(reply = reply, isFinal = true) }
                        }
                    },
                    onSpeakingStarted = {
                        speaking = true
                        if (replyInFlight) _model.update { it.copy(state = ShamashState.SPEAKING) }
                    },
                    onActivity = { lastActivityMs = clock.elapsedMs() },
                )
                watchdog.cancel()
            }
            replyInFlight = false
            _model.value = idleModel()
        } catch (e: ReplyIdleException) {
            replyInFlight = false
            rp.cancelReply()
            fail("No message from the PC for ${config.linkIdleTimeoutMs} ms", ErrorKind.NO_NETWORK)
        } catch (e: ReplyTooLongException) {
            replyInFlight = false
            rp.cancelReply()
            fail("The turn took more than ${config.linkTurnHardCapMs} ms", ErrorKind.TOO_LONG)
        } catch (e: CancellationException) {
            throw e
        } catch (e: Exception) {
            replyInFlight = false
            rp.cancelReply()
            fail("Reply failed: ${describe(e)}", classify(e))
        }
    }

    private class ReplyIdleException : Exception()
    private class ReplyTooLongException : Exception()

    private companion object {
        const val SKIP_STREAM_MS = 200
        const val NOTHING_HEARD_SHOWN_MS = 3_000L
        const val MAX_REMEMBERED_NOTIFIES = 50
    }

    private fun describe(e: Throwable): String = e.message?.takeIf { it.isNotBlank() } ?: e::class.java.simpleName

    /** Explicit mapping: providers flag connectivity errors via [TranscriberError]; bare IOExceptions count as network. */
    private fun classify(e: Throwable): ErrorKind = when {
        e is TranscriberError -> if (e.isNetwork) ErrorKind.NO_NETWORK else ErrorKind.GENERIC
        e is IOException -> ErrorKind.NO_NETWORK
        else -> ErrorKind.GENERIC
    }

    private fun errorTypeOf(e: Throwable): String = (e as? TranscriberError)?.errorType ?: e::class.java.simpleName
}
