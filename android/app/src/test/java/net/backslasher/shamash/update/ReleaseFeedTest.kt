package net.backslasher.shamash.update

import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test

class ReleaseFeedTest {
    private val sample = """
        {"url":"https://api.github.com/repos/BackSlasher/shamash/releases/1","tag_name":"v0.1.32","name":"0.1.32",
         "draft":false,"prerelease":false,
         "assets":[
          {"name":"Shamash.Pc-win-Setup.exe","browser_download_url":"https://github.com/BackSlasher/shamash/releases/download/v0.1.32/Shamash.Pc-win-Setup.exe"},
          {"name":"shamash-0.1.32.apk","size":4000000,"browser_download_url":"https://github.com/BackSlasher/shamash/releases/download/v0.1.32/shamash-0.1.32.apk"}]}
    """

    @Test fun parsesTagAndApkAsset() {
        val r = ReleaseFeed.parse(sample)!!
        assertEquals("0.1.32", r.version)
        assertEquals("https://github.com/BackSlasher/shamash/releases/download/v0.1.32/shamash-0.1.32.apk", r.apkUrl)
    }

    @Test fun rejectsWhatIsNotARelease() {
        assertNull(ReleaseFeed.parse("not json"))
        assertNull(ReleaseFeed.parse("[]"))
        assertNull(ReleaseFeed.parse("""{"message":"API rate limit exceeded"}"""))
        assertNull(ReleaseFeed.parse("""{"tag_name":"0.1.32","assets":[]}""")) // no v
        assertNull(ReleaseFeed.parse("""{"tag_name":"v0.1.32","assets":[{"name":"other.apk","browser_download_url":"https://x/y"}]}"""))
        assertNull(ReleaseFeed.parse("""{"tag_name":"v../../x","assets":[]}"""))
        // the asset must belong to the tag
        assertNull(ReleaseFeed.parse("""{"tag_name":"v0.1.33","assets":[{"name":"shamash-0.1.32.apk","browser_download_url":"https://x/y"}]}"""))
    }

    @Test fun urlPolicy() {
        assertTrue(ReleaseFeed.urlAllowed("https://a/b", debugBuild = false))
        assertFalse(ReleaseFeed.urlAllowed("http://a/b", debugBuild = false))
        assertTrue(ReleaseFeed.urlAllowed("http://10.0.2.2:18000/x", debugBuild = true))
        assertFalse(ReleaseFeed.urlAllowed("file:///x", debugBuild = true))
        assertEquals(ReleaseFeed.GITHUB_URL, ReleaseFeed.feedUrl("", true))
        assertEquals("http://h/x", ReleaseFeed.feedUrl("http://h/x", true))
        assertEquals(ReleaseFeed.GITHUB_URL, ReleaseFeed.feedUrl("http://h/x", false))
    }
}
