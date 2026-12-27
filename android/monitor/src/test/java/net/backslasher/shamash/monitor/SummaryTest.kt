package net.backslasher.shamash.monitor

import java.time.Instant
import java.time.ZoneId
import org.junit.Assert.assertEquals
import org.junit.Test

class SummaryTest {
    private val utc = ZoneId.of("UTC")
    private val now = Instant.parse("2026-12-20T14:10:00Z")

    private fun phone(seen: String = "2026-12-20T14:08:00Z", battery: Int? = 87, charging: Boolean? = true, pc: String? = "up", charge: String? = null) =
        PhoneStatus(name = "Pixel", lastSeenAt = seen, battery = battery, charging = charging, pc = pc, charge = charge)

    private fun pc(
        seen: String? = "2026-12-20T14:09:00Z",
        phone: PhoneStatus? = phone(),
        disc: Int = 0,
        unclean: Int = 0,
        turn: String? = "2026-12-20T14:02:00Z",
    ) = PcStatus(
        name = "DESK", lastSeenAt = seen, lastTurnAt = turn, uncleanExitsToday = unclean,
        today = TodayStats(disconnectAwakeMin = disc),
        phones = listOfNotNull(phone),
    )

    private fun line(p: PcStatus) =
        summarize(FetchResult.Ok(StatusDoc(serverTime = "2026-12-20T14:10:00Z", pcs = listOf(p))), now, utc)

    @Test fun allGood() = assertEquals("Phone ✓ 87% charging · PC ✓ · last turn 14:02", line(pc()))

    @Test fun phoneOffline() =
        assertEquals("Phone offline 2 h · PC ✓ · last turn 14:02", line(pc(phone = phone(seen = "2026-12-20T12:05:00Z"))))

    @Test fun phoneNotCharging() =
        assertEquals("Phone not charging 41% · PC ✓ · last turn 14:02", line(pc(phone = phone(battery = 41, charging = false))))

    @Test fun phoneChargingNotWell() =
        assertEquals(
            "Phone on charger but not charging properly 72% · PC ✓ · last turn 14:02",
            line(pc(phone = phone(battery = 72, charging = true, charge = "charging_not_well"))),
        )

    @Test fun pcOffline() =
        assertEquals("PC offline since 09:12 · Phone ✓ 87% charging", line(pc(seen = "2026-12-20T09:12:00Z")))

    @Test fun pcOfflineYesterday() =
        assertEquals("PC offline since 19 Dec 22:30 · Phone ✓ 87% charging", line(pc(seen = "2026-12-19T22:30:00Z")))

    @Test fun disconnects() =
        assertEquals(
            "PC awake but phone disconnected 7 min today · Phone ✓ 87% charging · PC ✓ · last turn 14:02",
            line(pc(disc = 7)),
        )

    @Test fun smallDisconnectIgnored() = assertEquals("Phone ✓ 87% charging · PC ✓ · last turn 14:02", line(pc(disc = 2)))

    @Test fun fourteenMinutesIsStillOnline() =
        assertEquals("Phone ✓ 87% charging · PC ✓ · last turn 14:02", line(pc(phone = phone(seen = "2026-12-20T13:56:00Z"))))

    @Test fun fifteenMinutesIsOffline() =
        assertEquals("Phone offline 15 min · PC ✓ · last turn 14:02", line(pc(phone = phone(seen = "2026-12-20T13:55:00Z"))))

    @Test fun bothOffline() = assertEquals(
        "Phone offline 5 h · PC offline since 09:12",
        line(pc(seen = "2026-12-20T09:12:00Z", phone = phone(seen = "2026-12-20T09:10:00Z"))),
    )

    @Test fun uncleanExit() =
        assertEquals("PC restarted unexpectedly 2× today · Phone ✓ 87% charging · PC ✓ · last turn 14:02", line(pc(unclean = 2)))

    @Test fun noPhone() = assertEquals("No phone paired · PC ✓ · last turn 14:02", line(pc(phone = null)))

    @Test fun fetchErrors() {
        assertEquals("Can't reach Athena: no internet", summarize(FetchResult.Failed(ErrorKind.NO_INTERNET), now, utc))
        assertEquals("Can't reach Athena: no certificate chosen", summarize(FetchResult.Failed(ErrorKind.NO_CERTIFICATE), now, utc))
        assertEquals("Can't reach Athena: certificate rejected", summarize(FetchResult.Failed(ErrorKind.CERT_REJECTED), now, utc))
        assertEquals("Can't reach Athena: server error", summarize(FetchResult.Failed(ErrorKind.SERVER), now, utc))
    }

    @Test fun agoText() {
        assertEquals("just now", ago(now, now))
        assertEquals("3 min ago", ago(now.minusSeconds(180), now))
        assertEquals("2 h ago", ago(now.minusSeconds(7300), now))
        assertEquals("never", ago(null, now))
    }
}
