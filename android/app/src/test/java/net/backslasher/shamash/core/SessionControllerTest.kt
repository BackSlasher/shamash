package net.backslasher.shamash.core

import java.io.File
import java.io.IOException
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.ExperimentalCoroutinesApi
import kotlinx.coroutines.delay
import kotlinx.coroutines.flow.Flow
import kotlinx.coroutines.flow.flow
import kotlinx.coroutines.test.StandardTestDispatcher
import kotlinx.coroutines.test.TestScope
import kotlinx.coroutines.test.advanceTimeBy
import kotlinx.coroutines.test.currentTime
import kotlinx.coroutines.test.runCurrent
import kotlinx.coroutines.test.runTest
import net.backslasher.shamash.audio.AudioCapture
import net.backslasher.shamash.audio.Cues
import net.backslasher.shamash.config.ShamashConfig
import net.backslasher.shamash.config.TriggerMode
import net.backslasher.shamash.link.LinkMessage
import net.backslasher.shamash.link.NotifyPlayer
import net.backslasher.shamash.link.ReplyProvider
import net.backslasher.shamash.storage.FileSessionStore
import net.backslasher.shamash.storage.SessionRecord
import net.backslasher.shamash.transcribe.FakeTranscriber
import net.backslasher.shamash.tts.FakeSpeaker
import net.backslasher.shamash.tts.Speaker
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNotNull
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Rule
import org.junit.Test
import org.junit.rules.TemporaryFolder

@OptIn(ExperimentalCoroutinesApi::class)
class SessionControllerTest {
    @get:Rule val tmp = TemporaryFolder()

    private class FakeCapture : AudioCapture {
        @Volatile var running = false
        var chunks = 0
        @Volatile var hiByte: Int = 0 // sample amplitude of the emitted chunks (0 = silence)
        override fun start(): Flow<ByteArray> = flow {
            running = true
            while (running) {
                emit(ByteArray(3200) { i -> if (i % 2 == 1) hiByte.toByte() else 0 })
                chunks++
                delay(100)
            }
        }
        override fun stop() { running = false }
    }

    private class FakeCues : Cues {
        val events = mutableListOf<String>()
        override fun start() { events += "start" }
        override fun stop() { events += "stop" }
        override fun nothingHeard() { events += "nothingHeard" }
    }

    private class Env(
        val scope: TestScope,
        val dir: File,
        val config: ShamashConfig,
        val transcriber: FakeTranscriber = FakeTranscriber(),
        val speaker: Speaker = FakeSpeaker(),
        val replyProvider: ReplyProvider? = null,
        val notifyPlayer: NotifyPlayer? = null,
        val acks: MutableList<Int>? = null,
    ) {
        val capture = FakeCapture()
        val cues = FakeCues()
        val controller = SessionController(
            scope = scope.backgroundScope,
            config = config,
            capture = capture,
            transcriber = transcriber,
            store = FileSessionStore(dir),
            cues = cues,
            speaker = speaker,
            replyProvider = replyProvider,
            notifyPlayer = notifyPlayer,
            notifyAck = { acks?.add(it) },
            clock = object : Clock {
                override fun elapsedMs() = scope.testScheduler.currentTime
                override fun wallMs() = 1_700_000_000_000L + scope.testScheduler.currentTime
            },
            ioDispatcher = StandardTestDispatcher(scope.testScheduler),
        )
        val state get() = controller.model.value.state
        fun files(ext: String) = dir.listFiles { f -> f.extension == ext }.orEmpty().toList()
        fun record() = SessionRecord.fromJson(files("json").single().readText())
    }

    private fun TestScope.env(
        config: ShamashConfig = ShamashConfig(appVersion = "test"),
        transcriber: FakeTranscriber = FakeTranscriber(),
        speaker: Speaker = FakeSpeaker(),
        replyProvider: ReplyProvider? = null,
        notifyPlayer: NotifyPlayer? = null,
        acks: MutableList<Int>? = null,
    ) = Env(this, File(tmp.root, "recordings"), config, transcriber, speaker, replyProvider, notifyPlayer, acks)

