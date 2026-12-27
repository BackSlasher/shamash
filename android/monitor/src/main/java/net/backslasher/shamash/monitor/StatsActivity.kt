package net.backslasher.shamash.monitor

import android.Manifest
import android.content.Intent
import android.content.pm.PackageManager
import android.net.Uri
import android.os.Bundle
import android.security.KeyChain
import androidx.activity.ComponentActivity
import androidx.activity.compose.rememberLauncherForActivityResult
import androidx.activity.compose.setContent
import androidx.activity.result.contract.ActivityResultContracts
import androidx.compose.foundation.background
import androidx.compose.foundation.clickable
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.statusBarsPadding
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.foundation.text.BasicTextField
import androidx.compose.foundation.text.KeyboardOptions
import androidx.compose.foundation.verticalScroll
import androidx.compose.runtime.Composable
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.setValue
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.clip
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.text.TextStyle
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.text.input.KeyboardType
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import androidx.compose.foundation.text.BasicText
import androidx.core.content.ContextCompat
import androidx.lifecycle.compose.collectAsStateWithLifecycle
import androidx.lifecycle.lifecycleScope
import java.time.Instant
import java.time.ZoneId
import kotlinx.coroutines.launch

private val Red = Color(0xFFC62828)
private val Ink = Color(0xFF111111)
private val Muted = Color(0xFF555555)
private val Good = Color(0xFF1B5E20)

class StatsActivity : ComponentActivity() {
    private val settings by lazy { Settings(this) }

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        setContent {
            val snap by StatusRepo.state.collectAsStateWithLifecycle()
            val notifLauncher = rememberLauncherForActivityResult(ActivityResultContracts.RequestPermission()) {
                MonitorService.start(this, refreshNow = true)
            }
            LaunchedEffect(Unit) {
                if (settings.certAlias == null) chooseCertificate()
                if (checkSelfPermission(Manifest.permission.POST_NOTIFICATIONS) != PackageManager.PERMISSION_GRANTED) {
                    notifLauncher.launch(Manifest.permission.POST_NOTIFICATIONS)
                } else {
                    MonitorService.start(this@StatsActivity, refreshNow = true)
                }
            }
            var baseUrl by remember { mutableStateOf(settings.baseUrl) }
            Column(
                Modifier.fillMaxSize().background(Color.White).statusBarsPadding()
                    .verticalScroll(rememberScrollState()).padding(16.dp),
                verticalArrangement = Arrangement.spacedBy(10.dp),
            ) {
                Text("Shamash", 30, bold = true, color = Red)
                val now = Instant.now()
                Text(
                    when {
                        snap.loading -> "Updating…"
                        snap.at != null -> "Last updated " + clock(snap.at!!, now, ZoneId.systemDefault())
                        else -> "Not updated yet"
                    },
                    16, color = Muted,
                )
                Row(horizontalArrangement = Arrangement.spacedBy(10.dp)) {
                    Btn("Refresh") { MonitorService.start(this@StatsActivity, refreshNow = true) }
                    Btn("Open web UI") {
                        startActivity(Intent(Intent.ACTION_VIEW, Uri.parse(settings.baseUrl + "/")))
                    }
                }
                when (val r = snap.result) {
                    null -> {}
                    is FetchResult.Failed -> {
                        Text("Can't reach Athena", 22, bold = true, color = Red)
                        Text(r.kind.plain, 18)
                        if (!r.detail.isNullOrBlank()) Text("Detail: ${r.detail}", 14, color = Muted)
                    }
                    is FetchResult.Ok -> {
                        val ref = referenceTime(r.status, now)
                        if (r.status.pcs.isEmpty()) Text("No PC is registered yet.", 18)
                        r.status.pcs.forEach { PcCard(it, ref) }
                    }
                }
                Text("Settings", 20, bold = true)
                Text("Server address", 14, color = Muted)
                BasicTextField(
                    value = baseUrl,
                    onValueChange = { baseUrl = it; settings.baseUrl = it },
                    singleLine = true,
                    textStyle = TextStyle(fontSize = 16.sp, color = Ink),
                    keyboardOptions = KeyboardOptions(keyboardType = KeyboardType.Uri),
                    modifier = Modifier.fillMaxWidth().clip(RoundedCornerShape(6.dp))
                        .background(Color(0xFFEEEEEE)).padding(10.dp),
                )
                Text("Certificate: " + (settings.certAlias ?: "none chosen"), 14, color = Muted)
                Btn("Choose certificate") { chooseCertificate() }
            }
        }
    }

    private fun chooseCertificate() {
        val host = Uri.parse(settings.baseUrl).host
        KeyChain.choosePrivateKeyAlias(this, { alias ->
            if (alias != null) {
                settings.certAlias = alias
                lifecycleScope.launch { MonitorService.start(this@StatsActivity, refreshNow = true) }
            }
        }, null, null, host, -1, null)
    }
}

