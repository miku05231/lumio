package app.lumio.cast.service

import android.app.Activity
import android.app.Notification
import android.app.Service
import android.content.Context
import android.content.Intent
import android.content.pm.ServiceInfo
import android.media.projection.MediaProjection
import android.media.projection.MediaProjectionManager
import android.os.Build
import android.os.Handler
import android.os.IBinder
import android.os.Looper
import app.lumio.cast.LumioApplication
import app.lumio.core.HostPhase
import app.lumio.core.Log
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.SupervisorJob
import kotlinx.coroutines.cancel
import kotlinx.coroutines.launch
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.asStateFlow

/**
 * Foreground service that owns a single screen-capture consent. Order matters on Android 14/15:
 * 1) the activity receives a fresh MediaProjection consent result,
 * 2) this service calls startForeground with the mediaProjection type,
 * 3) only then getMediaProjection(resultCode, data) is called (the token is used exactly once),
 * 4) a callback is registered before any virtual display is created.
 */
class CastService : Service() {
    private val main = Handler(Looper.getMainLooper())
    private val scope = CoroutineScope(SupervisorJob() + Dispatchers.Main.immediate)
    private var projection: MediaProjection? = null
    private var callback: MediaProjection.Callback? = null
    @Volatile private var stopping = false

    private val app: LumioApplication get() = application as LumioApplication

    override fun onBind(intent: Intent?): IBinder? = null

    override fun onStartCommand(intent: Intent?, flags: Int, startId: Int): Int {
        if (intent?.action == ACTION_STOP) {
            stopCast()
            return START_NOT_STICKY
        }
        if (stopping || projection != null) return START_NOT_STICKY
        if (intent == null) {
            CastState.setActive(false)
            stopSelf()
            return START_NOT_STICKY
        }
        val resultCode = intent.getIntExtra(EXTRA_RESULT_CODE, Activity.RESULT_CANCELED)
        val data: Intent? = if (Build.VERSION.SDK_INT >= 33) intent.getParcelableExtra(EXTRA_DATA, Intent::class.java)
        else @Suppress("DEPRECATION") intent.getParcelableExtra(EXTRA_DATA)
        if (resultCode != Activity.RESULT_OK || data == null) {
            Log.w(TAG, "service started without a usable consent result")
            CastState.setActive(false)
            stopSelf()
            return START_NOT_STICKY
        }
        try {
            // Step 2: enter the foreground BEFORE asking the system for the projection.
            startForeground(
                NotificationHelper.CAST_NOTIFICATION_ID,
                NotificationHelper.castNotification(this, "正在准备屏幕共享…"),
                ServiceInfo.FOREGROUND_SERVICE_TYPE_MEDIA_PROJECTION,
            )
        } catch (e: Exception) {
            Log.w(TAG, "startForeground refused: ${e.message}", e)
            CastState.setActive(false)
            stopSelf()
            return START_NOT_STICKY
        }
        try {
            // Step 3: this consent token is used once for this service instance.
            val mp = getSystemService(MediaProjectionManager::class.java).getMediaProjection(resultCode, data)
                ?: throw IllegalStateException("系统没有返回录屏会话")
            projection = mp
            val cb = object : MediaProjection.Callback() {
                override fun onStop() {
                    if (!stopping) {
                        Log.i(TAG, "screen capture ended by system or user")
                        main.post { stopCast("屏幕共享已结束") }
                    }
                }
            }
            callback = cb
            // Step 4: callback first, then the source creates any virtual display on demand.
            mp.registerCallback(cb, main)
            app.runtime.source.attachProjection(mp)
            app.runtime.source.onStopped = { stopCast() }
            app.runtime.node.setHosting(true)
            CastState.setActive(true)
            NotificationHelper.updateCast(this, "屏幕共享已开启 · 等待观看者")
            Log.i(TAG, "cast service hosting, waiting for viewers")
            scope.launch {
                app.runtime.node.host.collect { h ->
                    when (h.phase) {
                        HostPhase.LISTENING -> NotificationHelper.updateCast(this@CastService, "屏幕共享已开启 · 等待观看者", 0)
                        HostPhase.ACTIVE -> NotificationHelper.updateCast(
                            this@CastService,
                            "正在共享屏幕 · ${h.viewers.size} 台设备观看",
                            h.viewers.size,
                        )
                        HostPhase.OFF -> Unit
                    }
                }
            }
        } catch (e: Exception) {
            Log.w(TAG, "cannot start host: ${e.message}", e)
            NotificationHelper.alert(this, "无法开始投屏", e.message ?: "请重试")
            stopCast()
        }
        return START_NOT_STICKY
    }

    private fun stopCast(alert: String? = null) {
        if (Looper.myLooper() != Looper.getMainLooper()) {
            main.post { stopCast(alert) }
            return
        }
        if (stopping) return
        stopping = true
        CastState.setActive(false)
        if (alert != null) NotificationHelper.alert(this, "投屏已结束", alert)
        app.runtime.source.onStopped = null
        try { app.runtime.node.setHosting(false) } catch (e: Exception) { Log.w(TAG, "host stop: ${e.message}") }
        val mp = projection
        val cb = callback
        projection = null
        callback = null
        app.runtime.source.releaseProjection()
        if (mp != null && cb != null) try { mp.unregisterCallback(cb) } catch (_: Exception) {}
        NotificationHelper.cancelCast(this)
        try { stopForeground(STOP_FOREGROUND_REMOVE) } catch (_: Exception) {}
        stopSelf()
    }

    override fun onDestroy() {
        scope.cancel()
        CastState.setActive(false)
        if (!stopping) {
            stopping = true
            app.runtime.source.onStopped = null
            try { app.runtime.node.setHosting(false) } catch (_: Exception) {}
            app.runtime.source.releaseProjection()
            val mp = projection
            val cb = callback
            projection = null
            callback = null
            if (mp != null && cb != null) try { mp.unregisterCallback(cb) } catch (_: Exception) {}
            NotificationHelper.cancelCast(this)
        }
        try { stopForeground(STOP_FOREGROUND_REMOVE) } catch (_: Exception) {}
        super.onDestroy()
    }

    companion object {
        private const val TAG = "LumioCastService"
        const val ACTION_STOP = "app.lumio.cast.action.STOP_CAST"
        const val EXTRA_RESULT_CODE = "lumio.projection.resultCode"
        const val EXTRA_DATA = "lumio.projection.data"

        /** Called by the activity only after the user accepted a fresh system consent dialog. */
        fun start(context: Context, resultCode: Int, data: Intent) {
            val i = Intent(context, CastService::class.java)
                .putExtra(EXTRA_RESULT_CODE, resultCode)
                .putExtra(EXTRA_DATA, data)
            context.startForegroundService(i)
        }

        fun stop(context: Context) {
            context.startService(Intent(context, CastService::class.java).setAction(ACTION_STOP))
        }
    }
}

/** Process-wide truth about whether this app currently owns a screen-share consent. */
object CastState {
    private val active = MutableStateFlow(false)
    val activeFlow = active.asStateFlow()
    fun setActive(value: Boolean) { active.value = value }
}
