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

    /** Wi-Fi connectivity, SSID when readable and the phone's IPv4 on it. Needs only ACCESS_NETWORK_STATE. */
    fun status(context: Context): WifiStatus = try {
        val cm = context.getSystemService(ConnectivityManager::class.java)
        val net = cm?.activeNetwork
        val caps = net?.let { cm.getNetworkCapabilities(it) }
        if (caps == null || !caps.hasTransport(NetworkCapabilities.TRANSPORT_WIFI)) {
            WifiStatus(false, null, null)
        } else {
            val ip = cm.getLinkProperties(net)?.linkAddresses
                ?.map { it.address }?.firstOrNull { it is java.net.Inet4Address }?.hostAddress
            WifiStatus(true, read(context), ip)
        }
    } catch (_: Exception) {
        WifiStatus(false, null, null)
    }
}
