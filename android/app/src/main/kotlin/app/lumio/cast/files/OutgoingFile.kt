package app.lumio.cast.files

import android.content.Context
import android.content.Intent
import android.net.Uri
import android.provider.OpenableColumns
import app.lumio.core.Log
import app.lumio.core.OutgoingFile
import java.io.FileNotFoundException
import java.io.IOException
import java.io.InputStream

/** A document or shared content URI opened afresh for each send attempt (resume calls open again). */
class UriOutgoingFile(private val context: Context, val uri: Uri, override val name: String, override val size: Long) : OutgoingFile {
    override fun open(): InputStream = context.contentResolver.openInputStream(uri) ?: throw FileNotFoundException("无法读取 $name")

    fun describeSize(): String = when {
        size < 0 -> "大小未知"
        size < 1024 -> "$size B"
        size < 1024 * 1024 -> "%.1f KB".format(size / 1024.0)
        size < 1024L * 1024 * 1024 -> "%.1f MB".format(size / (1024.0 * 1024))
        else -> "%.2f GB".format(size / (1024.0 * 1024 * 1024))
    }
}

object SharedFiles {
    /**
     * Resolves display name and size. Content providers are allowed to lie about size; an unknown
     * size is counted once here because the protocol announces an exact length.
     */
    fun fromUri(context: Context, uri: Uri): UriOutgoingFile? {
        var name: String? = null
        var size = -1L
        try {
            context.contentResolver.query(uri, arrayOf(OpenableColumns.DISPLAY_NAME, OpenableColumns.SIZE), null, null, null)?.use { c ->
                if (c.moveToFirst()) {
                    val ni = c.getColumnIndex(OpenableColumns.DISPLAY_NAME)
                    val si = c.getColumnIndex(OpenableColumns.SIZE)
                    if (ni >= 0 && !c.isNull(ni)) name = c.getString(ni)
                    if (si >= 0 && !c.isNull(si)) size = c.getLong(si)
                }
            }
        } catch (e: Exception) {
            Log.w("Files", "provider query failed: ${e.message}")
        }
        if (size <= 0) {
            try {
                context.contentResolver.openAssetFileDescriptor(uri, "r")?.use { fd -> if (fd.length >= 0) size = fd.length }
            } catch (_: Exception) {}
        }
        if (size < 0) {
            try {
                var count = 0L
                val buf = ByteArray(64 * 1024)
                context.contentResolver.openInputStream(uri)?.use { input ->
                    while (true) {
                        val n = input.read(buf)
                        if (n < 0) break
                        count += n
                    }
                } ?: return null
                size = count
            } catch (e: Exception) {
                Log.w("Files", "cannot open shared file: ${e.message}")
                return null
            }
        }
        if (name.isNullOrBlank()) name = uri.lastPathSegment?.substringAfterLast('/') ?: "共享文件"
        return UriOutgoingFile(context, uri, name!!, size)
    }

    /** Reads ACTION_SEND / ACTION_SEND_MULTIPLE content URIs. Returns empty for any other intent. */
    fun readIntent(context: Context, intent: Intent?): List<UriOutgoingFile> {
        if (intent == null) return emptyList()
        val uris = ArrayList<Uri>()
        when (intent.action) {
            Intent.ACTION_SEND -> {
                @Suppress("DEPRECATION") val one = intent.getParcelableExtra<Uri>(Intent.EXTRA_STREAM)
                if (one != null) uris += one
            }
            Intent.ACTION_SEND_MULTIPLE -> {
                @Suppress("DEPRECATION") val many = intent.getParcelableArrayListExtra<Uri>(Intent.EXTRA_STREAM)
                if (many != null) uris += many
            }
            else -> return emptyList()
        }
        if (uris.isEmpty()) intent.clipData?.let { clip -> for (i in 0 until clip.itemCount) clip.getItemAt(i).uri?.let(uris::add) }
        return uris.mapNotNull { fromUri(context, it) }
    }

    /** Best-effort persistable grant; some providers only grant for the lifetime of the activity. */
    fun persist(context: Context, uri: Uri) {
        try {
            context.contentResolver.takePersistableUriPermission(uri, Intent.FLAG_GRANT_READ_URI_PERMISSION)
        } catch (_: SecurityException) {
        } catch (_: IOException) {
        }
    }
}
