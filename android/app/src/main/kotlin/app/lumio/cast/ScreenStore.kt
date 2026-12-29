package app.lumio.cast

import android.content.Context
import android.graphics.Bitmap
import android.graphics.BitmapFactory
import android.os.Handler
import android.os.Looper
import android.view.PixelCopy
import android.view.SurfaceView
import androidx.compose.runtime.mutableStateMapOf
import androidx.compose.ui.graphics.ImageBitmap
import androidx.compose.ui.graphics.asImageBitmap
import java.io.File
import java.util.concurrent.Executors

/** The last picture of each device's previous session, shown on its screen in the list. Private app storage only. */
object ScreenStore {
    private const val LONG_SIDE = 960
    private val pictures = mutableStateMapOf<String, ImageBitmap>()
    private val asked = HashSet<String>()
    private val disk = Executors.newSingleThreadExecutor { r -> Thread(r, "lumio-screens").apply { isDaemon = true } }
    private val main by lazy { Handler(Looper.getMainLooper()) }
    @Volatile private var folder: File? = null

    fun open(context: Context) { folder = File(context.filesDir, "screens").apply { mkdirs() } }

    /** Reading this in a composition also subscribes to later pictures. */
    fun of(fingerprint: String): ImageBitmap? {
        val known = pictures[fingerprint]
        if (known == null && asked.add(fingerprint)) {
            val file = file(fingerprint) ?: return null
            disk.execute {
                val bitmap = if (file.isFile) BitmapFactory.decodeFile(file.path) else null
                if (bitmap != null) main.post { pictures[fingerprint] = bitmap.asImageBitmap() }
            }
        }
        return known
    }

    fun put(fingerprint: String, bitmap: Bitmap) {
        pictures[fingerprint] = bitmap.asImageBitmap()
        val file = file(fingerprint) ?: return
        disk.execute {
            val part = File(file.path + ".part")
            val written = runCatching { part.outputStream().use { bitmap.compress(Bitmap.CompressFormat.JPEG, 82, it) } }.getOrDefault(false)
            if (!written || !part.renameTo(file)) part.delete()
        }
    }

    /** Copies what the surface shows now. [done] is always called, on the main thread. */
    fun take(fingerprint: String, view: SurfaceView?, done: () -> Unit = {}) {
        val w = view?.width ?: 0
        val h = view?.height ?: 0
        if (view == null || w < 2 || h < 2 || !view.holder.surface.isValid) { done(); return }
        val k = (LONG_SIDE.toFloat() / maxOf(w, h)).coerceAtMost(1f)
        val target = Bitmap.createBitmap((w * k).toInt().coerceAtLeast(2), (h * k).toInt().coerceAtLeast(2), Bitmap.Config.ARGB_8888)
        try {
            PixelCopy.request(view, target, { result -> if (result == PixelCopy.SUCCESS) put(fingerprint, target); done() }, main)
        } catch (_: IllegalArgumentException) { done() } // the surface went away in between
    }

    private fun file(fingerprint: String): File? =
        folder?.let { dir -> fingerprint.filter { it.isLetterOrDigit() }.take(32).takeIf { it.isNotEmpty() }?.let { File(dir, "$it.jpg") } }
}
