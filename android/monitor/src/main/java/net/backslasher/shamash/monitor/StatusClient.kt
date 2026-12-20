package net.backslasher.shamash.monitor

import android.content.Context
import android.security.KeyChain
import java.io.IOException
import java.net.Socket
import java.security.KeyStore
import java.security.Principal
import java.security.PrivateKey
import java.security.cert.X509Certificate
import java.util.concurrent.TimeUnit
import javax.net.ssl.SSLContext
import javax.net.ssl.TrustManagerFactory
import javax.net.ssl.X509KeyManager
import javax.net.ssl.X509TrustManager
import javax.net.ssl.SSLException
import okhttp3.OkHttpClient
import okhttp3.Request

/** Serves one KeyChain alias to the TLS stack. Must be created and used off the main thread (KeyChain blocks). */
class KeyChainKeyManager(private val context: Context, private val alias: String) : X509KeyManager {
    private val key: PrivateKey? by lazy { try { KeyChain.getPrivateKey(context, alias) } catch (_: Exception) { null } }
    private val chain: Array<X509Certificate>? by lazy { try { KeyChain.getCertificateChain(context, alias) } catch (_: Exception) { null } }

    override fun chooseClientAlias(keyType: Array<out String>?, issuers: Array<out Principal>?, socket: Socket?): String? =
        if (key != null && chain != null) alias else null

    override fun getClientAliases(keyType: String?, issuers: Array<out Principal>?): Array<String>? = arrayOf(alias)
    override fun getCertificateChain(alias: String?): Array<X509Certificate>? = if (alias == this.alias) chain else null
    override fun getPrivateKey(alias: String?): PrivateKey? = if (alias == this.alias) key else null
    override fun chooseServerAlias(keyType: String?, issuers: Array<out Principal>?, socket: Socket?): String? = null
    override fun getServerAliases(keyType: String?, issuers: Array<out Principal>?): Array<String>? = null
}

object StatusClient {
    /** Blocking; call from a background dispatcher. */
    fun fetch(context: Context, settings: Settings): FetchResult {
        val alias = settings.certAlias ?: return FetchResult.Failed(ErrorKind.NO_CERTIFICATE)
        val url = settings.baseUrl.trimEnd('/') + "/status.json"
        return try {
            val km = KeyChainKeyManager(context.applicationContext, alias)
            if (km.getPrivateKey(alias) == null || km.getCertificateChain(alias) == null) {
                return FetchResult.Failed(ErrorKind.CERT_REJECTED, "the chosen certificate is no longer available")
            }
            val tmf = TrustManagerFactory.getInstance(TrustManagerFactory.getDefaultAlgorithm())
            tmf.init(null as KeyStore?)
            val trust = tmf.trustManagers.filterIsInstance<X509TrustManager>().first()
            val ssl = SSLContext.getInstance("TLS")
            ssl.init(arrayOf(km), arrayOf(trust), null)
            val client = OkHttpClient.Builder()
                .sslSocketFactory(ssl.socketFactory, trust)
                .connectTimeout(15, TimeUnit.SECONDS)
                .readTimeout(20, TimeUnit.SECONDS)
                .callTimeout(30, TimeUnit.SECONDS)
                .build()
            client.newCall(Request.Builder().url(url).header("Accept", "application/json").build()).execute().use { resp ->
                val body = resp.body.string()
                when {
                    resp.isSuccessful -> try {
                        FetchResult.Ok(StatusParser.parse(body))
                    } catch (e: Exception) {
                        FetchResult.Failed(ErrorKind.SERVER, "unreadable answer")
                    }
                    resp.code == 403 || resp.code == 495 || resp.code == 496 ||
                        (resp.code == 400 && body.contains("SSL certificate", ignoreCase = true)) ->
                        FetchResult.Failed(ErrorKind.CERT_REJECTED, "HTTP ${resp.code}")
                    resp.code in 500..599 -> FetchResult.Failed(ErrorKind.SERVER, "HTTP ${resp.code}")
                    else -> FetchResult.Failed(ErrorKind.OTHER, "HTTP ${resp.code}")
                }
            }
        } catch (e: Exception) {
            classify(e)
        }
    }

    fun classify(e: Exception): FetchResult.Failed = classifyFailure(e)
}

/**
 * Could not connect at all (no DNS, no route, connect timeout) is "no internet"; a connection that was opened and then
 * cut during the TLS handshake is what a server requiring a client certificate does when it does not accept ours
 * (Caddy resets the connection), so that is "certificate rejected".
 */
fun classifyFailure(e: Exception): FetchResult.Failed {
    val msg = e.message ?: ""
    return when {
        e is java.net.UnknownHostException || e is java.net.ConnectException || e is java.net.NoRouteToHostException ->
            FetchResult.Failed(ErrorKind.NO_INTERNET, msg)
        e is java.net.SocketTimeoutException && msg.contains("connect", ignoreCase = true) ->
            FetchResult.Failed(ErrorKind.NO_INTERNET, msg)
        e is SSLException || msg.contains("certificate", ignoreCase = true) ->
            FetchResult.Failed(ErrorKind.CERT_REJECTED, msg)
        e is java.net.SocketException && (msg.contains("reset", ignoreCase = true) || msg.contains("closed", ignoreCase = true)) ->
            FetchResult.Failed(ErrorKind.CERT_REJECTED, msg)
        e is IOException -> FetchResult.Failed(ErrorKind.NO_INTERNET, msg)
        else -> FetchResult.Failed(ErrorKind.OTHER, msg)
    }
}
