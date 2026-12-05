package net.backslasher.shamash.ui

import androidx.compose.foundation.background
import androidx.compose.foundation.border
import androidx.compose.foundation.clickable
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.heightIn
import androidx.compose.foundation.layout.imePadding
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.systemBarsPadding
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.foundation.text.BasicText
import androidx.compose.foundation.text.BasicTextField
import androidx.compose.foundation.text.KeyboardOptions
import androidx.compose.foundation.verticalScroll
import androidx.compose.runtime.Composable
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.graphics.SolidColor
import androidx.compose.ui.text.TextStyle
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.text.input.KeyboardCapitalization
import androidx.compose.ui.text.input.KeyboardType
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp

/** Everything the owner's maintenance menu can do; implemented by MainActivity and the ViewModel. */
interface MaintenanceActions {
    val defaultHomeUrl: String
    val lockTaskActive: Boolean
    val deviceOwner: Boolean
    fun wifi()
    fun scanQr()
    fun pair(homeUrl: String, code: String)
    fun refreshPc()
    fun statusRows(): List<Pair<String, String>>
    fun testSpeaker()
    fun checkUpdates()
    fun androidSettings()
    fun adbState(): String
    fun adbUsbState(): String
    fun adbTurnOn()
    fun adbOpenPairingPage()
    fun unpair()
    fun leaveKiosk()
    fun releaseDeviceOwner()
    fun restartApp()
    fun close()
}

private enum class Page { MENU, PAIR, STATUS, ADB, CONFIRM_UNPAIR, CONFIRM_LEAVE, CONFIRM_RELEASE }

private val Bg = Color(0xFF10131A)
private val ButtonBg = Color(0xFF26324A)
private val Danger = Color(0xFF7A2430)
private val Fg = Color.White
private val Dim = Color(0xFFB0B8C8)

/** Owner-facing (English, LTR), full screen, large buttons. Opened by the three-finger hold, never by a tap. */
@Composable
fun MaintenanceMenu(actions: MaintenanceActions, notice: String?, busy: Boolean, homeUrlHint: String?) {
    var page by remember { mutableStateOf(Page.MENU) }
    androidx.activity.compose.BackHandler {
        if (page == Page.MENU) actions.close() else page = Page.MENU
    }
    Column(
        Modifier.fillMaxSize().background(Bg).systemBarsPadding().imePadding()
            .verticalScroll(rememberScrollState()).padding(24.dp),
        verticalArrangement = Arrangement.spacedBy(14.dp),
    ) {
        Title(
            when (page) {
                Page.MENU -> "Maintenance"
                Page.PAIR -> "Pair with PC"
                Page.STATUS -> "Status"
                Page.ADB -> "Wireless debugging"
                Page.CONFIRM_UNPAIR -> "Unpair?"
                Page.CONFIRM_LEAVE -> "Leave kiosk?"
                Page.CONFIRM_RELEASE -> "Release device owner?"
            },
        )
        if (busy) Body("Working...")
        notice?.let { Body(it, Color(0xFFFFE082)) }
        when (page) {
            Page.MENU -> {
                Btn("Wi-Fi & internet") { actions.wifi() }
                Btn("Pair with PC") { page = Page.PAIR }
                Btn("Refresh PC address") { actions.refreshPc() }
                Btn("Status") { page = Page.STATUS }
                Btn("Test speaker") { actions.testSpeaker() }
                Btn(if (actions.deviceOwner) "Update now" else "Check for updates") { actions.checkUpdates() }
                Btn("Android settings") { actions.androidSettings() }
                Btn("Wireless debugging") { page = Page.ADB }
                Btn("Unpair", Danger) { page = Page.CONFIRM_UNPAIR }
                if (actions.lockTaskActive) Btn("Leave kiosk", Danger) { page = Page.CONFIRM_LEAVE }
                if (actions.deviceOwner) Btn("Release device owner", Danger) { page = Page.CONFIRM_RELEASE }
                Btn("Restart app") { actions.restartApp() }
                Btn("Close") { actions.close() }
            }
            Page.PAIR -> PairPage(actions, homeUrlHint, notice, busy) { page = Page.MENU }
            Page.STATUS -> {
                Btn("Back") { page = Page.MENU }
                val rows = remember { actions.statusRows() }
                for ((k, v) in rows) {
                    Column {
                        Body(k, Dim, 16)
                        Body(v, Fg, 20)
                    }
                }
                Btn("Back") { page = Page.MENU }
            }
            Page.ADB -> {
                // Re-read after each action (the notice changes with it).
                val shown = remember(notice) { actions.adbState() }
                val usb = remember(notice) { actions.adbUsbState() }
                Body("Wireless debugging: $shown")
                Body("USB debugging: $usb")
                Btn("Turn on") { actions.adbTurnOn() }
                Btn("Open pairing page") { actions.adbOpenPairingPage() }
                Btn("Back") { page = Page.MENU }
            }
            Page.CONFIRM_UNPAIR -> {
                Body("The phone forgets its PC and shows \"not connected\" until it is paired again.")
                Btn("Unpair", Danger) { actions.unpair(); page = Page.MENU }
                Btn("Cancel") { page = Page.MENU }
            }
            Page.CONFIRM_LEAVE -> {
                Body("Unlocks the phone until the app is restarted: the home and recents buttons work again.")
                Btn("Leave kiosk", Danger) { actions.leaveKiosk(); page = Page.MENU }
                Btn("Cancel") { page = Page.MENU }
            }
            Page.CONFIRM_RELEASE -> {
                Body("The phone becomes an ordinary app: no HOME on boot, no self-update, lock screen back. Undo: dpm set-device-owner over adb while no account is on the phone.")
                Btn("Release device owner", Danger) { actions.releaseDeviceOwner(); page = Page.MENU }
                Btn("Cancel") { page = Page.MENU }
            }
        }
    }
}

