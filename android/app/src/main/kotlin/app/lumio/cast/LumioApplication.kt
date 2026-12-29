package app.lumio.cast

import android.app.Application
import android.os.Build
import app.lumio.cast.service.NotificationHelper
import java.io.File

class LumioApplication : Application() {
    lateinit var settings: SettingsStore
        private set
    lateinit var runtime: LumioRuntime
        private set

    override fun onCreate() {
        super.onCreate()
        ScreenStore.open(this)
        NotificationHelper.ensureChannels(this)
        val folder = File(filesDir, "lumio").apply { mkdirs() }
        settings = SettingsStore(File(folder, "settings.json"))
        // The model is often only a code; as long as nobody chose a name, the market name is used.
        val model = Build.MODEL?.trim().orEmpty().take(18)
        val current = settings.values.value.deviceName
        if (current.isBlank() || current == model) {
            val name = marketName().take(28).ifBlank { model }.ifBlank { "我的 Android 手机" }
            if (name != current) settings.update { it.copy(deviceName = name) }
        }
        runtime = LumioRuntime(this, settings)
        runtime.start()
    }

    /** The name on the box. Android has no common place for it, each maker uses a property of its own. */
    private fun marketName(): String = try {
        listOf("ro.vivo.market.name", "ro.product.marketname", "ro.vendor.oplus.market.name", "ro.config.marketing_name").firstNotNullOfOrNull { key ->
            ProcessBuilder("/system/bin/getprop", key).start().inputStream.bufferedReader().use { it.readText() }.trim().ifEmpty { null }
        }.orEmpty()
    } catch (_: java.io.IOException) { "" }

    override fun onTerminate() {
        runtime.stop()
        super.onTerminate()
    }
}
