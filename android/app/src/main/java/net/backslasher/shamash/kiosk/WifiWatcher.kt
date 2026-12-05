package net.backslasher.shamash.kiosk

import android.content.Context
import android.net.ConnectivityManager
import android.net.Network
import android.net.NetworkCapabilities
import android.net.NetworkRequest

/**
 * Re-asserts wireless debugging when Wi-Fi connects. At boot the app starts before Wi-Fi is up and Android reverts
 * `adb_wifi_enabled` while there is no Wi-Fi, so the write at start is not enough. One call per connectivity event
 * (a network becoming available, or becoming validated); no polling.
 */
class WifiWatcher(private val context: Context) {
    private var callback: ConnectivityManager.NetworkCallback? = null
    private val validated = HashSet<Network>()

    @Synchronized
    fun start() {
        if (callback != null) return
        val cm = context.getSystemService(ConnectivityManager::class.java) ?: return
        val cb = object : ConnectivityManager.NetworkCallback() {
            override fun onAvailable(network: Network) {
                AdbKeeper.ensureOn(context, "wifi connected")
            }

            override fun onCapabilitiesChanged(network: Network, caps: NetworkCapabilities) {
                val ok = caps.hasCapability(NetworkCapabilities.NET_CAPABILITY_VALIDATED)
                val first = synchronized(validated) { if (ok) validated.add(network) else { validated.remove(network); false } }
                if (first) AdbKeeper.ensureOn(context, "wifi connected")
            }

            override fun onLost(network: Network) {
                synchronized(validated) { validated.remove(network) }
            }
        }
        val request = NetworkRequest.Builder().addTransportType(NetworkCapabilities.TRANSPORT_WIFI).build()
        try {
            cm.registerNetworkCallback(request, cb)
            callback = cb
        } catch (e: Exception) {
            android.util.Log.w("Shamash", "adb: could not watch Wi-Fi: ${e.javaClass.simpleName}: ${e.message}")
        }
    }

    @Synchronized
    fun stop() {
        val cb = callback ?: return
        callback = null
        runCatching { context.getSystemService(ConnectivityManager::class.java)?.unregisterNetworkCallback(cb) }
        synchronized(validated) { validated.clear() }
    }
}
