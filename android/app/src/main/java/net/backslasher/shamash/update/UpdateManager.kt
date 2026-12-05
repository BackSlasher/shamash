package net.backslasher.shamash.update

import android.util.Log
import java.io.File
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.delay
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asStateFlow
import kotlinx.coroutines.launch
import kotlinx.coroutines.sync.Mutex
import kotlinx.coroutines.sync.withLock

private const val TAG = "Shamash"

/** Everything the manager touches outside itself, so tests can fake it. */
class UpdateDeps(
    val runningVersion: String,
    val runningCode: Long,
    val isDeviceOwner: () -> Boolean,
    val sessionIdle: () -> Boolean,
    val fetchLatest: suspend () -> Release,
    val download: suspend (Release) -> File,
    val inspect: (File) -> ApkInfo?,
    val own: () -> ApkInfo,
    val install: suspend (File, String) -> String?,
    val nowMs: () -> Long,
    val memory: UpdateMemory,
    val gate: UpdateGate = UpdateGate(),
    val log: (String) -> Unit = { Log.i(TAG, it) },
)

/**
 * Self-update under device owner, in the ViewModel scope: checks the feed at start (after [startDelayMs]) and every
 * [checkEveryMs]; downloads a newer version once; installs when [UpdateGate] allows, re-evaluating every
 * [recheckEveryMs] while a downloaded candidate waits. Never throws out of a coroutine.
 */