    private class FakeReplyProvider(
        val replyText: String = "היי, מה נשמע",
        val replyDelayMs: Long = 1_000,
        val audioDelayMs: Long = 500,
        val failWith: Exception? = null,
    ) : ReplyProvider {
        var cancelled = false
        var awaited = 0
        var textTurn: String? = null
        override suspend fun openTextTurn(text: String) { textTurn = text }
        override suspend fun awaitReply(onReplyText: (String) -> Unit, onSpeakingStarted: () -> Unit, onActivity: () -> Unit) {
            awaited++
            delay(replyDelayMs)
            failWith?.let { throw it }
            onReplyText(replyText)
            delay(100)
            onSpeakingStarted()
            delay(audioDelayMs)
        }
        override fun cancelReply() { cancelled = true }
    }

    /** Sends a message from the PC every [everyMs] for [totalMs] (keep-alives, or unknown types), then the reply. */
    private class ChattyReplyProvider(
        val everyMs: Long,
        val totalMs: Long,
        val thenReply: Boolean = true,
    ) : ReplyProvider {
        var cancelled = false
        override suspend fun awaitReply(onReplyText: (String) -> Unit, onSpeakingStarted: () -> Unit, onActivity: () -> Unit) {
            var t = 0L
            while (t < totalMs) {
                delay(everyMs); t += everyMs
                onActivity()
            }
            if (!thenReply) {
                delay(1_000_000)
            }
            onReplyText("סיימתי")
            onSpeakingStarted()
            delay(200)
        }
        override fun cancelReply() { cancelled = true }
    }

    @Test
    fun keepAlivesEvery5sFor90sKeepTheTurnAliveUntilTheReply() = runTest {
        val rp = ChattyReplyProvider(everyMs = 5_000, totalMs = 90_000)
        val e = env(replyProvider = rp)
        listenAndStop(e)
        advanceTimeBy(89_000); runCurrent()
        assertEquals(ShamashState.WORKING, e.state)
        advanceTimeBy(10_000); runCurrent()
        assertEquals(ShamashState.IDLE, e.state)
        assertFalse(rp.cancelled)
    }

    @Test
    fun sixtySecondsOfSilenceFailsWithNoNetwork() = runTest {
        val rp = ChattyReplyProvider(everyMs = 5_000, totalMs = 20_000, thenReply = false)
        val e = env(replyProvider = rp)
        listenAndStop(e)
        advanceTimeBy(20_000 + 59_000); runCurrent()
        assertEquals(ShamashState.WORKING, e.state)
        advanceTimeBy(2_000); runCurrent()
        assertEquals(ShamashState.ERROR, e.state)
        assertEquals(ErrorKind.NO_NETWORK, e.controller.model.value.errorKind)
        assertTrue(rp.cancelled)
    }

    @Test
    fun keepAlivesForFiveMinutesFailWithTooLong() = runTest {
        val rp = ChattyReplyProvider(everyMs = 5_000, totalMs = 1_000_000, thenReply = true)
        val e = env(replyProvider = rp)
        listenAndStop(e)
        advanceTimeBy(290_000); runCurrent()
        assertEquals(ShamashState.WORKING, e.state)
        advanceTimeBy(15_000); runCurrent()
        assertEquals(ShamashState.ERROR, e.state)
        assertEquals(ErrorKind.TOO_LONG, e.controller.model.value.errorKind)
        assertTrue(rp.cancelled)
    }

    @Test
    fun hardCapIsCountedFromTheEndOfRecording() = runTest {
        val rp = ChattyReplyProvider(everyMs = 5_000, totalMs = 1_000_000)
        val e = env(replyProvider = rp)
        listenAndStop(e)
        val stoppedAt = currentTime
        advanceTimeBy(298_000); runCurrent()
        assertEquals(ShamashState.WORKING, e.state)
        advanceTimeBy(3_000); runCurrent()
        assertEquals(ErrorKind.TOO_LONG, e.controller.model.value.errorKind)
        assertTrue(currentTime - stoppedAt < 302_000)
    }

    @Test
    fun unknownMessagesAlsoResetTheIdleTimer() = runTest {
        // Messages every 40 s (an unknown type is just a message): never 60 s of silence, so no failure at 100 s.
        val rp = ChattyReplyProvider(everyMs = 40_000, totalMs = 120_000, thenReply = false)
        val e = env(replyProvider = rp)
        listenAndStop(e)
        advanceTimeBy(110_000); runCurrent()
        assertEquals(ShamashState.WORKING, e.state)
        advanceTimeBy(75_000); runCurrent() // last message at 120 s, 60 s of silence at 180 s
        assertEquals(ErrorKind.NO_NETWORK, e.controller.model.value.errorKind)
    }

