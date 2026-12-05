package net.backslasher.shamash.update

import android.content.Context
import android.content.pm.PackageManager
import java.io.File
import java.security.MessageDigest

/** versionCode and signer certificate SHA-256s (lower-case hex) of an APK or of the installed app. */
data class ApkInfo(val versionCode: Long, val signers: Set<String>)

object ApkInspector {
    /** True only for equal, non-empty sets: an APK without readable signers never matches. */
    fun signersMatch(a: Set<String>, b: Set<String>): Boolean = a.isNotEmpty() && a == b

    fun sha256Hex(bytes: ByteArray): String =
        MessageDigest.getInstance("SHA-256").digest(bytes).joinToString("") { "%02x".format(it) }

    /** Null when the file is not a readable APK of this package. */
    @Suppress("DEPRECATION")
    fun inspect(context: Context, apk: File): ApkInfo? {
        val pm = context.packageManager
        val info = pm.getPackageArchiveInfo(apk.path, PackageManager.GET_SIGNING_CERTIFICATES) ?: return null
        if (info.packageName != context.packageName) return null
        return ApkInfo(info.longVersionCode, signers(info.signingInfo?.apkContentsSigners))
    }

    @Suppress("DEPRECATION")
    fun own(context: Context): ApkInfo {
        val info = context.packageManager.getPackageInfo(context.packageName, PackageManager.GET_SIGNING_CERTIFICATES)
        return ApkInfo(info.longVersionCode, signers(info.signingInfo?.apkContentsSigners))
    }

    private fun signers(sigs: Array<android.content.pm.Signature>?): Set<String> =
        sigs?.map { sha256Hex(it.toByteArray()) }?.toSet() ?: emptySet()
}
