package net.backslasher.shamash.update

/** Dotted version names compared numerically (`0.1.31` < `0.1.32` < `0.2.0`); never throws. */
object Version {
    /** `v0.2.0` -> [0, 2, 0]. A part keeps its leading digits (`3+sha` -> 3); a part without any counts as 0. */
    fun parse(name: String): List<Long> =
        name.trim().removePrefix("v").removePrefix("V").split('.').map { part ->
            part.takeWhile { it in '0'..'9' }.take(15).toLongOrNull() ?: 0L
        }

    fun compare(a: String, b: String): Int {
        val x = parse(a)
        val y = parse(b)
        for (i in 0 until maxOf(x.size, y.size)) {
            val c = (x.getOrElse(i) { 0L }).compareTo(y.getOrElse(i) { 0L })
            if (c != 0) return c
        }
        return 0
    }

    fun isNewer(candidate: String, running: String) = compare(candidate, running) > 0

    /** Plain `1.2.3` only: the version goes into a file name, so nothing else is accepted from the feed. */
    fun isSafe(name: String) = Regex("""\d{1,6}(\.\d{1,6}){0,3}""").matches(name)
}