    @Test
    fun longPlaybackAfterAudioStartedIsNotAnIdleTimeout() = runTest {
        // Audio starts, then nothing from the PC while playback goes on for 120 s.
        val rp = FakeReplyProvider(replyDelayMs = 1_000, audioDelayMs = 120_000)
        val e = env(replyProvider = rp)
        listenAndStop(e)
        advanceTimeBy(2_000); runCurrent()
        assertEquals(ShamashState.SPEAKING, e.state)
        advanceTimeBy(100_000); runCurrent()
        assertEquals(ShamashState.SPEAKING, e.state)
        advanceTimeBy(30_000); runCurrent()
        assertEquals(ShamashState.IDLE, e.state)
        assertEquals(ErrorKind.NONE, e.controller.model.value.errorKind)
        assertFalse(rp.cancelled)
    }

    private suspend fun TestScope.listenAndStop(e: Env) {
        e.controller.onTap()
        advanceTimeBy(1_500); runCurrent()
        assertEquals(ShamashState.LISTENING, e.state)
        e.controller.onTap()
        advanceTimeBy(1); runCurrent()
        var guard = 0
        while (!e.controller.model.value.isFinal && e.state == ShamashState.WORKING && guard++ < 500) {
            advanceTimeBy(10); runCurrent() // until the transcript is final and the reply wait begins
        }
    }

    @Test
    fun linkTurnPassesWorkingThenSpeakingThenIdleWithReply() = runTest {
        val rp = FakeReplyProvider()
        val e = env(replyProvider = rp)
        listenAndStop(e)
        assertEquals(ShamashState.WORKING, e.state)
        assertEquals("שלום, מה שלומך?", e.controller.model.value.transcript)
        assertTrue(e.controller.model.value.isFinal)
        assertEquals("", e.controller.model.value.reply)
        advanceTimeBy(1_000); runCurrent()
        assertEquals(ShamashState.WORKING, e.state)
        assertEquals("שלום, מה שלומך?", e.controller.model.value.transcript) // still on screen
        assertEquals("היי, מה נשמע", e.controller.model.value.reply)
        advanceTimeBy(200); runCurrent()
        assertEquals(ShamashState.SPEAKING, e.state)
        advanceTimeBy(1_000); runCurrent()
        assertEquals(ShamashState.IDLE, e.state)
        assertEquals("שלום, מה שלומך?", e.controller.model.value.transcript)
        assertEquals("היי, מה נשמע", e.controller.model.value.reply)
        assertFalse(rp.cancelled)
    }

    @Test
    fun textTurnSkipsRecordingAndRunsTheReplyPath() = runTest {
        val rp = FakeReplyProvider()
        val e = env(replyProvider = rp)
        e.controller.startTextTurn("תחכה בבקשה")
        assertEquals(ShamashState.WORKING, e.state)
        advanceTimeBy(1_200); runCurrent()
        assertEquals("תחכה בבקשה", rp.textTurn)
        assertEquals("תחכה בבקשה", e.controller.model.value.transcript)
        assertEquals("היי, מה נשמע", e.controller.model.value.reply)
        advanceTimeBy(2_000); runCurrent()
        assertEquals(ShamashState.IDLE, e.state)
        assertEquals(0, e.capture.chunks)
        assertTrue(e.files("wav").isEmpty())
    }

    @Test
    fun nextListeningClearsTranscriptAndReply() = runTest {
        val e = env(replyProvider = FakeReplyProvider())
        listenAndStop(e)
        advanceTimeBy(3_000); runCurrent()
        assertEquals(ShamashState.IDLE, e.state)
        e.controller.onTap()
        assertEquals("", e.controller.model.value.transcript)
        assertEquals("", e.controller.model.value.reply)
    }

    @Test
    fun levelMovesWhileListeningAndIsZeroOtherwise() = runTest {
        val e = env()
        assertEquals(0f, e.controller.level.value)
        e.controller.onTap()
        advanceTimeBy(1_500); runCurrent()
        assertEquals(ShamashState.LISTENING, e.state)
        e.capture.hiByte = 0x20
        advanceTimeBy(300); runCurrent()
        assertTrue(e.controller.level.value > 0.3f)
        e.controller.onTap()
        advanceTimeBy(1); runCurrent()
        assertEquals(0f, e.controller.level.value)
    }

