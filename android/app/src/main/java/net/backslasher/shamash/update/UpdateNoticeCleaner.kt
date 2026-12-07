package net.backslasher.shamash.update

import android.content.ComponentName
import android.content.Context
import android.service.notification.NotificationListenerService
import android.service.notification.StatusBarNotification
import android.util.Log

/**
 * The system posts "<app> updated by your device owner" after every install that a device owner committed
 * (PackageInstallerSession.sendOnPackageInstalled: package `android`, id NOTE_PACKAGE_STATE = 21, tag = the updated
 * package, channel DEVICE_ADMIN_ALERTS; no flag avoids it). Only a notification listener can remove it, so the app
 * is one and cancels exactly that notification for its own package.
 */
class UpdateNoticeCleaner : NotificationListenerService() {
    override fun onListenerConnected() {
        try {
            activeNotifications?.forEach { sweep(it) }
        } catch (e: Exception) {
            Log.w(TAG, "notice: sweep failed: ${e.message}")
        }
    }

    override fun onNotificationPosted(sbn: StatusBarNotification) = sweep(sbn)

    private fun sweep(sbn: StatusBarNotification) {
        if (!isDeviceOwnerInstallNotice(sbn.packageName, sbn.id, sbn.tag, packageName)) return
        try {
            cancelNotification(sbn.key)
            Log.i(TAG, "notice: dismissed the system's \"updated by your device owner\" notification")
        } catch (e: Exception) {
            Log.w(TAG, "notice: could not dismiss it: ${e.message}")
        }
    }

    companion object {
        private const val TAG = "Shamash"
        /** `SystemMessageProto.SystemMessage.NOTE_PACKAGE_STATE`. */
        const val SYSTEM_NOTE_PACKAGE_STATE = 21
        const val GRANT_COMMAND =
            "adb shell cmd notification allow_listener net.backslasher.shamash/net.backslasher.shamash.update.UpdateNoticeCleaner"

        /** Only the system's "installed/updated/deleted by your device owner" note for [ownPackage] matches. */
        fun isDeviceOwnerInstallNotice(postedBy: String?, id: Int, tag: String?, ownPackage: String): Boolean =
            postedBy == "android" && id == SYSTEM_NOTE_PACKAGE_STATE && tag == ownPackage

        /**
         * Notification access cannot be given by the app: writing `enabled_notification_listeners` (even with
         * WRITE_SECURE_SETTINGS) is ignored on Android 14+, and the NotificationManager grant API is signature-only.
         * It is a one-time `cmd notification allow_listener` over adb at a visit; it survives reboots and updates.
         * This only logs whether it is in place.
         */
        fun logAccess(context: Context): Boolean = try {
            val nm = context.getSystemService(android.app.NotificationManager::class.java)
            val granted = nm.isNotificationListenerAccessGranted(ComponentName(context, UpdateNoticeCleaner::class.java))
            if (granted) Log.i(TAG, "notice: notification access granted")
            else Log.i(TAG, "notice: no notification access; the update notification stays (visit: $GRANT_COMMAND)")
            granted
        } catch (e: Exception) {
            Log.w(TAG, "notice: ${e.javaClass.simpleName}: ${e.message}")
            false
        }
    }
}
