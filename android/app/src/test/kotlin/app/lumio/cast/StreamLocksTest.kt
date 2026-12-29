package app.lumio.cast

import android.app.Application
import android.content.Context
import android.net.wifi.WifiManager
import androidx.test.core.app.ApplicationProvider
import org.junit.Assert.assertEquals
import org.junit.Test
import org.junit.runner.RunWith
import org.robolectric.RobolectricTestRunner
import org.robolectric.Shadows.shadowOf
import org.robolectric.annotation.Config

@RunWith(RobolectricTestRunner::class)
@Config(sdk = [35], application = Application::class)
class StreamLocksTest {
    @Test fun aStreamHoldsLowLatencyAndHighPerformanceLocksAndDropsBothAtTheEnd() {
        val context = ApplicationProvider.getApplicationContext<Context>()
        val wifi = context.getSystemService(WifiManager::class.java)
        val shadow = shadowOf(wifi)
        assertEquals(0, shadow.activeLockCount)
        val locks = StreamLocks(context)
        locks.acquire()
        assertEquals(2, shadow.activeLockCount)
        locks.acquire()
        assertEquals(2, shadow.activeLockCount)
        locks.release()
        assertEquals(0, shadow.activeLockCount)
        locks.release()
        assertEquals(0, shadow.activeLockCount)
        locks.acquire()
        assertEquals(2, shadow.activeLockCount)
        locks.release()
        assertEquals(0, shadow.activeLockCount)
    }
}
