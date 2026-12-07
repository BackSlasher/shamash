package net.backslasher.shamash.link

import java.io.IOException
import kotlinx.serialization.json.Json
import kotlinx.serialization.json.buildJsonObject
import kotlinx.serialization.json.put
import kotlinx.serialization.json.int
import kotlinx.serialization.json.jsonObject
import kotlinx.serialization.json.jsonPrimitive
import net.backslasher.shamash.core.BatteryReading
import net.backslasher.shamash.transcribe.TranscriberError

/** PC -> phone text messages of the conversation protocol (docs/link-protocol.md). */
sealed interface LinkMessage {
    data class Transcript(val text: String, val raw: String) : LinkMessage
    data class Reply(val text: String) : LinkMessage
    data class AudioStart(val sampleRate: Int) : LinkMessage
    data object AudioEnd : LinkMessage
    data object Done : LinkMessage
    data class Error(val stage: String, val message: String) : LinkMessage
    /**
     * A finished background job, spoken on the idle phone (listen socket only). [audio] is raw 16-bit mono PCM at
     * [sampleRate], null when the PC sent text only.
     */
    class Notify(val id: Int, val jobId: Int, val text: String, val sampleRate: Int, val audio: ByteArray?) : LinkMessage {
        override fun equals(other: Any?) = other is Notify && other.id == id && other.jobId == jobId && other.text == text &&
            other.sampleRate == sampleRate && (other.audio?.contentEquals(audio ?: ByteArray(0)) ?: (audio == null))
        override fun hashCode() = id
        override fun toString() = "Notify(id=$id, jobId=$jobId, text=$text, audio=${audio?.size ?: 0} bytes)"
    }
    /** Unknown type or unparseable text: ignored by the phone. */
    data object Unknown : LinkMessage
}

object LinkMessages {
    fun parse(text: String): LinkMessage = try {
        val o = Json.parseToJsonElement(text).jsonObject
        fun str(key: String) = o[key]?.jsonPrimitive?.content
        when (str("type")) {
            "transcript" -> LinkMessage.Transcript(str("text").orEmpty(), text)
            "reply" -> LinkMessage.Reply(str("text").orEmpty())
            "audio_start" -> LinkMessage.AudioStart(o["sampleRate"]?.jsonPrimitive?.int ?: 16_000)
            "audio_end" -> LinkMessage.AudioEnd
            "done" -> LinkMessage.Done
            "notify" -> {
                val id = o["id"]?.jsonPrimitive?.int
                val text = str("text").orEmpty()
                if (id == null || text.isBlank()) LinkMessage.Unknown
                else LinkMessage.Notify(
                    id, o["jobId"]?.jsonPrimitive?.int ?: 0, text, o["sampleRate"]?.jsonPrimitive?.int ?: 16_000,
                    str("audio")?.takeIf { it.isNotEmpty() }?.let { java.util.Base64.getDecoder().decode(it) },
                )
            }
            "error" -> LinkMessage.Error(str("stage") ?: "internal", str("message").orEmpty())
            else -> LinkMessage.Unknown
        }
    } catch (_: Exception) {
        LinkMessage.Unknown
    }

    fun hello(device: String, sampleRate: Int, battery: BatteryReading? = null, token: String? = null, text: String? = null): String = buildJsonObject {
        put("type", "hello")
        if (token != null) put("token", token)
        put("sampleRate", sampleRate)
        put("device", device)
        put("mode", "conversation")
        if (text != null) put("text", text) // debug text turn, see docs/link-protocol.md
        if (battery != null) {
            put("battery", buildJsonObject {
                put("level", battery.level)
                put("charging", battery.charging)
            })
        }
    }.toString()

    /** First message of the long-lived listen socket (docs/link-protocol.md, "Notify"). */
    fun listenHello(device: String, token: String?): String = buildJsonObject {
        put("type", "hello")
        if (token != null) put("token", token)
        put("mode", "listen")
        put("device", device)
    }.toString()

    fun notifyAck(id: Int): String = buildJsonObject {
        put("type", "notify_ack")
        put("id", id)
    }.toString()

    const val END = """{"type":"end"}"""
    const val CANCEL = """{"type":"cancel"}"""
}

/** Connectivity failure on the link (connect refused, socket dropped). Shown as NO_NETWORK. */
class LinkNetworkException(message: String, cause: Throwable? = null) :
    IOException(message, cause), TranscriberError {
    override val errorType: String get() = "network"
    override val isNetwork: Boolean get() = true
}

/** The PC reported an error; [errorType] is `pc_` plus the protocol stage (stt, llm, tts, internal). */
class LinkPcException(stage: String, message: String) : Exception(message.ifBlank { "PC error in $stage" }), TranscriberError {
    override val errorType: String = "pc_$stage"
    override val isNetwork: Boolean get() = false
}

/** No PC to talk to: not paired yet, or the cached PC record has no usable address. */
class LinkNotReadyException(message: String) : Exception(message), TranscriberError {
    override val errorType: String = "not_ready"
    override val isNetwork: Boolean get() = true
}
