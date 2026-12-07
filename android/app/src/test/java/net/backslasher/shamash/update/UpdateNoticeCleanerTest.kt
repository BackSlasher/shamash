package net.backslasher.shamash.update

import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test

class UpdateNoticeCleanerTest {
    private val own = "net.backslasher.shamash"

    @Test fun matchesOnlyTheSystemsNoteForOurPackage() {
        assertTrue(UpdateNoticeCleaner.isDeviceOwnerInstallNotice("android", 21, own, own))
        assertFalse(UpdateNoticeCleaner.isDeviceOwnerInstallNotice("android", 21, "com.other", own))
        assertFalse(UpdateNoticeCleaner.isDeviceOwnerInstallNotice("android", 22, own, own))
        assertFalse(UpdateNoticeCleaner.isDeviceOwnerInstallNotice(own, 21, own, own))
        assertFalse(UpdateNoticeCleaner.isDeviceOwnerInstallNotice("android", 21, null, own))
    }
}
