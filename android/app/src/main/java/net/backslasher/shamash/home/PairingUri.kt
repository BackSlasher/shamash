package net.backslasher.shamash.home

import java.net.URLDecoder

/** What the pairing QR (or the manual form) carries. [pcClientId] is null for manual entry. */
data class PairingRequest(val homeUrl: String, val pcClientId: String?, val code: String)

object PairingUri {
    private const val PREFIX = "shamash://pair"

    /** Normalises a typed or scanned code: upper case, no spaces or dashes. */
    fun normalizeCode(raw: String): String = raw.filter { !it.isWhitespace() && it != '-' }.uppercase()

    /** `shamash://pair?home=<url>&pc=<clientId>&code=<code>`; null when it is anything else. */
    fun parse(text: String): PairingRequest? {
        val t = text.trim()
        if (!t.startsWith(PREFIX, ignoreCase = true)) return null
        val rest = t.substring(PREFIX.length)
        if (rest.isNotEmpty() && rest[0] != '?' && rest[0] != '/') return null
        val query = rest.substringAfter('?', "").substringBefore('#')
        val params = HashMap<String, String>()
        for (pair in query.split('&')) {
            if (pair.isEmpty()) continue
            val k = pair.substringBefore('=')
            val v = pair.substringAfter('=', "")
            try {
                params[URLDecoder.decode(k, "UTF-8")] = URLDecoder.decode(v, "UTF-8")
            } catch (_: IllegalArgumentException) {
                return null
            }
        }
        return build(params["home"], params["pc"], params["code"])
    }

    /** Validates the fields (also used by the manual form). */
    fun build(home: String?, pc: String?, code: String?): PairingRequest? {
        val h = home?.trim()?.trimEnd('/') ?: return null
        if (!(h.startsWith("https://", true) || h.startsWith("http://", true)) || h.length < 9) return null
        val c = normalizeCode(code.orEmpty())
        if (c.isEmpty()) return null
        return PairingRequest(h, pc?.trim()?.takeIf { it.isNotEmpty() }, c)
    }
}
