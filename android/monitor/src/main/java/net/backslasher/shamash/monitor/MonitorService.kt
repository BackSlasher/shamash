package net.backslasher.shamash.monitor

import android.app.Notification
import android.app.NotificationChannel
import android.app.NotificationManager
import android.app.PendingIntent
import android.app.Service
import android.content.BroadcastReceiver
import android.content.Context
import android.content.Intent
import android.content.IntentFilter
import android.content.pm.ServiceInfo
import android.graphics.Color
import android.os.Build
import android.os.IBinder
import androidx.core.content.ContextCompat
import java.time.Instant
import java.time.ZoneId
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.SupervisorJob
import kotlinx.coroutines.cancel
import kotlinx.coroutines.channels.Channel
import kotlinx.coroutines.launch
import kotlinx.coroutines.withTimeoutOrNull

class MonitorService : Service() {
    private val scope = CoroutineScope(SupervisorJob() + Dispatchers.Default)
    private val trigger = Channel<Unit>(Channel.CONFLATED)
    private var loop: kotlinx.coroutines.Job? = null
    private val screenOn = object : BroadcastReceiver() {
        override fun onReceive(context: Context, intent: Intent) { trigger.trySend(Unit) }
    }

    override fun onBind(intent: Intent?): IBinder? = null

    override fun onCreate() {
        super.onCreate()
        createChannel(this)
        ContextCompat.registerReceiver(this, screenOn, IntentFilter(Intent.ACTION_SCREEN_ON), ContextCompat.RECEIVER_NOT_EXPORTED)
    }

    override fun onStartCommand(intent: Intent?, flags: Int, startId: Int): Int {
        // Must be called every time we were started with startForegroundService().
        val first = StatusRepo.state.value.result
        val n = buildNotification(this, if (first == null) "Checking…" else summarize(first, Instant.now(), ZoneId.systemDefault()))
        if (Build.VERSION.SDK_INT >= 34) {
            startForeground(NOTIFICATION_ID, n, ServiceInfo.FOREGROUND_SERVICE_TYPE_SPECIAL_USE)
        } else {
            startForeground(NOTIFICATION_ID, n)
        }
        if (loop == null) {
            loop = scope.launch {
                while (true) {
                    val snap = StatusRepo.refresh(this@MonitorService)
                    val text = snap.result?.let { summarize(it, Instant.now(), ZoneId.systemDefault()) } ?: "Checking…"
                    getSystemService(NotificationManager::class.java)
                        .notify(NOTIFICATION_ID, buildNotification(this@MonitorService, text))
                    // Wait for the next 5-minute tick or an early trigger (screen on, tap, Refresh).
                    withTimeoutOrNull(REFRESH_EVERY_MS) { trigger.receive() }
                }
            }
        }
        if (intent?.action == ACTION_REFRESH) trigger.trySend(Unit)
        return START_STICKY
    }

    override fun onDestroy() {
        unregisterReceiver(screenOn)
        scope.cancel()
        super.onDestroy()
    }

    companion object {
        const val ACTION_REFRESH = "net.backslasher.shamash.monitor.REFRESH"
        const val CHANNEL_ID = "status"
        const val NOTIFICATION_ID = 1
        const val REFRESH_EVERY_MS = 5 * 60 * 1000L

        /** Starts the service (or, if it is running, asks it to refresh now). Only the app itself starts it: no autostart on boot or after an update. */
        fun start(context: Context, refreshNow: Boolean = false) {
            val i = Intent(context, MonitorService::class.java)
            if (refreshNow) i.action = ACTION_REFRESH
            ContextCompat.startForegroundService(context, i)
        }

        fun createChannel(context: Context) {
            val ch = NotificationChannel(CHANNEL_ID, "Shamash status", NotificationManager.IMPORTANCE_LOW).apply {
                description = "The always-visible Shamash status line"
                setSound(null, null)
                enableVibration(false)
                setShowBadge(false)
            }
            context.getSystemService(NotificationManager::class.java).createNotificationChannel(ch)
        }

        fun buildNotification(context: Context, text: String): Notification {
            val flags = PendingIntent.FLAG_IMMUTABLE or PendingIntent.FLAG_UPDATE_CURRENT
            val open = PendingIntent.getActivity(context, 0, Intent(context, StatsActivity::class.java), flags)
            val refresh = PendingIntent.getForegroundService(
                context, 1,
                Intent(context, MonitorService::class.java).setAction(ACTION_REFRESH), flags,
            )
            return Notification.Builder(context, CHANNEL_ID)
                .setSmallIcon(R.drawable.ic_stat)
                .setContentTitle("Shamash")
                .setContentText(text)
                .setStyle(Notification.BigTextStyle().bigText(text))
                .setColor(Color.rgb(0xC6, 0x28, 0x28))
                .setColorized(true)
                .setOngoing(true)
                .setOnlyAlertOnce(true)
                .setShowWhen(false)
                .setContentIntent(open)
                .addAction(Notification.Action.Builder(null, "Refresh", refresh).build())
                .setForegroundServiceBehavior(Notification.FOREGROUND_SERVICE_IMMEDIATE)
                .build()
        }
    }
}
