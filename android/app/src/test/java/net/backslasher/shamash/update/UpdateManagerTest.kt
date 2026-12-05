package net.backslasher.shamash.update

import java.io.File
import java.time.ZoneId
import java.time.ZonedDateTime
import kotlinx.coroutines.test.TestScope
import kotlinx.coroutines.test.runTest
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test

private class FakeMemory : UpdateMemory {
    override var pendingVersion: String? = null
    override var pendingAtMs = 0L
    override var installedVersion: String? = null
    override var installedAtMs = 0L
    override fun markPending(version: String, atMs: Long) { pendingVersion = version; pendingAtMs = atMs }
    override fun clearPending() { pendingVersion = null; pendingAtMs = 0L }
    override fun markInstalled(version: String, atMs: Long) { installedVersion = version; installedAtMs = atMs }
    private var seen: Pair<String, Long>? = null
    override fun firstSeen(version: String, nowMs: Long): Long {
        seen?.takeIf { it.first == version }?.let { return it.second }
        seen = version to nowMs
        return nowMs
    }
}

class UpdateManagerTest {
    private val zone = ZoneId.of("Asia/Jerusalem")
    private fun at(h: Int) = ZonedDateTime.of(2026, 12, 6, h, 0, 0, 0, zone).toInstant().toEpochMilli()
    private val mine = setOf("aa")

    private class Env(
        var owner: Boolean = true, var idle: Boolean = true, var now: Long, var feed: () -> Release,
        var candidate: ApkInfo, var installResult: String? = null,
    ) {
        val memory = FakeMemory()
        val installs = mutableListOf<String>()
        var downloads = 0
        val logs = mutableListOf<String>()
        val file = File.createTempFile("shamash-test", ".apk").also { it.writeText("x"); it.deleteOnExit() }
    }

    private fun manager(scope: TestScope, e: Env, running: String = "0.1.31", code: Long = 31) = UpdateManager(
        scope = scope.backgroundScope,
        deps = UpdateDeps(
            runningVersion = running, runningCode = code,
            isDeviceOwner = { e.owner }, sessionIdle = { e.idle },
            fetchLatest = { e.feed() },
            download = { e.downloads++; e.file },
            inspect = { e.candidate }, own = { ApkInfo(code, mine) },
            install = { _, v -> e.installs += v; e.installResult },
            nowMs = { e.now }, memory = e.memory, gate = UpdateGate { zone }, log = { e.logs += it },
        ),
    )

    private fun env(now: Long, version: String = "0.1.32", info: ApkInfo = ApkInfo(32, mine)) =
        Env(now = now, feed = { Release(version, "https://x/$version.apk") }, candidate = info)

    @Test fun upToDateDoesNothing() = runTest {
        val e = env(at(4), version = "0.1.31")
        val r = manager(this, e).updateNow()
        assertTrue(r, r.startsWith("Up to date"))
        assertEquals(0, e.downloads); assertTrue(e.installs.isEmpty())
        assertTrue(e.logs.all { it.startsWith("update: ") })
    }

    @Test fun menuInstallsOutsideTheWindow() = runTest {
        val e = env(at(14))
        val m = manager(this, e)
        assertTrue(m.updateNow().startsWith("Installing 0.1.32"))
        assertEquals(listOf("0.1.32"), e.installs)
        assertEquals("0.1.32", e.memory.pendingVersion)
    }

    @Test fun scheduledCheckWaitsOutsideTheWindowThenInstalls() = runTest {
        val e = env(at(14))
        val m = manager(this, e)
        m.start()
        testScheduler.advanceTimeBy(61_000); testScheduler.runCurrent()
        assertEquals(UpdateState.Downloaded("0.1.32"), m.state.value)
        assertTrue(e.installs.isEmpty())
        assertEquals(1, e.downloads)
        e.now = at(3) + 60_000 // the night window opens; the 15 minute re-check picks it up
        testScheduler.advanceTimeBy(15 * 60_000); testScheduler.runCurrent()
        assertEquals(listOf("0.1.32"), e.installs)
        assertEquals(1, e.downloads) // one download per version
    }

