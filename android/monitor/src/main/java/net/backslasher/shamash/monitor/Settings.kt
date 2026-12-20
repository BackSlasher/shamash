package net.backslasher.shamash.monitor

import android.content.Context

const val DEFAULT_BASE_URL = "https://shamash.fort.backslasher.net"

class Settings(context: Context) {
    private val prefs = context.applicationContext.getSharedPreferences("monitor", Context.MODE_PRIVATE)

    var certAlias: String?
        get() = prefs.getString("certAlias", null)?.takeIf { it.isNotBlank() }
        set(v) { prefs.edit().putString("certAlias", v).apply() }

    var baseUrl: String
        get() = prefs.getString("baseUrl", null)?.takeIf { it.isNotBlank() } ?: DEFAULT_BASE_URL
        set(v) { prefs.edit().putString("baseUrl", normaliseBaseUrl(v)).apply() }

    companion object {
        fun normaliseBaseUrl(s: String): String {
            var t = s.trim().trimEnd('/')
            if (t.isEmpty()) return DEFAULT_BASE_URL
            if (!t.contains("://")) t = "https://$t"
            return t
        }
    }
}
