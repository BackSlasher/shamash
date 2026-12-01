package net.backslasher.shamash.tts

/**
 * Where the reply audio is, for the screen's auto-scroll. [AudioTrackSink] reports into it; the clip length
 * is unknown while the audio still streams in, so the total is the larger of what has arrived and a
 * per-character estimate until the sink finishes.
 */
object PlaybackProgress {
    @Volatile private var playedMs: (() -> Long)? = null
    @Volatile private var writtenMs = 0L
    @Volatile private var finished = false

    /** A new clip starts; [played] returns the milliseconds heard so far. */
    fun begin(played: () -> Long) { writtenMs = 0; finished = false; playedMs = played }

    fun onWritten(totalMs: Long) { writtenMs = totalMs }

    /** All audio has arrived: [writtenMs] is the clip length. */
    fun onFinished() { finished = true }

    fun clear() { playedMs = null; writtenMs = 0; finished = false }

    /**
     * Fraction 0..1 of the way through the clip. With real playback position: played / total. Without any
     * audio (no sink): [elapsedMs] / [estimateMs].
     */
    fun fraction(estimateMs: Long, elapsedMs: Long): Float {
        val played = playedMs
        if (played == null) return (elapsedMs.toFloat() / estimateMs).coerceIn(0f, 1f)
        val total = if (finished) writtenMs else maxOf(writtenMs, estimateMs)
        return (try { played() } catch (_: Exception) { 0L }).toFloat().div(total.coerceAtLeast(1)).coerceIn(0f, 1f)
    }
}
