package app.lumio.cast.ui

import org.junit.Assert.assertEquals
import org.junit.Test

class FileFormatTest {
    @Test
    fun transferSizesUseReadableBinaryUnits() {
        assertEquals("", formatFileSize(-1))
        assertEquals("0 B", formatFileSize(0))
        assertEquals("1023 B", formatFileSize(1023))
        assertEquals("1.0 KB", formatFileSize(1024).decimal())
        assertEquals("1.5 KB", formatFileSize(1536).decimal())
        assertEquals("1.0 MB", formatFileSize(1024L * 1024).decimal())
        assertEquals("5.00 GB", formatFileSize(5L * 1024 * 1024 * 1024).decimal())
    }

    private fun String.decimal() = replace(',', '.')
}
