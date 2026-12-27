package net.backslasher.shamash.home

import android.util.Log
import java.io.IOException
import java.time.Instant
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.withContext
import kotlinx.serialization.Serializable
import kotlinx.serialization.json.Json
import kotlinx.serialization.json.JsonObject
import kotlinx.serialization.json.JsonPrimitive
import kotlinx.serialization.json.buildJsonObject
import kotlinx.serialization.json.contentOrNull
import kotlinx.serialization.json.jsonObject
import kotlinx.serialization.json.jsonPrimitive
import kotlinx.serialization.json.longOrNull
import kotlinx.serialization.json.put
import net.backslasher.shamash.core.BatteryReading
import okhttp3.MediaType.Companion.toMediaType
import okhttp3.OkHttpClient
import okhttp3.Request
import okhttp3.RequestBody.Companion.toRequestBody

private const val TAG = "Shamash"
private val JSON_TYPE = "application/json".toMediaType()

/** A failed call to the home server. Never shown to the grandfather. */
open class HomeException(message: String, cause: Throwable? = null) : IOException(message, cause)

/** The server answered, but with an error status: it was reachable. */
open class HomeReachedException(message: String) : HomeException(message)

/** The server no longer knows this phone ("unknown client" / "revoked"): the pairing was deleted. */
class HomeNotPairedException(message: String) : HomeException(message)

/** One `lastError` object of the phone heartbeat. */
data class HomeError(val atIso: String, val stage: String, val message: String)

/** Result of [HomeClient.fetchPc]. */
data class PcFetch(val pairing: Pairing, val linkReported: Boolean)

@Serializable
private data class RegisterReply(val phoneId: String, val pcClientId: String, val pcName: String = "")

/**
 * The phone's calls to the home server (docs/home-protocol.md). Signed with [signer]; keeps a clock offset
 * learnt from a stale-timestamp 401 or a reply's `serverTime`. A turn never waits on any of this.
 */
