package app.lumio.cast

import android.content.Context
import android.net.wifi.WifiManager

/**
 * Keeps the radio awake while a viewer session can move real-time media. Android 10+ exposes a
 * low-latency lock for the foreground; the high-performance lock covers screen-off and other
 * power states. Either call may be refused by a device or policy, so both are best-effort.
 */
internal class StreamLocks(context: Context) {
    private val wifi: WifiManager? = try {
        context.applicationContext.getSystemService(WifiManager::class.java)
    } catch (_: Exception) { null }
    private var lowLatency: WifiManager.WifiLock? = null
    private var highPerformance: WifiManager.WifiLock? = null

    fun acquire() {
        val manager = wifi ?: return
        if (lowLatency == null) try {
            lowLatency = manager.createWifiLock(
                WifiManager.WIFI_MODE_FULL_LOW_LATENCY, "lumio:stream:low-latency",
            ).apply { setReferenceCounted(false) }
        } catch (_: Exception) {}
        if (highPerformance == null) try {
            @Suppress("DEPRECATION")
            highPerformance = manager.createWifiLock(
                WifiManager.WIFI_MODE_FULL_HIGH_PERF, "lumio:stream:high-performance",
            ).apply { setReferenceCounted(false) }
        } catch (_: Exception) {}
        try { lowLatency?.let { if (!it.isHeld) it.acquire() } } catch (_: Exception) {}
        try { highPerformance?.let { if (!it.isHeld) it.acquire() } } catch (_: Exception) {}
    }

    fun release() {
        try { lowLatency?.let { if (it.isHeld) it.release() } } catch (_: Exception) {}
        try { highPerformance?.let { if (it.isHeld) it.release() } } catch (_: Exception) {}
    }
}
