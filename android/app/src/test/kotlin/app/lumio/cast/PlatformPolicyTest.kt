package app.lumio.cast

import android.app.Activity
import android.content.ComponentName
import android.content.Context
import android.content.Intent
import android.content.pm.ActivityInfo
import android.content.pm.ApplicationInfo
import android.content.pm.PackageManager
import android.content.pm.ServiceInfo
import android.os.Build
import androidx.test.core.app.ApplicationProvider
import app.lumio.cast.service.CastService
import app.lumio.cast.service.CastState
import app.lumio.cast.service.LumioAccessibilityService
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNotNull
import org.junit.Assert.assertTrue
import org.junit.Test
import org.junit.runner.RunWith
import org.robolectric.Robolectric
import org.robolectric.RobolectricTestRunner
import org.robolectric.Shadows.shadowOf
import org.robolectric.annotation.Config

/**
 * Guards the platform-facing declarations that Robolectric can inspect without a device.
 * Projection ordering inside a live MediaProjection session is listed as phone-only coverage.
 */
@RunWith(RobolectricTestRunner::class)
@Config(sdk = [35])
class PlatformPolicyTest {
    private val context = ApplicationProvider.getApplicationContext<Context>()

    @Test fun manifestRequestsOnlyThePermissionsUsedByTheApp() {
        val info = context.packageManager.getPackageInfo(context.packageName, PackageManager.GET_PERMISSIONS)
        val requested = info.requestedPermissions.orEmpty().toSet()
        val expected = setOf(
            "android.permission.INTERNET",
            "android.permission.ACCESS_NETWORK_STATE",
            "android.permission.ACCESS_WIFI_STATE",
            "android.permission.CHANGE_WIFI_STATE",
            "android.permission.CHANGE_WIFI_MULTICAST_STATE",
            "android.permission.WAKE_LOCK",
            "android.permission.VIBRATE",
            "android.permission.POST_NOTIFICATIONS",
            "android.permission.FOREGROUND_SERVICE",
            "android.permission.FOREGROUND_SERVICE_MEDIA_PROJECTION",
            "android.permission.RECORD_AUDIO",
            // The update from GitHub; the system asks the person before every installation.
            "android.permission.REQUEST_INSTALL_PACKAGES",
        )
        assertEquals(expected, requested.filterNot { it.endsWith(".DYNAMIC_RECEIVER_NOT_EXPORTED_PERMISSION") }.toSet())
        assertFalse(requested.any { it.endsWith("EXTERNAL_STORAGE") })
        assertFalse(requested.contains("android.permission.SYSTEM_ALERT_WINDOW"))
        val application = requireNotNull(info.applicationInfo)
        assertEquals(35, application.targetSdkVersion)
        assertEquals(0, application.flags and ApplicationInfo.FLAG_ALLOW_BACKUP)
    }

    @Test fun foregroundCastServiceIsPrivateAndTypedForMediaProjection() {
        val info = context.packageManager.getServiceInfo(ComponentName(context, CastService::class.java), 0)
        assertFalse(info.exported)
        assertTrue(info.foregroundServiceType and ServiceInfo.FOREGROUND_SERVICE_TYPE_MEDIA_PROJECTION != 0)
        assertNotNull(context.getSystemService(android.media.projection.MediaProjectionManager::class.java))
    }

    @Test fun activityHandlesConfigurationChangesAndOnlyExpectedServicesAreExported() {
        val info = context.packageManager.getActivityInfo(ComponentName(context, MainActivity::class.java), 0)
        assertTrue(info.exported)
        assertEquals(ActivityInfo.LAUNCH_SINGLE_TASK, info.launchMode)
        val handled = ActivityInfo.CONFIG_ORIENTATION or ActivityInfo.CONFIG_SCREEN_SIZE or
            ActivityInfo.CONFIG_SCREEN_LAYOUT or ActivityInfo.CONFIG_SMALLEST_SCREEN_SIZE or
            ActivityInfo.CONFIG_UI_MODE or ActivityInfo.CONFIG_DENSITY or ActivityInfo.CONFIG_FONT_SCALE
        assertEquals(handled, info.configChanges and handled)
        val packageServices = context.packageManager.getPackageInfo(context.packageName, PackageManager.GET_SERVICES).services.orEmpty()
        val a11y = packageServices.first { it.name.endsWith("LumioAccessibilityService") }
        assertTrue(a11y.exported)
        assertEquals("android.permission.BIND_ACCESSIBILITY_SERVICE", a11y.permission)
        assertFalse(a11y.foregroundServiceType and ServiceInfo.FOREGROUND_SERVICE_TYPE_MEDIA_PROJECTION != 0)
        assertNotNull(context.packageManager.getServiceInfo(ComponentName(context, LumioAccessibilityService::class.java), 0))
    }

    @Test fun castServiceRefusesAMissingConsentWithoutEnteringForeground() {
        CastState.setActive(true)
        try {
            val service = Robolectric.buildService(CastService::class.java).create().get()
            assertTrue(service is CastService)
            val intent = Intent(context, CastService::class.java)
                .putExtra(CastService.EXTRA_RESULT_CODE, Activity.RESULT_CANCELED)
            assertEquals(android.app.Service.START_NOT_STICKY, service.onStartCommand(intent, 0, 1))
            assertFalse(CastState.activeFlow.value)
            assertTrue(shadowOf(service).isStoppedBySelf)
            assertEquals(null, shadowOf(service).lastForegroundNotification)
        } finally {
            CastState.setActive(false)
        }
    }
}