    @Test
    fun tapWhileLinkSpeakingCancelsAndGoesIdle() = runTest {
        val rp = FakeReplyProvider()
        val e = env(replyProvider = rp)
        listenAndStop(e)
        advanceTimeBy(1_200); runCurrent()
        assertEquals(ShamashState.SPEAKING, e.state)
        e.controller.onTap()
        assertEquals(ShamashState.IDLE, e.state)
        assertTrue(rp.cancelled)
        assertEquals("שלום, מה שלומך?", e.controller.model.value.transcript)
        assertEquals("היי, מה נשמע", e.controller.model.value.reply)
        advanceTimeBy(5_000); runCurrent()
        assertEquals(ShamashState.IDLE, e.state)
    }

    @Test
    fun tapWhileThinkingCancelsReply() = runTest {
        val rp = FakeReplyProvider()
        val e = env(replyProvider = rp)
        listenAndStop(e)
        assertEquals(ShamashState.WORKING, e.state)
        e.controller.onTap()
        assertEquals(ShamashState.IDLE, e.state)
        assertTrue(rp.cancelled)
    }

    @Test
    fun replyExceptionGoesToError() = runTest {
        val e = env(replyProvider = FakeReplyProvider(failWith = IOException("link dropped")))
        listenAndStop(e)
        advanceTimeBy(1_500); runCurrent()
        assertEquals(ShamashState.ERROR, e.state)
        assertEquals(ErrorKind.NO_NETWORK, e.controller.model.value.errorKind)
    }

    @Test
    fun replyTimeoutGoesToError() = runTest {
        val rp = FakeReplyProvider(replyDelayMs = 100_000)
        val e = env(config = ShamashConfig(appVersion = "test", linkIdleTimeoutMs = 5_000), replyProvider = rp)
        listenAndStop(e)
        advanceTimeBy(6_000); runCurrent()
        assertEquals(ShamashState.ERROR, e.state)
        assertTrue(rp.cancelled)
    }

    @Test
    fun blankTranscriptInLinkModeGoesIdleWithoutReply() = runTest {
        val rp = FakeReplyProvider(replyDelayMs = 10)
        val e = env(transcriber = FakeTranscriber(batchText = ""), replyProvider = rp)
        listenAndStop(e)
        advanceTimeBy(500); runCurrent()
        assertEquals(ShamashState.ERROR, e.state)
        assertEquals(ErrorKind.NOTHING_HEARD, e.controller.model.value.errorKind)
        assertEquals(listOf("start", "stop", "nothingHeard"), e.cues.events)
        advanceTimeBy(3_000); runCurrent()
        assertEquals(ShamashState.IDLE, e.state)
        assertEquals("", e.controller.model.value.transcript)
    }

    @Test
    fun doubleTapInLinkModeAlsoSaysNothingHeard() = runTest {
        val rp = FakeReplyProvider(replyDelayMs = 10)
        val e = env(transcriber = FakeTranscriber(failBatch = true), replyProvider = rp)
        e.controller.onTap()
        advanceTimeBy(300); runCurrent()
        e.controller.onTap()
        advanceTimeBy(1_500); runCurrent()
        assertEquals(ShamashState.ERROR, e.state)
        assertEquals(ErrorKind.NOTHING_HEARD, e.controller.model.value.errorKind)
        assertTrue("nothingHeard" in e.cues.events)
        advanceTimeBy(3_000); runCurrent()
        assertEquals(ShamashState.IDLE, e.state)
    }

    @Test
    fun tapDuringNothingHeardClearsItAndANewTurnIsNotDisturbed() = runTest {
        val e = env(transcriber = FakeTranscriber(batchText = ""), replyProvider = FakeReplyProvider(replyDelayMs = 10))
        listenAndStop(e)
        advanceTimeBy(500); runCurrent()
        assertEquals(ShamashState.ERROR, e.state)
        e.controller.onTap()
        assertEquals(ShamashState.IDLE, e.state)
        e.controller.onTap()
        advanceTimeBy(3_000); runCurrent()
        assertEquals(ShamashState.LISTENING, e.state)
    }

