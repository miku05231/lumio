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
        if (settings.values.value.deviceName.isBlank()) {
            val model = Build.MODEL?.trim().orEmpty().take(18)
            settings.update { it.copy(deviceName = if (model.isBlank()) "我的 Android 手机" else model) }
        }
        runtime = LumioRuntime(this, settings)
        runtime.start()
    }

    override fun onTerminate() {
        runtime.stop()
        super.onTerminate()
    }
}