    @Test fun candidateOlderThan48hInstallsOutsideTheWindowWhenIdle() = runTest {
        val e = env(at(14)).also { it.idle = false }
        val m = manager(this, e)
        m.start()
        testScheduler.advanceTimeBy(61_000); testScheduler.runCurrent()
        assertEquals(UpdateState.Downloaded("0.1.32"), m.state.value)
        e.now += 49 * 3_600_000L // 13:00 two days later, not in the window
        testScheduler.advanceTimeBy(15 * 60_000); testScheduler.runCurrent()
        assertTrue(e.installs.isEmpty()) // old enough but a session is in progress
        assertEquals("downloaded 0.1.32 (pending 49 h, installing when idle)", m.state.value.text)
        assertTrue(e.logs.contains("update: hard rule: 0.1.32 pending 49 h"))
        e.idle = true
        testScheduler.advanceTimeBy(15 * 60_000); testScheduler.runCurrent()
        assertEquals(listOf("0.1.32"), e.installs)
    }

    @Test fun busySessionBlocksEvenTheMenu() = runTest {
        val e = env(at(4)).also { it.idle = false }
        val m = manager(this, e)
        assertTrue(m.updateNow().contains("a session is in progress"))
        assertTrue(e.installs.isEmpty())
        assertEquals(UpdateState.Downloaded("0.1.32"), m.state.value)
    }

    @Test fun signerMismatchIsRefused() = runTest {
        val e = env(at(4), info = ApkInfo(32, setOf("bb")))
        val m = manager(this, e)
        m.updateNow()
        assertTrue(e.installs.isEmpty())
        assertEquals(UpdateState.Failed("signer mismatch"), m.state.value)
        assertTrue(e.logs.contains("update: failed signer mismatch"))
    }

    @Test fun notDeviceOwnerNeverInstalls() = runTest {
        val e = env(at(4)).also { it.owner = false }
        val m = manager(this, e)
        m.updateNow()
        assertTrue(e.installs.isEmpty())
        assertEquals(UpdateState.Failed("not device owner"), m.state.value)
    }

    @Test fun sameVersionCodeIsNotInstalled() = runTest {
        val e = env(at(4), info = ApkInfo(31, mine))
        manager(this, e).updateNow()
        assertTrue(e.installs.isEmpty())
    }

    @Test fun unreachableFeedIsAStateNotAnException() = runTest {
        val e = env(at(4)).also { it.feed = { throw UpdateException("GitHub refused (HTTP 403, rate limited?)") } }
        val m = manager(this, e)
        val r = m.updateNow()
        assertEquals("Update failed GitHub refused (HTTP 403, rate limited?).", r)
        assertTrue(m.state.value is UpdateState.Failed)
        val e2 = env(at(4)).also { it.feed = { error("boom") } }
        assertTrue(manager(this, e2).updateNow().contains("boom"))
    }

    @Test fun installFailureIsReported() = runTest {
        val e = env(at(4)).also { it.installResult = "needs user action (not device owner)" }
        val m = manager(this, e)
        m.updateNow()
        assertEquals(UpdateState.Failed("needs user action (not device owner)"), m.state.value)
        assertEquals(null, e.memory.pendingVersion)
    }

    @Test fun newVersionReportsInstalledAfterRestart() = runTest {
        val e = env(at(4), version = "0.1.32")
        e.memory.markPending("0.1.32", 1796519700000L)
        val m = manager(this, e, running = "0.1.32", code = 32)
        assertEquals("installed 0.1.32 at 2026-12-06T01:15:00Z", m.state.value.text)
        assertEquals(null, e.memory.pendingVersion)
        // and it keeps saying so on the next start
        assertEquals("installed 0.1.32 at 2026-12-06T01:15:00Z", manager(this, e, running = "0.1.32", code = 32).state.value.text)
        // until a newer version shows up
        assertEquals("idle", manager(this, e, running = "0.1.33", code = 33).state.value.text)
    }

    @Test fun pendingThatDidNotTakeEffectIsFailed() = runTest {
        val e = env(at(4))
        e.memory.markPending("0.1.32", 1L)
        val m = manager(this, e, running = "0.1.31")
        assertTrue(m.state.value.text.startsWith("failed install of 0.1.32 did not complete"))
        assertFalse(e.memory.pendingVersion != null)
    }
}
