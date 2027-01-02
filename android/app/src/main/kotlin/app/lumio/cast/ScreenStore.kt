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

    /** The device was taken out of the list, and nothing of its screen stays behind. */
    fun forget(fingerprint: String) {
        pictures.remove(fingerprint)
        val file = file(fingerprint) ?: return
        disk.execute { file.delete() }
    }

    /** Copies what the surface shows now. Nobody waits for it; the request itself can block until the copy is made, so the main thread does not make it. */
    fun take(fingerprint: String, view: SurfaceView?) {
        val w = view?.width ?: 0
        val h = view?.height ?: 0
        val surface = view?.holder?.surface
        if (surface == null || w < 2 || h < 2 || !surface.isValid) return
        val k = (LONG_SIDE.toFloat() / maxOf(w, h)).coerceAtMost(1f)
        disk.execute {
            val target = Bitmap.createBitmap((w * k).toInt().coerceAtLeast(2), (h * k).toInt().coerceAtLeast(2), Bitmap.Config.ARGB_8888)
            try {
                PixelCopy.request(surface, target, { result -> if (result == PixelCopy.SUCCESS) put(fingerprint, target) }, main)
            } catch (_: IllegalArgumentException) {} // the surface went away in between
        }
    }

    private fun file(fingerprint: String): File? =
        folder?.let { dir -> fingerprint.filter { it.isLetterOrDigit() }.take(32).takeIf { it.isNotEmpty() }?.let { File(dir, "$it.jpg") } }
}
