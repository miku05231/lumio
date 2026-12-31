package app.lumio.cast.service

import android.app.Notification
import android.app.NotificationChannel
import android.app.NotificationManager
import android.app.PendingIntent
import android.content.Context
import android.content.Intent
import app.lumio.cast.MainActivity
import app.lumio.cast.R
import app.lumio.cast.files.UriOutgoingFile
import app.lumio.core.FileProgress
import java.util.Locale

object NotificationHelper {
    const val EXTRA_TAB = "lumio.tab"
    const val CHANNEL_CAST = "lumio-cast"
    const val CHANNEL_TRANSFER = "lumio-transfers"
    const val CHANNEL_ALERT = "lumio-alerts"
    const val CHANNEL_REQUEST = "lumio-requests"
    const val CAST_NOTIFICATION_ID = 4101
    const val TRANSFER_NOTIFICATION_ID = 4102
    const val CAST_REQUEST_ID = 4103
    const val TRANSFER_DONE_ID = 4104
    const val PAIRING_ID = 4105

    fun ensureChannels(context: Context) {
        val nm = context.getSystemService(NotificationManager::class.java)
        nm.createNotificationChannel(NotificationChannel(CHANNEL_CAST, context.getString(R.string.cast_channel), NotificationManager.IMPORTANCE_LOW).apply {
            description = context.getString(R.string.cast_channel_description)
            setShowBadge(false)
        })
        nm.createNotificationChannel(NotificationChannel(CHANNEL_TRANSFER, "文件传输", NotificationManager.IMPORTANCE_LOW).apply { setShowBadge(false) })
        nm.createNotificationChannel(NotificationChannel(CHANNEL_ALERT, "通知", NotificationManager.IMPORTANCE_DEFAULT))
        // Somebody waits for the answer, and not for long: these appear at the top of the screen.
        nm.createNotificationChannel(NotificationChannel(CHANNEL_REQUEST, "连接请求", NotificationManager.IMPORTANCE_HIGH))
    }

    private fun immutable(flags: Int) = flags or PendingIntent.FLAG_IMMUTABLE or PendingIntent.FLAG_UPDATE_CURRENT

    private fun openApp(context: Context, tab: String? = null): PendingIntent {
        val intent = Intent(context, MainActivity::class.java).apply {
            addFlags(Intent.FLAG_ACTIVITY_SINGLE_TOP or Intent.FLAG_ACTIVITY_CLEAR_TOP)
            if (tab != null) putExtra(EXTRA_TAB, tab)
        }
        // Intents that differ only in what they carry are one to the system, so every tab has a number of its own.
        return PendingIntent.getActivity(context, tab.hashCode(), intent, immutable(0))
    }

    fun castNotification(context: Context, text: String, viewers: Int = 0): Notification {
        val stop = PendingIntent.getService(context, 1, Intent(context, CastService::class.java).setAction(CastService.ACTION_STOP), immutable(0))
        val builder = Notification.Builder(context, CHANNEL_CAST)
            .setSmallIcon(R.drawable.ic_stat_lumio)
            .setContentTitle("流光投屏")
            .setContentText(text)
            .setContentIntent(openApp(context, "cast"))
            .setOngoing(true)
            .setOnlyAlertOnce(true)
            .setCategory(Notification.CATEGORY_SERVICE)
            .addAction(Notification.Action.Builder(null, "停止", stop).build())
        if (android.os.Build.VERSION.SDK_INT >= 31) builder.setForegroundServiceBehavior(Notification.FOREGROUND_SERVICE_IMMEDIATE)
        return builder.build()
    }

    fun updateCast(context: Context, text: String, viewers: Int = 0) {
        try {
            context.getSystemService(NotificationManager::class.java).notify(CAST_NOTIFICATION_ID, castNotification(context, text, viewers))
        } catch (_: SecurityException) {}
    }

    fun cancelCast(context: Context) = context.getSystemService(NotificationManager::class.java).cancel(CAST_NOTIFICATION_ID)

    private fun formatBytes(n: Long): String = when {
        n < 1024 -> "$n B"
        n < 1024 * 1024 -> String.format(Locale.ROOT, "%.1f KB", n / 1024.0)
        n < 1024L * 1024 * 1024 -> String.format(Locale.ROOT, "%.1f MB", n / (1024.0 * 1024))
        else -> String.format(Locale.ROOT, "%.2f GB", n / (1024.0 * 1024 * 1024))
    }

