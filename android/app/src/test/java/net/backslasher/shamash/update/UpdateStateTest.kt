package net.backslasher.shamash.update

import org.junit.Assert.assertEquals
import org.junit.Test

class UpdateStateTest {
    @Test fun texts() {
        assertEquals("idle", UpdateState.Idle.text)
        assertEquals("downloaded 0.1.32", UpdateState.Downloaded("0.1.32").text)
        assertEquals("installed 0.1.32 at 2026-12-06T01:15:00Z", UpdateState.Installed("0.1.32", 1796519700000L).text)
        assertEquals("failed signer mismatch", UpdateState.Failed("signer mismatch").text)
    }
}