@Composable
private fun Text(s: String, size: Int = 18, bold: Boolean = false, color: Color = Ink) {
    BasicText(s, style = TextStyle(fontSize = size.sp, color = color, fontWeight = if (bold) FontWeight.Bold else FontWeight.Normal))
}

@Composable
private fun Btn(label: String, onClick: () -> Unit) {
    Box(Modifier.clip(RoundedCornerShape(8.dp)).background(Red).clickable(onClick = onClick).padding(horizontal = 18.dp, vertical = 12.dp)) {
        BasicText(label, style = TextStyle(fontSize = 18.sp, color = Color.White, fontWeight = FontWeight.Bold))
    }
}

@Composable
private fun Row2(k: String, v: String?) {
    Row(Modifier.fillMaxWidth(), horizontalArrangement = Arrangement.SpaceBetween) {
        Text(k, 18, color = Muted)
        Text(v ?: "—", 18, bold = true)
    }
}

private fun errText(e: DeviceError?): String? =
    e?.let { listOfNotNull(it.stage, it.message).joinToString(": ").ifBlank { null } }

@Composable
private fun PcCard(pc: PcStatus, now: Instant) {
    val zone = ZoneId.systemDefault()
    val seen = parseInstant(pc.lastSeenAt)
    val off = isOffline(seen, now)
    Column(
        Modifier.fillMaxWidth().clip(RoundedCornerShape(10.dp)).background(Color(0xFFF5F5F5)).padding(14.dp),
        verticalArrangement = Arrangement.spacedBy(6.dp),
    ) {
        Text("PC " + (pc.name ?: "?"), 24, bold = true)
        Text(
            (if (off) "Offline" else "Online") + ", last seen " + ago(seen, now),
            20, bold = true, color = if (off) Red else Good,
        )
        Row2("Version", pc.version)
        Row2("Health", pc.health)
        Row2("Update", pc.update)
        Row2("Turns today", pc.turnsToday?.toString())
        Row2("Last turn", parseInstant(pc.lastTurnAt)?.let { clock(it, now, zone) })
        Row2("Unclean exits today", pc.uncleanExitsToday?.toString())
        Row2("Last error", errText(pc.lastError) ?: "none")
        pc.today?.let { t ->
            Text("Today", 20, bold = true)
            Row2("PC awake", t.pcAwakeMin?.let { "$it min" })
            Row2("Phone up", t.phoneUpMin?.let { "$it min" })
            Row2("Linked", t.linkedMin?.let { "$it min" })
            Row2("Disconnected while awake", t.disconnectAwakeMin?.let { "$it min" })
            t.disconnects.forEach { d ->
                val s = parseInstant(d.start); val e = parseInstant(d.end)
                Text(
                    "• " + (s?.let { clock(it, now, zone) } ?: "?") + " – " + (e?.let { clock(it, now, zone) } ?: "now") +
                        " (${d.minutes ?: "?"} min)" + (d.pcError?.let { " $it" } ?: ""),
                    16,
                )
            }
        }
        pc.phones.forEach { ph ->
            val pseen = parseInstant(ph.lastSeenAt)
            val poff = isOffline(pseen, now)
            Text("Phone " + (ph.name ?: "?"), 22, bold = true)
            Text(
                (if (poff) "Offline" else "Online") + ", last seen " + ago(pseen, now),
                20, bold = true, color = if (poff) Red else Good,
            )
            Row2(
                "Battery",
                ph.battery?.let { "$it%" + when (ph.charging) { true -> if (ph.charge == "charging_not_well") ", on charger but not charging properly" else ", charging"; false -> ", not charging"; null -> "" } },
            )
            Row2("Version", ph.version)
            Row2("Update", ph.update)
            Row2("Link to PC", when (ph.pc) { "up" -> "up"; "down" -> "down"; "unpaired" -> "not paired"; else -> null })
            Row2("Screen", ph.screen)
            Row2("Last error", errText(ph.lastError) ?: "none")
        }
    }
}