    @Test
    fun tapGoesWorkingThenListening_secondTapReturnsToIdleWithBatchText() = runTest {
        val e = env()
        assertEquals(ShamashState.IDLE, e.state)
        e.controller.onTap()
        assertEquals(ShamashState.WORKING, e.state)
        advanceTimeBy(100); runCurrent() // stream still opening: amber, no cue yet
        assertEquals(ShamashState.WORKING, e.state)
        assertTrue(e.cues.events.isEmpty())
        assertEquals(0, e.capture.chunks)
        advanceTimeBy(1_000); runCurrent()
        assertEquals(ShamashState.LISTENING, e.state)
        assertEquals(listOf("start"), e.cues.events)
        assertTrue(e.capture.chunks > 0)
        advanceTimeBy(3_000); runCurrent()
        assertEquals("שלום מה שלומך", e.controller.model.value.transcript)
        assertFalse(e.controller.model.value.isFinal)

        e.controller.onTap()
        advanceTimeBy(1); runCurrent()
        assertEquals(ShamashState.WORKING, e.state)
        assertEquals(listOf("start", "stop"), e.cues.events)
        advanceTimeBy(5_000); runCurrent()
        assertEquals(ShamashState.IDLE, e.state)
        assertEquals("שלום, מה שלומך?", e.controller.model.value.transcript)
        assertTrue(e.controller.model.value.isFinal)

        assertEquals(1, e.files("wav").size)
        val rec = e.record()
        assertNull(rec.error)
        assertEquals("שלום, מה שלומך?", rec.batchText)
        assertEquals("שלום מה שלומך", rec.realtimeFinal)
        assertEquals(3, rec.partials.size)
        assertNotNull(rec.latency.firstPartialMs)
        assertTrue(rec.latency.stopToFinalMs!! in 900L..1000L) // finish 300 + batch 600 + capture drain
        assertTrue(e.files("wav").single().length() > 44)
    }

    @Test
    fun doubleTapSkipsBatchUploadWithoutError() = runTest {
        // failBatch = true proves the upload is never attempted for a near-empty session.
        val e = env(transcriber = FakeTranscriber(failBatch = true))
        e.controller.onTap()
        advanceTimeBy(300); runCurrent() // open takes 200 ms, so ~100 ms of listening
        assertEquals(ShamashState.LISTENING, e.state)
        e.controller.onTap()
        advanceTimeBy(5_000); runCurrent()
        assertEquals(ShamashState.IDLE, e.state)
        val rec = e.record()
        assertNull(rec.error)
        assertEquals("", rec.batchText)
        assertEquals(1, e.files("wav").size)
    }

    @Test
    fun openFailureGoesToErrorAndSavesNothing() = runTest {
        val e = env(transcriber = FakeTranscriber(failOpen = true))
        e.controller.onTap()
        advanceTimeBy(1_000); runCurrent()
        assertEquals(ShamashState.ERROR, e.state)
        assertEquals(ErrorKind.NO_NETWORK, e.controller.model.value.errorKind)
        assertNotNull(e.controller.model.value.errorMessage)
        assertEquals(0, e.capture.chunks)
        assertTrue(e.cues.events.isEmpty()) // no cue when the stream cannot be opened
        assertTrue(e.files("wav").isEmpty())
        assertTrue(e.files("json").isEmpty())
    }

    @Test
    fun finalStepTimeoutMapsToNoNetwork() = runTest {
        val e = env(transcriber = FakeTranscriber(batchDelayMs = 200_000))
        e.controller.onTap(); advanceTimeBy(2_000); runCurrent()
        e.controller.onTap(); advanceTimeBy(100_000); runCurrent()
        assertEquals(ShamashState.ERROR, e.state)
        assertEquals(ErrorKind.NO_NETWORK, e.controller.model.value.errorKind)
        assertEquals("timeout", e.record().errorType)
    }

    @Test
    fun openTimeoutGoesToError() = runTest {
        val e = env(transcriber = FakeTranscriber(openDelayMs = 60_000))
        e.controller.onTap()
        advanceTimeBy(8_001); runCurrent()
        assertEquals(ShamashState.ERROR, e.state)
        assertTrue(e.files("wav").isEmpty())
    }

    @Test
    fun maxDurationAutoStops() = runTest {
        val e = env(config = ShamashConfig(maxListeningMs = 3_000, appVersion = "test"))
        e.controller.onTap()
        advanceTimeBy(1_000); runCurrent()
        assertEquals(ShamashState.LISTENING, e.state)
        advanceTimeBy(3_000); runCurrent() // past 3 s of listening
        assertEquals(ShamashState.WORKING, e.state)
        assertEquals(listOf("start", "stop"), e.cues.events)
        assertFalse(e.capture.running)
        advanceTimeBy(5_000); runCurrent()
        assertEquals(ShamashState.IDLE, e.state)
        assertTrue(e.record().durationMs in 3_000..3_100)
    }

