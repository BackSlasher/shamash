package net.backslasher.shamash.home

import java.io.File
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Rule
import org.junit.Test
import org.junit.rules.TemporaryFolder

class SampleQueueTest {
    @get:Rule val tmp = TemporaryFolder()
    private val f get() = File(tmp.root, "samples.jsonl")
    private fun line(i: Int) = """{"at":"t$i"}"""

    @Test fun capDropsTheOldest() {
        val q = SampleQueue(f, cap = 5)
        repeat(8) { q.append(line(it)) }
        assertEquals(5, q.size)
        assertEquals(listOf(line(3), line(4)), q.peek(2))
        assertEquals(5, f.readLines().size)
    }

    @Test fun survivesARestartAndSkipsCorruptLines() {
        f.writeText(line(1) + "\nnot json\n\n" + line(2) + "\n[1,2]\n{\"at\":\n")
        val q = SampleQueue(f)
        assertEquals(listOf(line(1), line(2)), q.peek(10))
        q.append(line(3))
        assertEquals(listOf(line(1), line(2), line(3)), SampleQueue(f).peek(10))
    }

    @Test fun removeFirstPersists() {
        val q = SampleQueue(f)
        repeat(4) { q.append(line(it)) }
        q.removeFirst(3)
        assertEquals(listOf(line(3)), SampleQueue(f).peek(10))
        assertFalse(q.append("garbage"))
        assertTrue(q.size == 1)
    }

    @Test fun capAppliesOnLoad() {
        f.writeText((0 until 10).joinToString("") { line(it) + "\n" })
        assertEquals(listOf(line(7), line(8), line(9)), SampleQueue(f, cap = 3).peek(10))
    }
}
