package net.backslasher.shamash.update

import java.io.File
import java.io.IOException
import java.util.concurrent.TimeUnit
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.withContext
import okhttp3.OkHttpClient
import okhttp3.Request

/** Failure with a short reason that goes straight into `failed <why>`. */
class UpdateException(message: String) : Exception(message)

/**
 * The network half of self-update: fetches the feed and downloads the APK (one file per version in
 * `<dir>/shamash-<v>.apk`, `.part` while running, older files deleted). OkHttp follows the redirect from
 * github.com to objects.githubusercontent.com.
 */
class UpdateClient(
    private val dir: File,
    private val feedUrl: String,
    private val userAgent: String,
    private val debugBuild: Boolean,
    private val http: OkHttpClient = OkHttpClient.Builder()
        .connectTimeout(15, TimeUnit.SECONDS).readTimeout(30, TimeUnit.SECONDS).callTimeout(10, TimeUnit.MINUTES)
        .build(),
    private val maxBytes: Long = MAX_APK_BYTES,
) {
    suspend fun fetchLatest(): Release = withContext(Dispatchers.IO) {
        if (!ReleaseFeed.urlAllowed(feedUrl, debugBuild)) throw UpdateException("feed URL is not https")
        val req = Request.Builder().url(feedUrl).header("Accept", "application/vnd.github+json")
            .header("User-Agent", userAgent).build()
        try {
            http.newCall(req).execute().use { r ->
                when {
                    r.code == 403 || r.code == 429 -> throw UpdateException("GitHub refused (HTTP ${r.code}, rate limited?)")
                    !r.isSuccessful -> throw UpdateException("feed HTTP ${r.code}")
                }
                val text = r.body.string()
                ReleaseFeed.parse(text) ?: throw UpdateException("feed has no shamash-<version>.apk release")
            }
        } catch (e: IOException) {
            throw UpdateException("feed unreachable: ${e.message ?: e::class.java.simpleName}")
        }
    }

    fun fileFor(version: String) = File(dir, "shamash-$version.apk")

    /** Downloads [release] unless the file is already there; deletes every other file in [dir]. */
    suspend fun download(release: Release): File = withContext(Dispatchers.IO) {
        if (!Version.isSafe(release.version)) throw UpdateException("bad version ${release.version}")
        if (!ReleaseFeed.urlAllowed(release.apkUrl, debugBuild)) throw UpdateException("APK URL is not https")
        dir.mkdirs()
        val target = fileFor(release.version)
        dir.listFiles()?.filter { it.name != target.name }?.forEach { it.delete() }
        if (target.isFile && target.length() > 0) return@withContext target
        val part = File(dir, target.name + ".part")
        val req = Request.Builder().url(release.apkUrl).header("User-Agent", userAgent).build()
        try {
            http.newCall(req).execute().use { r ->
                if (!r.isSuccessful) throw UpdateException("download HTTP ${r.code}")
                if (!ReleaseFeed.urlAllowed(r.request.url.toString(), debugBuild)) throw UpdateException("download redirected to a non-https URL")
                val declared = r.body.contentLength()
                if (declared > maxBytes) throw UpdateException("APK too large ($declared bytes)")
                var total = 0L
                part.outputStream().use { out ->
                    r.body.byteStream().use { input ->
                        val buf = ByteArray(64 * 1024)
                        while (true) {
                            val n = input.read(buf)
                            if (n < 0) break
                            total += n
                            if (total > maxBytes) throw UpdateException("APK too large (over $maxBytes bytes)")
                            out.write(buf, 0, n)
                        }
                    }
                }
                if (declared >= 0 && total != declared) throw UpdateException("download cut short ($total of $declared bytes)")
                if (total == 0L) throw UpdateException("empty download")
            }
            if (!part.renameTo(target)) throw UpdateException("could not store the download")
            target
        } catch (e: IOException) {
            throw UpdateException("download failed: ${e.message ?: e::class.java.simpleName}")
        } finally {
            part.delete()
        }
    }

    companion object {
        const val MAX_APK_BYTES = 50L * 1024 * 1024
    }
}
