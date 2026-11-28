package net.backslasher.shamash.home

import android.content.Context
import android.net.ConnectivityManager
import android.net.NetworkCapabilities
import android.net.wifi.WifiInfo

/** The connected Wi-Fi's SSID when Android lets the app read it (it needs the location permission). */
object WifiName {
    fun read(context: Context): String? = try {
        val cm = context.getSystemService(ConnectivityManager::class.java)
        val caps = cm?.getNetworkCapabilities(cm.activeNetwork)
        val info = caps?.transportInfo as? WifiInfo
        info?.ssid?.trim('"')?.takeIf { it.isNotBlank() && it != "<unknown ssid>" }
    } catch (_: Exception) {
        null
    }
}
