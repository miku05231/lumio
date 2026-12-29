package app.lumio.cast.files

import android.content.ContentProvider
import android.content.ContentValues
import android.content.Context
import android.content.pm.ProviderInfo
import android.database.Cursor
import android.net.Uri
import android.os.ParcelFileDescriptor
import android.provider.MediaStore
import androidx.test.core.app.ApplicationProvider
import java.io.ByteArrayOutputStream
import java.io.File
import org.junit.After
import org.junit.Assert.assertArrayEquals
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Before
import org.junit.Test
import org.junit.runner.RunWith
import org.robolectric.RobolectricTestRunner
import org.robolectric.annotation.Config
import org.robolectric.shadows.ShadowContentResolver

@RunWith(RobolectricTestRunner::class)
@Config(sdk = [35])
class MediaFileStoreTest {
    private lateinit var context: Context
    private lateinit var downloads: FakeDownloads

    @Before fun installFakeMediaStore() {
        context = ApplicationProvider.getApplicationContext()
        downloads = FakeDownloads()
        downloads.attachInfo(context, ProviderInfo().apply { authority = MediaStore.AUTHORITY })
        ShadowContentResolver.registerProviderInternal(MediaStore.AUTHORITY, downloads)
    }

    @After fun removeTemporaryDownload() {
        downloads.outputFile?.delete()
    }

    @Test fun aLargeFileResumesFromPrivatePartsAndIsPublishedAtomically() {
        val payload = ByteArray(5 * 1024 * 1024 + 321) { i -> ((i * 31 + 7) % 251).toByte() }
        val broken = File(File(context.filesDir, "incoming").apply { mkdirs() }, "old.part").apply { writeText("x") }
        val store = MediaFileStore(context)
        assertFalse("a part of an older version is not used", broken.exists())
        val first = 70_003
        val name = "旅行照片.bin"
        val incoming = store.begin("peer:file/1", name, payload.size.toLong())
        // As on the network: the content stands behind a header in a buffer that is used again and again.
        val header = 12
        val chunk = ByteArray(64 * 1024 + header) { 0x55 }
        val room = chunk.size - header
        var offset = 0
        while (offset < first) {
            val n = minOf(room, first - offset)
            for (i in 0 until n) chunk[header + i] = payload[offset + i]
            incoming.write(chunk, header, n)
            offset += n
        }
        incoming.close(true)
        assertFalse("nothing may be published before commit", downloads.inserted != null)

        val resumed = store.begin("peer:file/1", name, payload.size.toLong())
        assertEquals(first.toLong(), resumed.existing)
        val seen = ByteArrayOutputStream()
        resumed.readExisting { data, length -> seen.write(data, 0, length) }
        assertArrayEquals(payload.copyOfRange(0, first), seen.toByteArray())
        var written = 0
        while (offset < payload.size) {
            val n = minOf(room, payload.size - offset)
            for (i in 0 until n) chunk[header + i] = payload[offset + i]
            resumed.write(chunk, header, n)
            offset += n
            written += n
        }
        assertEquals(payload.size - first, written)
        val location = resumed.commit()
        resumed.close(false)

        val values = requireNotNull(downloads.inserted)
        assertEquals(MediaStore.Downloads.EXTERNAL_CONTENT_URI, downloads.lastRequestedInsertUri)
        assertEquals(1, values.getAsInteger(MediaStore.MediaColumns.IS_PENDING))
        assertEquals(0, requireNotNull(downloads.updated).getAsInteger(MediaStore.MediaColumns.IS_PENDING))
        assertEquals("Download/Lumio/", values.getAsString(MediaStore.MediaColumns.RELATIVE_PATH))
        val finalName = values.getAsString(MediaStore.MediaColumns.DISPLAY_NAME)
        assertEquals("下载/Lumio/$finalName", location)
        assertArrayEquals(payload, requireNotNull(downloads.outputFile).readBytes())
        assertFalse("committed bytes must not stay in private incoming storage", File(context.filesDir, "incoming/peer_file_1.part2").exists())
        assertTrue(location.contains("旅行"))
    }
}

private class FakeDownloads : ContentProvider() {
    var inserted: ContentValues? = null
    var updated: ContentValues? = null
    var outputFile: File? = null
    var lastRequestedInsertUri: Uri? = null
    val uri: Uri = Uri.parse("${MediaStore.Downloads.EXTERNAL_CONTENT_URI}/4242")

    override fun onCreate() = true
    override fun query(uri: Uri, projection: Array<out String>?, selection: String?, args: Array<out String>?, sort: String?): Cursor? = null
    override fun getType(uri: Uri) = "application/octet-stream"
    override fun insert(uri: Uri, values: ContentValues?): Uri {
        lastRequestedInsertUri = uri
        inserted = ContentValues(values)
        val file = File(requireNotNull(context).cacheDir, "lumio-test-download.bin")
        file.delete()
        outputFile = file
        return this.uri
    }
    override fun openFile(uri: Uri, mode: String): ParcelFileDescriptor {
        val file = requireNotNull(outputFile)
        val flags = ParcelFileDescriptor.MODE_CREATE or ParcelFileDescriptor.MODE_READ_WRITE or ParcelFileDescriptor.MODE_TRUNCATE
        return ParcelFileDescriptor.open(file, flags)
    }
    override fun update(uri: Uri, values: ContentValues?, selection: String?, args: Array<out String>?): Int {
        updated = ContentValues(values)
        return 1
    }
    override fun delete(uri: Uri, selection: String?, args: Array<out String>?): Int {
        outputFile?.delete()
        return 1
    }
}
