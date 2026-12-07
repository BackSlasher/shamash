package net.backslasher.shamash.link

import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.CoroutineDispatcher
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.NonCancellable
import kotlinx.coroutines.awaitCancellation
import kotlinx.coroutines.coroutineScope
import kotlinx.coroutines.delay
import kotlinx.coroutines.launch
import kotlinx.coroutines.withContext
import net.backslasher.shamash.tts.AudioTrackSink
import net.backslasher.shamash.tts.PcmSink

/** Plays the audio of a notify. Returns when it is over; cancelling the coroutine silences it at once. */
interface NotifyPlayer {
    suspend fun play(audio: ByteArray?, sampleRate: Int)
}

/** Production player: the PC's PCM goes straight to a [PcmSink]; without audio the text just stays on screen for a while. */
class SinkNotifyPlayer(
    private val sinkFactory: (sampleRate: Int) -> PcmSink = { AudioTrackSink(it) },
    private val ioDispatcher: CoroutineDispatcher = Dispatchers.IO,
    /** How long the text stays when there is no audio. */
    private val textOnlyMs: Long = 8_000L,
) : NotifyPlayer {
    override suspend fun play(audio: ByteArray?, sampleRate: Int) {
        if (audio == null || audio.size < 2) {
            delay(textOnlyMs)
            return
        }
        val sink = sinkFactory(sampleRate)
        val done = java.util.concurrent.atomic.AtomicBoolean(false)
        coroutineScope {
            // Blocking writes cannot see cancellation: a watcher silences the sink.
            val watcher = launch {
                try {
                    awaitCancellation()
                } catch (c: CancellationException) {
                    if (!done.get()) sink.stopNow()
                    throw c
                }
            }
            try {
                withContext(ioDispatcher) {
                    var off = 0
                    val even = audio.size and 1.inv()
                    while (off < even) {
                        val n = minOf(8192, even - off)
                        sink.write(audio, off, n)
                        off += n
                    }
                    sink.finish()
                }
            } finally {
                done.set(true)
                withContext(NonCancellable) { sink.release() }
                watcher.cancel()
            }
        }
    }
}
