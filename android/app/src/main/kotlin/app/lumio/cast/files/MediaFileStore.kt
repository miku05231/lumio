package app.lumio.cast.files

import android.content.ContentValues
import android.content.Context
import android.os.Environment
import android.os.Handler
import android.os.Looper
import android.provider.MediaStore
import android.webkit.MimeTypeMap
import app.lumio.core.FileNames
import app.lumio.core.FileStore
import app.lumio.core.IncomingFile
import app.lumio.core.Log
import java.io.File
import java.io.IOException
import java.io.RandomAccessFile

/**
 * Incoming files are assembled in app-private storage and only published into the public
 * Download/Lumio collection once the sender has finished. MediaStore owns the final copy, so no
 * storage permission is needed on API 29+.
 */
class MediaFileStore(private val context: Context) : FileStore {
    private val dir = File(context.filesDir, "incoming").apply { mkdirs() }
    private val lock = Any()

    init {
        // Up to 1.1.1 the parts were written wrongly; nothing can go on from them.
        try { dir.listFiles { f -> f.name.endsWith(".part") }?.forEach { it.delete() } } catch (_: Exception) {}
    }

    private fun partFile(key: String): File {
        val safe = key.replace(Regex("[^A-Za-z0-9_-]"), "_").take(80).ifEmpty { "file" }
        return File(dir, "$safe.part2")
    }

    override fun begin(key: String, name: String, size: Long): IncomingFile {
        synchronized(lock) {
            val file = partFile(key)
            val clean = FileNames.clean(name)
            return Incoming(file, clean, size)
        }
    }

    private inner class Incoming(private val file: File, private val name: String, private val total: Long) : IncomingFile {
        private var raf: RandomAccessFile? = null
        private var committed = false
        private var closed = false
        override val existing: Long

        init {
            val r = RandomAccessFile(file, "rw")
            // A sender never resumes a partial larger than the announced file.
            if (r.length() > total) r.setLength(0)
            existing = r.length()
            raf = r
        }

        override fun readExisting(sink: (ByteArray, Int) -> Unit) {
            val r = raf ?: throw IOException("文件已关闭")
            val want = existing.coerceAtMost(r.length())
            r.seek(0)
            val buf = ByteArray(64 * 1024)
            var left = want
            while (left > 0) {
                val n = r.read(buf, 0, minOf(buf.size.toLong(), left).toInt())
                if (n <= 0) break
                sink(buf, n)
                left -= n
            }
            // Writes start at the resume point; the caller controls the offsets it asks for.
        }

        override fun write(data: ByteArray, at: Int, length: Int) {
            val r = raf ?: throw IOException("文件已关闭")
            synchronized(this) {
                // [at] counts in the buffer. The file grows at its end, where opening or readExisting has left it.
                r.write(data, at, length)
            }
        }

        override fun commit(): String {
            if (committed) return location ?: ""
            val r = raf ?: throw IOException("文件已关闭")
            r.close()
            raf = null
            val finished = File(file.absolutePath)
            val resolver = context.contentResolver
            val rel = "${Environment.DIRECTORY_DOWNLOADS}/Lumio/"
            val taken = HashSet<String>()
            try {
                resolver.query(
                    MediaStore.Downloads.EXTERNAL_CONTENT_URI,
                    arrayOf(MediaStore.Downloads.DISPLAY_NAME),
                    "${MediaStore.Downloads.RELATIVE_PATH} = ?", arrayOf(rel), null,
                )?.use { c ->
                    while (c.moveToNext()) c.getString(0)?.let(taken::add)
                }
            } catch (e: Exception) {
                Log.w("Files", "could not list existing downloads: ${e.message}")
            }
            val finalName = FileNames.unique(name, taken::contains)
            val mime = MimeTypeMap.getSingleton().getMimeTypeFromExtension(finalName.substringAfterLast('.', "").lowercase())
                ?: "application/octet-stream"
            val values = ContentValues().apply {
                put(MediaStore.MediaColumns.DISPLAY_NAME, finalName)
                put(MediaStore.MediaColumns.MIME_TYPE, mime)
                put(MediaStore.MediaColumns.RELATIVE_PATH, rel)
                put(MediaStore.MediaColumns.IS_PENDING, 1)
            }
            val collection = MediaStore.Downloads.EXTERNAL_CONTENT_URI
            val uri = resolver.insert(collection, values) ?: throw IOException("无法在下载目录创建文件")
            try {
                resolver.openOutputStream(uri, "w").use { out ->
                    if (out == null) throw IOException("无法写入下载目录")
                    finished.inputStream().use { input -> input.copyTo(out, 128 * 1024) }
                }
                val done = ContentValues().apply { put(MediaStore.MediaColumns.IS_PENDING, 0) }
                resolver.update(uri, done, null, null)
            } catch (e: Exception) {
                try { resolver.delete(uri, null, null) } catch (_: Exception) {}
                throw if (e is IOException) e else IOException("保存到下载目录失败", e)
            }
            committed = true
            location = "下载/Lumio/$finalName"
            finished.delete()
            return location ?: ""
        }

        override fun close(keep: Boolean) {
            if (closed) return
            closed = true
            try { raf?.close() } catch (_: Exception) {}
            raf = null
            if (!keep && !committed) file.delete()
        }

        private var location: String? = null
    }
}