    @Test
    fun tapInErrorGoesToIdleKeepingLastTranscript_andNextTapStarts() = runTest {
        val e = env()
        // one good session first
        e.controller.onTap(); advanceTimeBy(2_000); runCurrent()
        e.controller.onTap(); advanceTimeBy(5_000); runCurrent()
        assertEquals(ShamashState.IDLE, e.state)
        // now fail to open
        e.transcriber.failOpen = true
        e.controller.onTap(); advanceTimeBy(1_000); runCurrent()
        assertEquals(ShamashState.ERROR, e.state)
        e.controller.onTap()
        assertEquals(ShamashState.IDLE, e.state)
        assertEquals("שלום, מה שלומך?", e.controller.model.value.transcript)
        assertNull(e.controller.model.value.errorMessage)
        e.transcriber.failOpen = false
        e.controller.onTap(); advanceTimeBy(1_000); runCurrent()
        assertEquals(ShamashState.LISTENING, e.state)
    }

    @Test
    fun batchFailureGoesToErrorButSavesWavAndJsonWithError() = runTest {
        val e = env(transcriber = FakeTranscriber(failBatch = true))
        e.controller.onTap(); advanceTimeBy(2_000); runCurrent()
        e.controller.onTap(); advanceTimeBy(5_000); runCurrent()
        assertEquals(ShamashState.ERROR, e.state)
        assertEquals(1, e.files("wav").size)
        val rec = e.record()
        assertNotNull(rec.error)
        assertTrue(rec.error!!.contains("batch failed"))
        assertNull(rec.batchText)
    }

    @Test
    fun tapsDuringWorkingAreIgnored() = runTest {
        val e = env()
        e.controller.onTap()
        e.controller.onTap() // double tap while opening
        advanceTimeBy(1_000); runCurrent()
        assertEquals(ShamashState.LISTENING, e.state)
        e.controller.onTap(); advanceTimeBy(1); runCurrent()
        assertEquals(ShamashState.WORKING, e.state)
        e.controller.onTap() // ignored
        advanceTimeBy(5_000); runCurrent()
        assertEquals(ShamashState.IDLE, e.state)
        assertEquals(1, e.files("json").size)
    }

    @Test
    fun holdModeStartsOnPressAndStopsOnRelease() = runTest {
        val e = env(config = ShamashConfig(triggerMode = TriggerMode.HOLD, appVersion = "test"))
        e.controller.onPressDown(); advanceTimeBy(1_000); runCurrent()
        assertEquals(ShamashState.LISTENING, e.state)
        e.controller.onTap() // tap callback after release must not toggle
        assertEquals(ShamashState.LISTENING, e.state)
        e.controller.onPressUp(); advanceTimeBy(5_000); runCurrent()
        assertEquals(ShamashState.IDLE, e.state)
    }

    @Test
    fun speakGoesGreenThenBackToIdleKeepingTheText() = runTest {
        val e = env(speaker = FakeSpeaker(msPerChar = 100))
        e.controller.speak("שלום") // 400 ms
        assertEquals(ShamashState.SPEAKING, e.state)
        assertEquals("שלום", e.controller.model.value.transcript)
        advanceTimeBy(300); runCurrent()
        assertEquals(ShamashState.SPEAKING, e.state)
        advanceTimeBy(200); runCurrent()
        assertEquals(ShamashState.IDLE, e.state)
        assertEquals("שלום", e.controller.model.value.transcript)
        assertTrue(e.controller.model.value.isFinal)
    }

    @Test
    fun speakIsIgnoredOutsideIdle() = runTest {
        val e = env()
        e.controller.onTap() // WORKING
        e.controller.speak("שלום")
        assertEquals(ShamashState.WORKING, e.state)
    }

    @Test
    fun tapWhileSpeakingCancelsTheSpeech() = runTest {
        var cancelled = false
        val speaker = object : Speaker {
            override suspend fun speak(text: String) {
                try { delay(60_000) } catch (c: kotlinx.coroutines.CancellationException) { cancelled = true; throw c }
            }
        }
        val e = env(speaker = speaker)
        e.controller.speak("משפט ארוך")
        advanceTimeBy(1_000); runCurrent()
        assertEquals(ShamashState.SPEAKING, e.state)
        e.controller.onTap()
        runCurrent()
        assertEquals(ShamashState.IDLE, e.state)
        assertEquals("משפט ארוך", e.controller.model.value.transcript)
        assertTrue(cancelled)
        advanceTimeBy(70_000); runCurrent()
        assertEquals(ShamashState.IDLE, e.state)
    }

