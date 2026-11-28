package net.backslasher.shamash.link

import android.util.Log
import java.security.MessageDigest
import java.security.SecureRandom
import java.security.cert.CertificateException
import java.security.cert.X509Certificate
import javax.net.ssl.SSLContext
import javax.net.ssl.X509TrustManager
import okhttp3.OkHttpClient

private const val TAG = "Shamash"

/** How the phone decides whether to trust the PC's self-signed certificate. */
sealed interface TlsPolicy {
    /** Exactly one leaf certificate: its SHA-256 (lowercase hex over the DER) equals [sha256Hex]. */
    data class Pinned(val sha256Hex: String) : TlsPolicy

    /** Debug builds only, when no pin was given: any certificate. */
    data object TrustAny : TlsPolicy

    /** Platform defaults (plain `ws://` in tests). */
    data object Platform : TlsPolicy
}

/** Accepts a chain only if its leaf is the pinned certificate; no CA, no hostname. */
class PinnedTrustManager(pinHex: String) : X509TrustManager {
    private val pin = pinHex.trim().lowercase().replace(":", "")

    override fun checkServerTrusted(chain: Array<out X509Certificate>?, authType: String?) {
        if (chain.isNullOrEmpty()) throw CertificateException("Empty certificate chain")
        val actual = fingerprint(chain[0])
        if (actual != pin) throw CertificateException("Certificate does not match the pinned fingerprint")
    }

    override fun checkClientTrusted(chain: Array<out X509Certificate>?, authType: String?) {
        throw CertificateException("Client certificates are not used")
    }

    override fun getAcceptedIssuers(): Array<X509Certificate> = emptyArray()

    companion object {
        fun fingerprint(cert: X509Certificate): String =
            MessageDigest.getInstance("SHA-256").digest(cert.encoded).joinToString("") { "%02x".format(it) }
    }
}

private object TrustAnyManager : X509TrustManager {
    override fun checkServerTrusted(chain: Array<out X509Certificate>?, authType: String?) = Unit
    override fun checkClientTrusted(chain: Array<out X509Certificate>?, authType: String?) = Unit
    override fun getAcceptedIssuers(): Array<X509Certificate> = emptyArray()
}

/** Where one turn connects: the addresses to try in order, the token for the `hello`, and the trust rule. */
data class LinkEndpoint(val urls: List<String>, val token: String, val tls: TlsPolicy)

/** Returns [base] configured for [policy]; the pin replaces the hostname check. */
fun OkHttpClient.withTlsPolicy(policy: TlsPolicy): OkHttpClient {
    val tm: X509TrustManager = when (policy) {
        TlsPolicy.Platform -> return this
        is TlsPolicy.Pinned -> PinnedTrustManager(policy.sha256Hex)
        TlsPolicy.TrustAny -> {
            Log.w(TAG, "link: WARNING debug build trusts ANY certificate (no -PpcLinkPin given)")
            TrustAnyManager
        }
    }
    val ctx = SSLContext.getInstance("TLS").apply { init(null, arrayOf(tm), SecureRandom()) }
    return newBuilder()
        .sslSocketFactory(ctx.socketFactory, tm)
        .hostnameVerifier { _, _ -> true }
        .build()
}

/** Which way a turn goes, resolved per press (override > paired > standalone build > unpaired). */
sealed interface LinkMode {
    data class Override(val endpoint: LinkEndpoint) : LinkMode
    /** Paired; [endpoint] is null while no PC record is cached yet (no turn can start). */
    data class Paired(val endpoint: LinkEndpoint?) : LinkMode
    data object Standalone : LinkMode
    data object Unpaired : LinkMode

    companion object {
        fun resolve(
            debugUrl: String?,
            debugToken: String,
            debugPin: String,
            debugBuild: Boolean,
            pairing: net.backslasher.shamash.home.Pairing?,
            standaloneBuild: Boolean,
        ): LinkMode {
            if (debugBuild && !debugUrl.isNullOrBlank()) {
                val tls = if (debugPin.isBlank()) TlsPolicy.TrustAny else TlsPolicy.Pinned(debugPin)
                return Override(LinkEndpoint(listOf(debugUrl), debugToken, tls))
            }
            if (pairing != null) {
                val l = pairing.link
                val urls = l?.urls().orEmpty()
                return Paired(
                    if (l == null || urls.isEmpty() || l.certSha256.isBlank()) null
                    else LinkEndpoint(urls, l.token, TlsPolicy.Pinned(l.certSha256)),
                )
            }
            return if (standaloneBuild) Standalone else Unpaired
        }
    }
}