class HomeClient(
    private val http: OkHttpClient,
    private val signer: HomeSigner,
    private val store: PairingStore,
    private val deviceName: String,
    private val appVersion: String,
    private val nowUnix: () -> Long = { System.currentTimeMillis() / 1000 },
    private val nowMs: () -> Long = { System.currentTimeMillis() },
) {
    private val json = Json { ignoreUnknownKeys = true }

    /** Server unix time minus ours, seconds. */
    @Volatile var clockOffsetSeconds: Long = 0
        private set

    /** Registers with the code and stores the pairing (link is fetched separately). Unsigned call. */
    suspend fun register(homeUrl: String, code: String): Pairing = withContext(Dispatchers.IO) {
        val base = homeUrl.trim().trimEnd('/')
        val body = buildJsonObject {
            put("code", code)
            put("publicKeyPem", signer.publicKeyPem())
            put("name", deviceName)
            put("version", appVersion)
        }.toString()
        val req = Request.Builder().url("$base/api/phones/register").post(body.toRequestBody(JSON_TYPE)).build()
        try {
            http.newCall(req).execute().use { r ->
                val text = r.body.string()
                if (r.code == 403) throw HomeException("The code was not accepted (expired or already used)")
                if (!r.isSuccessful) throw HomeException("Registration failed: HTTP ${r.code} ${errorOf(text)}")
                val reply = json.decodeFromString(RegisterReply.serializer(), text)
                val p = Pairing(base, reply.phoneId, reply.pcClientId, reply.pcName, lastHomeContactAt = nowMs())
                store.save(p)
                Log.i(TAG, "home: paired as ${reply.phoneId} with ${reply.pcClientId}")
                p
            }
        } catch (e: HomeException) {
            throw e
        } catch (e: IOException) {
            throw HomeException("Cannot reach the home server: ${e.message ?: e::class.java.simpleName}", e)
        }
    }

    /** GET /api/phones/me/pc; on success replaces the cached record. Throws [HomeException] otherwise. */
    suspend fun fetchPc(): PcFetch = tracked {
        val text = signed("GET", "/api/phones/me/pc", "")
        val o = json.parseToJsonElement(text).jsonObject
        adoptServerTime(o)
        val link = (o["link"] as? JsonObject)?.let { json.decodeFromJsonElement(LinkRecord.serializer(), it) }
        val updated = store.update {
            it.copy(
                pcClientId = o["pcClientId"]?.jsonPrimitive?.contentOrNull ?: it.pcClientId,
                pcName = o["pcName"]?.jsonPrimitive?.contentOrNull ?: it.pcName,
                // A reply without a link (PC not reporting yet) keeps the last good record.
                link = link ?: it.link,
                fetchedAt = if (link != null) nowMs() else it.fetchedAt,
            )
        } ?: throw HomeNotPairedException("Not paired")
        PcFetch(updated, link != null)
    }

    suspend fun heartbeat(version: String, uptimeSeconds: Long, battery: BatteryReading?, lastError: HomeError?, update: String? = null) {
        tracked {
            val body = buildJsonObject {
                put("version", version)
                put("uptimeSeconds", uptimeSeconds)
                put("battery", battery?.let {
                    buildJsonObject {
                        put("level", it.level); put("charging", it.charging)
                        if (it.notWell) put("chargingNotWell", true)
                    }
                } ?: kotlinx.serialization.json.JsonNull)
                if (update != null) put("update", update)
                put("lastError", lastError?.let {
                    buildJsonObject { put("at", it.atIso); put("stage", it.stage); put("message", it.message) }
                } ?: kotlinx.serialization.json.JsonNull)
            }.toString()
            adoptServerTime(json.parseToJsonElement(signed("POST", "/api/phones/heartbeat", body)).jsonObject)
        }
    }

    /** POST /api/samples with already-serialised sample lines (oldest first, at most 500); returns on 200. */
    suspend fun postSamples(lines: List<String>) {
        tracked {
            val body = lines.joinToString(",", "{\"samples\":[", "]}")
            adoptServerTime(json.parseToJsonElement(signed("POST", "/api/samples", body)).jsonObject)
        }
    }

    /** Records contact or failure in the pairing store around [block]. */
    private suspend fun <T> tracked(block: suspend () -> T): T {
        if (store.current == null) throw HomeNotPairedException("Not paired")
        try {
            val r = withContext(Dispatchers.IO) { block() }
            store.update { it.copy(lastHomeContactAt = nowMs(), lastHomeError = null) }
            return r
        } catch (e: HomeNotPairedException) {
            throw e
        } catch (e: Exception) {
            if (e is kotlinx.coroutines.CancellationException) throw e
            val he = if (e is HomeException) e else HomeException(e.message ?: e::class.java.simpleName, e)
            Log.w(TAG, "home: ${he.message}")
            store.update { it.copy(lastHomeError = he.message) }
            throw he
        }
    }

    /** One signed call with the single stale-clock retry; returns the body of a 2xx reply. */
    private fun signed(method: String, path: String, body: String): String {
        val p = store.current ?: throw HomeNotPairedException("Not paired")
        val bytes = body.toByteArray(Charsets.UTF_8)
        var attempt = 0
        while (true) {
            val ts = nowUnix() + clockOffsetSeconds
            val b = Request.Builder().url(p.homeUrl.trimEnd('/') + path)
            HomeSigning.headers(signer, p.phoneId, ts, bytes).forEach { (k, v) -> b.header(k, v) }
            if (method == "GET") b.get() else b.method(method, bytes.toRequestBody(JSON_TYPE))
            try {
                http.newCall(b.build()).execute().use { r ->
                    val text = r.body.string()
                    when {
                        r.isSuccessful -> return text
                        r.code == 401 -> {
                            val o = try { json.parseToJsonElement(text).jsonObject } catch (_: Exception) { null }
                            val serverUnix = o?.get("serverUnix")?.jsonPrimitive?.longOrNull
                            val why = o?.get("error")?.jsonPrimitive?.contentOrNull ?: "unauthorized"
                            if (serverUnix != null && attempt == 0) {
                                clockOffsetSeconds = serverUnix - nowUnix()
                                Log.i(TAG, "home: clock offset ${clockOffsetSeconds}s, retrying")
                                attempt++
                            } else if (serverUnix == null && (why == "unknown client" || why == "revoked")) {
                                Log.w(TAG, "home: server says '$why', deleting the pairing")
                                store.clear()
                                throw HomeNotPairedException("The home server no longer knows this phone ($why)")
                            } else {
                                throw HomeReachedException("Home server refused the signature: $why")
                            }
                        }
                        r.code == 410 -> throw HomeReachedException("The PC was revoked on the home server")
                        else -> throw HomeReachedException("Home server answered HTTP ${r.code} ${errorOf(text)}")
                    }
                }
            } catch (e: HomeException) {
                throw e
            } catch (e: IOException) {
                throw HomeException("Cannot reach the home server: ${e.message ?: e::class.java.simpleName}", e)
            }
        }
    }

    private fun adoptServerTime(o: JsonObject) {
        val t = (o["serverTime"] as? JsonPrimitive)?.contentOrNull ?: return
        try {
            clockOffsetSeconds = Instant.parse(t).epochSecond - nowUnix()
        } catch (_: Exception) {
        }
    }

    private fun errorOf(text: String): String = try {
        json.parseToJsonElement(text).jsonObject["error"]?.jsonPrimitive?.contentOrNull.orEmpty()
    } catch (_: Exception) {
        ""
    }
}