    @Test
    fun speakerFailureShowsError() = runTest {
        val e = env(speaker = object : Speaker {
            override suspend fun speak(text: String) { throw java.io.IOException("boom") }
        })
        e.controller.speak("שלום"); runCurrent()
        assertEquals(ShamashState.ERROR, e.state)
    }

    // ---- background-job notifies ----

    private class FakePlayer(val playMs: Long = 3_000) : NotifyPlayer {
        val played = mutableListOf<Int>() // audio sizes, in order
        var cancelled = false
        override suspend fun play(audio: ByteArray?, sampleRate: Int) {
            played += audio?.size ?: -1
            try { delay(playMs) } catch (c: kotlinx.coroutines.CancellationException) { cancelled = true; throw c }
        }
    }

    private fun notify(id: Int, text: String = "סיימתי: מצאתי 12 כפילויות") = LinkMessage.Notify(id, 1, text, 16_000, ByteArray(640))

    @Test
    fun notifyWhenIdleIsSpokenOnTheReplyScreenThenAckedAndIdle() = runTest {
        val e = env(notifyPlayer = FakePlayer(), acks = mutableListOf())
        e.controller.onNotify(notify(5)); runCurrent()
        assertEquals(ShamashState.SPEAKING, e.state)
        assertEquals("סיימתי: מצאתי 12 כפילויות", e.controller.model.value.reply)
        assertTrue(e.acks!!.isEmpty()) // not acked before it has been played
        advanceTimeBy(3_500); runCurrent()
        assertEquals(ShamashState.IDLE, e.state)
        assertEquals("סיימתי: מצאתי 12 כפילויות", e.controller.model.value.reply) // text stays
        assertEquals(listOf(5), e.acks)
    }

    @Test
    fun notifyWhileListeningIsQueuedAndPlayedAfterTheTurnEnds() = runTest {
        val e = env(replyProvider = FakeReplyProvider(), notifyPlayer = FakePlayer(), acks = mutableListOf())
        e.controller.onTap(); advanceTimeBy(1_000); runCurrent()
        assertEquals(ShamashState.LISTENING, e.state)
        e.controller.onNotify(notify(1)); runCurrent()
        assertEquals(ShamashState.LISTENING, e.state)
        assertEquals(1, e.controller.pendingNotifies)
        assertTrue(e.acks!!.isEmpty())
        e.controller.onTap(); runCurrent() // stop recording: WORKING, still not spoken
        advanceTimeBy(1_500); runCurrent()
        assertEquals(ShamashState.WORKING, e.state)
        assertEquals(1, e.controller.pendingNotifies)
        advanceTimeBy(30_000); runCurrent() // the turn's reply is spoken, then the notify
        assertEquals(listOf(1), e.acks)
        assertEquals(ShamashState.IDLE, e.state)
        assertEquals("סיימתי: מצאתי 12 כפילויות", e.controller.model.value.reply)
        assertEquals(0, e.controller.pendingNotifies)
    }

    @Test
    fun notifyWhileWorkingWaitsForTheReplyAndItsSpeech() = runTest {
        val player = FakePlayer()
        val e = env(replyProvider = FakeReplyProvider(replyDelayMs = 5_000, audioDelayMs = 2_000), notifyPlayer = player, acks = mutableListOf())
        e.controller.startTextTurn("שלום"); runCurrent()
        assertEquals(ShamashState.WORKING, e.state)
        e.controller.onNotify(notify(2)); runCurrent()
        assertEquals(ShamashState.WORKING, e.state)
        assertTrue(player.played.isEmpty())
        advanceTimeBy(5_500); runCurrent() // reply text arrived, audio about to start
        advanceTimeBy(1_000); runCurrent()
        assertEquals(ShamashState.SPEAKING, e.state)
        assertEquals("היי, מה נשמע", e.controller.model.value.reply) // still the turn's reply, not the notify
        assertTrue(player.played.isEmpty())
        advanceTimeBy(1_500); runCurrent() // reply finished -> idle -> notify starts
        assertEquals(ShamashState.SPEAKING, e.state)
        assertEquals("סיימתי: מצאתי 12 כפילויות", e.controller.model.value.reply)
        assertEquals(1, player.played.size)
        advanceTimeBy(3_500); runCurrent()
        assertEquals(listOf(2), e.acks)
        assertEquals(ShamashState.IDLE, e.state)
    }

