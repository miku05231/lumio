package app.lumio.cast

import org.junit.Assert.assertEquals
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test
import org.junit.runner.RunWith
import org.robolectric.RobolectricTestRunner
import org.robolectric.annotation.Config

@RunWith(RobolectricTestRunner::class)
@Config(sdk = [35])
class UpdaterTest {
    private val sum = "a".repeat(64)
    private fun asset(name: String, digest: String = "sha256:$sum", host: String = "github.com") = """{"name":"$name","size":7,"digest":"$digest","browser_download_url":"https://$host/x/$name"}"""
    private fun release(vararg assets: String) = """{"tag_name":"v2.0.1","assets":[${assets.joinToString(",")}]}"""

    @Test fun takesTheAndroidPackage() {
        val r = Updater.parse(release(asset("Lumio-2.0.1-win-x64.zip"), asset("Lumio-2.0.1-android.apk")))!!
        assertEquals("2.0.1", r.version); assertEquals(sum, r.sha256); assertEquals(7L, r.size); assertTrue(r.url.endsWith("android.apk"))
    }

    @Test fun refusesWhatCannotBeChecked() {
        assertNull(Updater.parse(release(asset("Lumio-2.0.1-android.apk", digest = ""))))
        assertNull(Updater.parse(release(asset("Lumio-2.0.1-android.apk", host = "example.com"))))
        assertNull(Updater.parse(release()))
    }

    @Test fun aPackageThatWasFetchedBeforeIsUsedOnlyWhenItIsWhole() {
        val file = java.io.File.createTempFile("lumio", ".apk").apply { writeText("abc"); deleteOnExit() }
        val sha = "ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad"
        assertTrue(Updater.holds(file, sha))
        file.appendText("d")
        assertTrue(!Updater.holds(file, sha))
        file.delete()
        assertTrue(!Updater.holds(file, sha))
    }

    @Test fun comparesNumbers() {
        assertTrue(Updater.compare("1.10.0", "1.9.9") > 0)
        assertEquals(0, Updater.compare("v1.1.1", "1.1.1-debugkey"))
        assertTrue(Updater.compare("1.1.0", "1.1.1") < 0)
    }
}
