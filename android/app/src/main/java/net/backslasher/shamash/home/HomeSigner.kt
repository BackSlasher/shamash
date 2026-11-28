package net.backslasher.shamash.home

import android.security.keystore.KeyGenParameterSpec
import android.security.keystore.KeyProperties
import java.security.KeyPair
import java.security.KeyPairGenerator
import java.security.KeyStore
import java.security.PrivateKey
import java.security.PublicKey
import java.security.Signature
import java.security.spec.ECGenParameterSpec
import java.util.Base64

/** The phone's identity towards the home server: an ECDSA P-256 key that never leaves the signer. */
interface HomeSigner {
    /** SubjectPublicKeyInfo PEM, sent once at registration. */
    fun publicKeyPem(): String

    /** DER-encoded ECDSA-SHA256 signature of [message]. */
    fun sign(message: ByteArray): ByteArray
}

internal fun pemOf(key: PublicKey): String =
    "-----BEGIN PUBLIC KEY-----\n" +
        Base64.getMimeEncoder(64, "\n".toByteArray()).encodeToString(key.encoded) +
        "\n-----END PUBLIC KEY-----\n"

/** A plain JCA key pair; used by the JVM unit tests. */
class JcaSigner(private val keyPair: KeyPair) : HomeSigner {
    override fun publicKeyPem(): String = pemOf(keyPair.public)
    override fun sign(message: ByteArray): ByteArray = Signature.getInstance("SHA256withECDSA").run {
        initSign(keyPair.private)
        update(message)
        sign()
    }

    companion object {
        fun generate() = JcaSigner(KeyPairGenerator.getInstance("EC").apply { initialize(ECGenParameterSpec("secp256r1")) }.generateKeyPair())
    }
}

/** The real thing: the key lives in the AndroidKeyStore under [alias] and is created on first use. */
class AndroidKeyStoreSigner(private val alias: String = "shamash-home") : HomeSigner {
    private val ks: KeyStore = KeyStore.getInstance("AndroidKeyStore").apply { load(null) }

    @Synchronized
    private fun ensureKey() {
        if (ks.containsAlias(alias)) return
        val gen = KeyPairGenerator.getInstance(KeyProperties.KEY_ALGORITHM_EC, "AndroidKeyStore")
        gen.initialize(
            KeyGenParameterSpec.Builder(alias, KeyProperties.PURPOSE_SIGN)
                .setAlgorithmParameterSpec(ECGenParameterSpec("secp256r1"))
                .setDigests(KeyProperties.DIGEST_SHA256)
                .build(),
        )
        gen.generateKeyPair()
    }

    override fun publicKeyPem(): String {
        ensureKey()
        return pemOf(ks.getCertificate(alias).publicKey)
    }

    override fun sign(message: ByteArray): ByteArray {
        ensureKey()
        val priv = ks.getKey(alias, null) as PrivateKey
        return Signature.getInstance("SHA256withECDSA").run {
            initSign(priv)
            update(message)
            sign()
        }
    }
}