    @Test
    fun notifyWhileAnErrorIsShownWaitsUntilTheScreenIsIdle() = runTest {
        val e = env(transcriber = FakeTranscriber(failOpen = true), notifyPlayer = FakePlayer(), acks = mutableListOf())
        e.controller.onTap(); advanceTimeBy(1_000); runCurrent()
        assertEquals(ShamashState.ERROR, e.state)
        e.controller.onNotify(notify(3)); runCurrent()
        assertEquals(ShamashState.ERROR, e.state)
        assertTrue(e.acks!!.isEmpty())
        e.controller.onTap(); runCurrent() // clears the error
        assertEquals(ShamashState.SPEAKING, e.state)
        advanceTimeBy(3_500); runCurrent()
        assertEquals(listOf(3), e.acks)
    }

    @Test
    fun severalNotifiesArePlayedInOrderOneAfterTheOther() = runTest {
        val player = FakePlayer(playMs = 1_000)
        val e = env(notifyPlayer = player, acks = mutableListOf())
        e.controller.onNotify(notify(1, "ראשון")); e.controller.onNotify(notify(2, "שני")); runCurrent()
        assertEquals("ראשון", e.controller.model.value.reply)
        assertEquals(1, e.controller.pendingNotifies)
        advanceTimeBy(1_100); runCurrent()
        assertEquals("שני", e.controller.model.value.reply)
        assertEquals(ShamashState.SPEAKING, e.state)
        advanceTimeBy(1_100); runCurrent()
        assertEquals(ShamashState.IDLE, e.state)
        assertEquals(listOf(1, 2), e.acks)
    }

    @Test
    fun aTapWhileANotifyIsSpokenSilencesItAndAcksIt() = runTest {
        val player = FakePlayer(playMs = 60_000)
        val e = env(notifyPlayer = player, acks = mutableListOf())
        e.controller.onNotify(notify(4)); runCurrent()
        assertEquals(ShamashState.SPEAKING, e.state)
        e.controller.onTap(); runCurrent()
        assertEquals(ShamashState.IDLE, e.state)
        assertTrue(player.cancelled)
        assertEquals(listOf(4), e.acks)
        assertEquals("סיימתי: מצאתי 12 כפילויות", e.controller.model.value.reply)
        advanceTimeBy(70_000); runCurrent()
        assertEquals(ShamashState.IDLE, e.state)
        assertEquals(listOf(4), e.acks) // acked once
    }

    @Test
    fun aResendOfAnAlreadyAckedNotifyIsAckedAgainButNotPlayed() = runTest {
        val player = FakePlayer(playMs = 1_000)
        val e = env(notifyPlayer = player, acks = mutableListOf())
        e.controller.onNotify(notify(9)); runCurrent(); advanceTimeBy(1_500); runCurrent()
        assertEquals(listOf(9), e.acks)
        e.controller.onNotify(notify(9)); runCurrent()
        assertEquals(listOf(9, 9), e.acks)
        assertEquals(1, player.played.size)
        assertEquals(ShamashState.IDLE, e.state)
    }

    @Test
    fun theSameNotifyArrivingTwiceWhileQueuedIsKeptOnce() = runTest {
        val player = FakePlayer(playMs = 1_000)
        val e = env(notifyPlayer = player, acks = mutableListOf())
        e.controller.onTap(); runCurrent() // WORKING while the stream opens
        e.controller.onNotify(notify(7)); e.controller.onNotify(notify(7)); runCurrent()
        assertEquals(1, e.controller.pendingNotifies)
    }

    @Test
    fun anAudioFailureStillAcksAndReturnsToIdle() = runTest {
        val player = object : NotifyPlayer {
            override suspend fun play(audio: ByteArray?, sampleRate: Int) { throw java.io.IOException("no audio device") }
        }
        val e = env(notifyPlayer = player, acks = mutableListOf())
        e.controller.onNotify(notify(6)); runCurrent()
        assertEquals(ShamashState.IDLE, e.state)
        assertEquals(listOf(6), e.acks)
    }

    @Test
    fun notifyWithoutAPlayerIsShownAndAcked() = runTest {
        val e = env(acks = mutableListOf())
        e.controller.onNotify(notify(8)); runCurrent()
        assertEquals(listOf(8), e.acks)
        assertEquals(ShamashState.IDLE, e.state)
    }
}
