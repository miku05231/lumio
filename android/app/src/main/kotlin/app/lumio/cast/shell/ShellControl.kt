package app.lumio.cast.shell

import android.content.ContentProvider
import android.content.ContentValues
import android.net.Uri
import android.os.Binder
import android.os.Bundle
import android.os.IBinder
import android.os.Parcel
import android.view.InputEvent
import app.lumio.core.Log
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow

/** The app's end of the connection to [ShellMain]. */
object ShellControl {
    private const val TAG = "LumioShell"
    private val alive = MutableStateFlow(false)
    /** True while the helper runs and full control is possible. */
    val available: StateFlow<Boolean> get() = alive
    @Volatile private var control: IBinder? = null
    /** The helper watches this binder to notice when the app has ended. */
    internal val app = Binder()

    /** [apk] is the package the helper was started from. */
    @Synchronized internal fun attach(binder: IBinder, apk: String?, own: String) {
        if (apk != own) {
            // Left over from another version of the app, or from before it was installed again.
            send(binder, ShellMain.QUIT) {}
            return
        }
        try {
            control = binder
            alive.value = true
            binder.linkToDeath({ ended(binder) }, 0)
            Log.i(TAG, "helper connected")
        } catch (_: android.os.RemoteException) { ended(binder) }
    }

    @Synchronized private fun ended(binder: IBinder) {
        if (control !== binder) return
        control = null
        alive.value = false
        Log.i(TAG, "helper ended")
    }

    fun inject(event: InputEvent) { control?.let { c -> send(c, ShellMain.EVENT) { event.writeToParcel(it, 0) } } }

    fun openNotifications() { control?.let { send(it, ShellMain.NOTIFICATIONS) {} } }

    private inline fun send(to: IBinder, code: Int, fill: (Parcel) -> Unit) {
        val data = Parcel.obtain()
        try {
            fill(data)
            // One way calls to one binder arrive in order and never make the network thread wait.
            to.transact(code, data, null, IBinder.FLAG_ONEWAY)
        } catch (e: android.os.RemoteException) {
            Log.w(TAG, "helper: ${e.message}")
        } finally { data.recycle() }
    }
}

/** Where the helper hands over its binder. Only the shell user and root get in. */
class ShellBridge : ContentProvider() {
    override fun onCreate() = true

    override fun call(method: String, arg: String?, extras: Bundle?): Bundle? {
        val uid = Binder.getCallingUid()
        if (uid != 2000 && uid != 0) throw SecurityException("only for the Lumio helper")
        if (method != "control") return null
        extras?.getBinder("control")?.let { ShellControl.attach(it, extras.getString("apk"), context!!.applicationInfo.sourceDir) }
        return Bundle().apply { putBinder("app", ShellControl.app) }
    }

    override fun query(uri: Uri, p: Array<out String>?, s: String?, a: Array<out String>?, o: String?) = null
    override fun getType(uri: Uri) = null
    override fun insert(uri: Uri, values: ContentValues?) = null
    override fun delete(uri: Uri, s: String?, a: Array<out String>?) = 0
    override fun update(uri: Uri, values: ContentValues?, s: String?, a: Array<out String>?) = 0
}
