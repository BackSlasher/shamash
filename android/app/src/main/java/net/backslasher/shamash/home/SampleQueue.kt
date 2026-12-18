package net.backslasher.shamash.home

import java.io.File
import kotlinx.serialization.json.Json
import kotlinx.serialization.json.JsonObject

/**
 * `filesDir/samples.jsonl`: one JSON object per line, oldest first, capped at [cap] lines (the oldest are dropped).
 * Corrupt lines are skipped on load. Thread-safe; survives restarts. A line leaves the file only through [removeFirst].
 */
class SampleQueue(private val file: File, private val cap: Int = 20160) {
    private val lock = Any()
    private val lines: ArrayDeque<String> by lazy { ArrayDeque<String>().also { load(it) } }

    /** Loads the file on first use (off the main thread: callers use Dispatchers.IO). */
    private fun load(lines: ArrayDeque<String>) {
        run {
            val before: Int
            try {
                val all = if (file.exists()) file.readLines() else emptyList()
                before = all.size
                all.filter(::valid).forEach { lines.addLast(it) }
                var trimmed = false
                while (lines.size > cap) { lines.removeFirst(); trimmed = true }
                if (trimmed || lines.size != before) rewrite(lines)
            } catch (_: Exception) {
                lines.clear()
            }
        }
    }

    val size: Int get() = synchronized(lock) { lines.size }

    /** Adds one sample (a single-line JSON object); false if it is not one. */
    fun append(line: String): Boolean = synchronized(lock) {
        if (!valid(line)) return false
        lines.addLast(line)
        if (lines.size > cap) {
            while (lines.size > cap) lines.removeFirst()
            rewrite()
        } else {
            try { file.appendText(line + "\n") } catch (_: Exception) { }
        }
        true
    }

    /** The oldest [max] lines, not removed. */
    fun peek(max: Int): List<String> = synchronized(lock) { lines.take(max) }

    /** Removes the oldest [n] lines (after the server accepted them). */
    fun removeFirst(n: Int) = synchronized(lock) {
        repeat(minOf(n, lines.size)) { lines.removeFirst() }
        rewrite()
    }

    private fun rewrite(lines: Collection<String> = this.lines) {
        try {
            val tmp = File(file.path + ".tmp")
            tmp.writeText(lines.joinToString("") { it + "\n" })
            if (!tmp.renameTo(file)) { file.writeText(lines.joinToString("") { it + "\n" }); tmp.delete() }
        } catch (_: Exception) { }
    }

    private fun valid(line: String): Boolean = line.isNotBlank() && !line.contains('\n') && try {
        Json.parseToJsonElement(line) is JsonObject
    } catch (_: Exception) {
        false
    }
}
