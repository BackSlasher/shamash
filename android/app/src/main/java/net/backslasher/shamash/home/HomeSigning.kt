package net.backslasher.shamash.home

import java.security.MessageDigest
import java.util.Base64

/** The signing scheme of docs/home-protocol.md ("Signing"). */
object HomeSigning {
    const val CLIENT = "X-Shamash-Client"
    const val TIMESTAMP = "X-Shamash-Timestamp"
    const val SIGNATURE = "X-Shamash-Signature"

    fun hexSha256(body: ByteArray): String =
        MessageDigest.getInstance("SHA-256").digest(body).joinToString("") { "%02x".format(it) }

    /** UTF-8 bytes of `"<timestamp>\n<lowercase hex SHA-256 of the body>"`. */
    fun message(timestamp: Long, body: ByteArray): ByteArray = "$timestamp\n${hexSha256(body)}".toByteArray(Charsets.UTF_8)

    /** The three headers for one call. */
    fun headers(signer: HomeSigner, clientId: String, timestamp: Long, body: ByteArray): Map<String, String> = mapOf(
        CLIENT to clientId,
        TIMESTAMP to timestamp.toString(),
        SIGNATURE to Base64.getEncoder().encodeToString(signer.sign(message(timestamp, body))),
    )
}
