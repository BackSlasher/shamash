package net.backslasher.shamash.update

import kotlinx.serialization.json.Json
import kotlinx.serialization.json.JsonArray
import kotlinx.serialization.json.JsonObject
import kotlinx.serialization.json.contentOrNull
import kotlinx.serialization.json.jsonObject
import kotlinx.serialization.json.jsonPrimitive

/** The newest release: version name without the `v`, and where its APK is. */
data class Release(val version: String, val apkUrl: String)

/** GitHub Releases "latest" JSON: parsing and URL policy (the network part is in [UpdateClient]). */
object ReleaseFeed {
    const val GITHUB_URL = "https://api.github.com/repos/BackSlasher/shamash/releases/latest"

    /** Feed URL for this build: the debug override, else GitHub. Release builds ignore the override. */
    fun feedUrl(override: String, debugBuild: Boolean): String =
        if (debugBuild && override.isNotBlank()) override else GITHUB_URL

    /** Release builds accept https only; debug builds also http (a host-served test feed). */
    fun urlAllowed(url: String, debugBuild: Boolean): Boolean =
        url.startsWith("https://") || (debugBuild && url.startsWith("http://"))

    /** Null when the JSON is not a release with a `vX.Y.Z` tag and a `shamash-X.Y.Z.apk` asset. */
    fun parse(json: String): Release? {
        val root = try { Json.parseToJsonElement(json) as? JsonObject } catch (_: Exception) { null } ?: return null
        val tag = root["tag_name"]?.jsonPrimitive?.contentOrNull ?: return null
        if (!tag.startsWith("v")) return null
        val version = tag.removePrefix("v")
        if (!Version.isSafe(version)) return null
        val assets = root["assets"] as? JsonArray ?: return null
        val wanted = "shamash-$version.apk"
        for (a in assets) {
            val o = try { a.jsonObject } catch (_: Exception) { continue }
            if (o["name"]?.jsonPrimitive?.contentOrNull == wanted) {
                val url = o["browser_download_url"]?.jsonPrimitive?.contentOrNull ?: return null
                return Release(version, url)
            }
        }
        return null
    }
}