@Composable
private fun PairPage(actions: MaintenanceActions, homeUrlHint: String?, notice: String?, busy: Boolean, back: () -> Unit) {
    var home by remember { mutableStateOf(homeUrlHint?.takeIf { it.isNotBlank() } ?: actions.defaultHomeUrl) }
    var code by remember { mutableStateOf("") }
    // A successful pairing used the code up: clear it (the URL stays for the next phone).
    LaunchedEffect(notice, busy) { if (!busy && notice?.startsWith("Paired with") == true) code = "" }
    Body("On the PC: tray icon, \"Pair phone...\". Then scan the QR code, or type the home server address and the code shown under it.")
    Btn("Scan QR code") { actions.scanQr() }
    Body("Or enter it by hand", Dim, 16)
    Field("Home server URL", home, KeyboardType.Uri, KeyboardCapitalization.None) { home = it }
    Field("Code", code, KeyboardType.Ascii, KeyboardCapitalization.Characters) { code = it }
    Btn("Pair") { actions.pair(home, code) }
    Btn("Back") { back() }
}

@Composable
private fun Title(text: String) =
    BasicText(text, style = TextStyle(color = Fg, fontSize = 34.sp, fontWeight = FontWeight.Bold))

@Composable
private fun Body(text: String, color: Color = Fg, size: Int = 20) =
    BasicText(text, style = TextStyle(color = color, fontSize = size.sp, lineHeight = (size * 1.3f).sp))

@Composable
private fun Btn(label: String, color: Color = ButtonBg, onClick: () -> Unit) {
    Box(
        Modifier.fillMaxWidth().heightIn(min = 64.dp).background(color, RoundedCornerShape(12.dp))
            .clickable(onClick = onClick).padding(horizontal = 20.dp, vertical = 14.dp),
        contentAlignment = Alignment.CenterStart,
    ) {
        BasicText(label, style = TextStyle(color = Fg, fontSize = 24.sp, fontWeight = FontWeight.Medium))
    }
}

@Composable
private fun Field(
    label: String, value: String, type: KeyboardType, caps: KeyboardCapitalization, onChange: (String) -> Unit,
) {
    Column(verticalArrangement = Arrangement.spacedBy(4.dp)) {
        Body(label, Dim, 16)
        BasicTextField(
            value = value,
            onValueChange = onChange,
            singleLine = true,
            textStyle = TextStyle(color = Fg, fontSize = 22.sp),
            cursorBrush = SolidColor(Fg),
            keyboardOptions = KeyboardOptions(keyboardType = type, capitalization = caps, autoCorrectEnabled = false),
            modifier = Modifier.fillMaxWidth().heightIn(min = 56.dp)
                .border(2.dp, Dim, RoundedCornerShape(10.dp)).padding(14.dp),
        )
    }
}