    fun transferProgress(context: Context, t: FileProgress): Notification {
        val pct = if (t.size > 0) ((t.done.coerceAtMost(t.size) * 100) / t.size).toInt() else 0
        val title = if (t.incoming) "正在接收文件" else "正在发送给 ${t.peer}"
        val action = if (t.incoming) "来自 ${t.peer}" else "正在发送"
        return Notification.Builder(context, CHANNEL_TRANSFER)
            .setSmallIcon(R.drawable.ic_stat_lumio)
            .setContentTitle(title)
            .setContentText("${t.name} · ${formatBytes(t.done)} / ${formatBytes(t.size)}")
            .setSubText("$action · $pct%")
            .setProgress(100, pct, t.size <= 0)
            .setOngoing(true)
            .setOnlyAlertOnce(true)
            .setContentIntent(openApp(context, "files"))
            .build()
    }

    fun transferFinished(context: Context, t: FileProgress): Notification {
        val title = if (t.incoming) "文件已收到" else "文件已发送"
        val text = if (t.incoming) "${t.name} · ${t.location ?: "下载/Lumio"}" else "${t.name} → ${t.peer}"
        return Notification.Builder(context, CHANNEL_TRANSFER)
            .setSmallIcon(R.drawable.ic_stat_lumio)
            .setContentTitle(title)
            .setContentText(text)
            .setAutoCancel(true)
            .setContentIntent(openApp(context, "files"))
            .build()
    }

    fun transferFailed(context: Context, t: FileProgress): Notification {
        val title = if (t.incoming) "接收中断" else "发送中断"
        return Notification.Builder(context, CHANNEL_TRANSFER)
            .setSmallIcon(R.drawable.ic_stat_lumio)
            .setContentTitle(title)
            .setContentText("${t.name}：${t.error ?: "请重试"}")
            .setAutoCancel(true)
            .setContentIntent(openApp(context, "files"))
            .build()
    }

    /** One notification for each file. The result has a number of its own: Android drops updates of the same one that come too fast. */
    fun showTransfer(context: Context, t: FileProgress) {
        val n = when {
            t.error != null -> transferFailed(context, t)
            t.finished -> transferFinished(context, t)
            else -> transferProgress(context, t)
        }
        val over = t.finished || t.error != null
        try {
            val nm = context.getSystemService(NotificationManager::class.java)
            nm.cancel(t.key, if (over) TRANSFER_NOTIFICATION_ID else TRANSFER_DONE_ID)
            nm.notify(t.key, if (over) TRANSFER_DONE_ID else TRANSFER_NOTIFICATION_ID, n)
        } catch (_: SecurityException) {}
    }

    fun cancelTransfer(context: Context, key: String) = context.getSystemService(NotificationManager::class.java).run {
        cancel(key, TRANSFER_NOTIFICATION_ID)
        cancel(key, TRANSFER_DONE_ID)
    }

    /** Somebody asks for this screen while the app is out of sight. */
    fun castRequest(context: Context, name: String) = alert(context, "$name 想观看你的屏幕", "点这里打开流光，选择是否允许", CAST_REQUEST_ID, CHANNEL_REQUEST)

    fun cancelCastRequest(context: Context) = context.getSystemService(NotificationManager::class.java).cancel(CAST_REQUEST_ID)

    /** A new device asks to be let in while the app is out of sight; it waits a minute and a half for the answer. */
    fun pairing(context: Context, name: String) = alert(context, "$name 想连接这台手机", "点这里打开流光，核对两边的数字", PAIRING_ID, CHANNEL_REQUEST)

    fun cancelPairing(context: Context) = context.getSystemService(NotificationManager::class.java).cancel(PAIRING_ID)

    /** A notice while the app is in front; also used for clipboard/rumble events. */
    fun alert(context: Context, title: String, text: String, id: Int = text.hashCode(), channel: String = CHANNEL_ALERT) {
        try {
            val n = Notification.Builder(context, channel)
                .setSmallIcon(R.drawable.ic_stat_lumio).setContentTitle(title).setContentText(text)
                .setAutoCancel(true).setContentIntent(openApp(context))
                // While the screen is shared Android empties every notification that is not public. A request holds no secret: the digits are in the app.
                .setVisibility(if (channel == CHANNEL_REQUEST) Notification.VISIBILITY_PUBLIC else Notification.VISIBILITY_PRIVATE)
                .build()
            context.getSystemService(NotificationManager::class.java).notify(id, n)
        } catch (_: SecurityException) {}
    }
}