class UpdateManager(
    private val scope: CoroutineScope,
    private val deps: UpdateDeps,
    private val startDelayMs: Long = 60_000L,
    private val checkEveryMs: Long = 6 * 3_600_000L,
    private val recheckEveryMs: Long = 15 * 60_000L,
) {
    private val _state = MutableStateFlow<UpdateState>(reconcile())
    val state: StateFlow<UpdateState> = _state.asStateFlow()

    private val lock = Mutex()
    private var candidate: Candidate? = null
    private var installFailedFor: String? = null

    private class Candidate(val release: Release, val file: File, val info: ApkInfo)

    private fun log(msg: String) = deps.log("update: $msg")

    private fun set(s: UpdateState) {
        _state.value = s
        log(s.text)
    }

    /** After a restart: the version that was being installed is now running (installed) or is not (failed). */
    private fun reconcile(): UpdateState {
        val m = deps.memory
        val pending = m.pendingVersion
        if (pending != null) {
            val at = m.pendingAtMs
            m.clearPending()
            if (Version.compare(pending, deps.runningVersion) == 0) {
                m.markInstalled(pending, at)
                val s = UpdateState.Installed(pending, at)
                log(s.text)
                return s
            }
            val s = UpdateState.Failed("install of $pending did not complete (running ${deps.runningVersion})")
            log(s.text)
            return s
        }
        val v = m.installedVersion
        if (v != null && Version.compare(v, deps.runningVersion) == 0) return UpdateState.Installed(v, m.installedAtMs)
        return UpdateState.Idle
    }

    fun start() {
        scope.launch {
            delay(startDelayMs)
            var lastCheck = Long.MIN_VALUE
            while (true) {
                try {
                    val now = deps.nowMs()
                    if (candidate == null || now - lastCheck >= checkEveryMs) {
                        lastCheck = now
                        check(force = false)
                    } else {
                        lock.withLock { candidate?.let { evaluate(it, force = false) } }
                    }
                } catch (e: CancellationException) {
                    throw e
                } catch (e: Throwable) {
                    log("failed ${e.message ?: e::class.java.simpleName}")
                }
                delay(if (candidate != null) recheckEveryMs else checkEveryMs)
            }
        }
    }

    /** The maintenance menu: check now, install without waiting for the window. Returns text for the owner. */
    suspend fun updateNow(): String = try {
        check(force = true)
    } catch (e: CancellationException) {
        throw e
    } catch (e: Throwable) {
        val s = UpdateState.Failed(e.message ?: e::class.java.simpleName)
        set(s)
        "Update ${s.text}."
    }

    private suspend fun check(force: Boolean): String = lock.withLock {
        installFailedFor = null
        log("checking feed (running ${deps.runningVersion})")
        val release = try {
            deps.fetchLatest()
        } catch (e: CancellationException) {
            throw e
        } catch (e: Exception) {
            val s = UpdateState.Failed(e.message ?: e::class.java.simpleName)
            set(s)
            return@withLock "Update ${s.text}."
        }
        log("latest is ${release.version}")
        if (!Version.isNewer(release.version, deps.runningVersion)) {
            candidate = null
            if (_state.value is UpdateState.Downloaded || _state.value is UpdateState.Failed) {
                _state.value = deps.memory.installedVersion?.takeIf { Version.compare(it, deps.runningVersion) == 0 }
                    ?.let { UpdateState.Installed(it, deps.memory.installedAtMs) } ?: UpdateState.Idle
            }
            log("up to date")
            return@withLock "Up to date (${deps.runningVersion}); latest is ${release.version}."
        }
        val file = try {
            deps.download(release)
        } catch (e: CancellationException) {
            throw e
        } catch (e: Exception) {
            val s = UpdateState.Failed(e.message ?: e::class.java.simpleName)
            set(s)
            return@withLock "Update ${s.text}."
        }
        val info = deps.inspect(file)
        if (info == null) {
            file.delete()
            val s = UpdateState.Failed("downloaded file is not a Shamash APK")
            set(s)
            return@withLock "Update ${s.text}."
        }
        val c = Candidate(release, file, info)
        deps.memory.firstSeen(release.version, deps.nowMs())
        candidate = c
        log("downloaded ${release.version} (versionCode ${info.versionCode}, ${file.length()} bytes)")
        evaluate(c, force)
    }

    /** Applies the gate to the held candidate; installs when it allows. Callers hold the lock or are the loop. */
    private suspend fun evaluate(c: Candidate, force: Boolean): String {
        if (c.release.version == installFailedFor && !force) {
            return "Install of ${c.release.version} failed earlier; waiting for the next check."
        }
        val now = deps.nowMs()
        val firstSeen = deps.memory.firstSeen(c.release.version, now)
        val hardHours = deps.gate.hardPendingHours(firstSeen, now)
        val decision = deps.gate.decide(
            GateInputs(
                deviceOwner = deps.isDeviceOwner(),
                candidateCode = c.info.versionCode,
                runningCode = deps.runningCode,
                signersMatch = ApkInspector.signersMatch(c.info.signers, deps.own().signers),
                sessionIdle = deps.sessionIdle(),
                firstSeenMs = firstSeen,
            ),
            now, force,
        )
        if (hardHours != null && !decision.permanent) log("hard rule: ${c.release.version} pending $hardHours h")
        if (!decision.allowed) {
            if (decision.permanent) {
                set(UpdateState.Failed(decision.reason))
                return "Update failed: ${decision.reason}."
            }
            val waiting = UpdateState.Downloaded(c.release.version, hardHours)
            if (_state.value != waiting) set(waiting)
            log("waiting: ${decision.reason}")
            return "Downloaded ${c.release.version}; install waits: ${decision.reason}."
        }
        log("installing ${c.release.version}")
        deps.memory.markPending(c.release.version, now)
        val failure = try {
            deps.install(c.file, c.release.version)
        } catch (e: CancellationException) {
            throw e
        } catch (e: Exception) {
            e.message ?: e::class.java.simpleName
        }
        if (failure != null) {
            deps.memory.clearPending()
            installFailedFor = c.release.version
            set(UpdateState.Failed(failure))
            return "Update failed: $failure."
        }
        // Success normally kills this process within seconds; the new version reports "installed" at its start.
        log("install committed for ${c.release.version}")
        return "Installing ${c.release.version}; the app restarts."
    }
}
