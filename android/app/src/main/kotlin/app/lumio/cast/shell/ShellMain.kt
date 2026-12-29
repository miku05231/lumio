package app.lumio.cast.shell

import android.os.Binder
import android.os.Build
import android.os.Bundle
import android.os.IBinder
import android.os.Looper
import android.os.Parcel
import android.view.InputEvent
import kotlin.system.exitProcess

/**
 * The helper for full control. It is started over USB debugging (by the Lumio app on the computer, or by hand) and runs
 * as the shell user, who may put real input events into the system. It has no input of its own: it hands a binder to the
 * Lumio app and accepts events from that app only. It ends with the next restart of the phone.
 *
 * Start: CLASSPATH=<apk> app_process /system/bin --nice-name=lumio_control app.lumio.cast.shell.ShellMain <uid of the app>
 */
object ShellMain {
    @JvmStatic
    fun main(args: Array<String>) {
        val uid = args.firstOrNull()?.toIntOrNull() ?: exitProcess(2)
        @Suppress("DEPRECATION") Looper.prepareMainLooper()
        val control = Control(uid)
        Thread {
            while (true) {
                try {
                    val app = handOver(control)
                    val gone = Object()
                    synchronized(gone) {
                        app.linkToDeath({ synchronized(gone) { gone.notifyAll() } }, 0)
                        gone.wait()
                    }
                } catch (e: Exception) {
                    println("lumio_control: $e ${e.cause ?: ""}")
                }
                // Asking the provider would start the app, so wait until somebody has opened it again.
                do Thread.sleep(1500) while (!appRuns())
            }
        }.start()
        Looper.loop()
    }

    private fun appRuns() = try {
        ProcessBuilder("pidof", PACKAGE).start().run { waitFor() == 0 }
    } catch (_: Exception) { false }

    /** Gives the binder to the app through its content provider and returns the app's own binder. */
    private fun handOver(control: IBinder): IBinder {
        val manager = Class.forName("android.app.ActivityManager").getMethod("getService").invoke(null)!!
        val token = Binder()
        val get = manager.javaClass.methods.first { it.name == "getContentProviderExternal" }
        val holder = (if (get.parameterCount == 4) get.invoke(manager, AUTHORITY, 0, token, null) else get.invoke(manager, AUTHORITY, 0, token))
            ?: error("Lumio is not installed")
        try {
            val provider = holder.javaClass.getField("provider").apply { isAccessible = true }.get(holder) ?: error("no provider")
            val extras = Bundle().apply { putBinder("control", control); putString("apk", System.getenv("CLASSPATH")) }
            val call = provider.javaClass.methods.filter { it.name == "call" }.maxBy { it.parameterCount }
            val values: Array<Any?> = when {
                Build.VERSION.SDK_INT >= 31 -> arrayOf(
                    android.content.AttributionSource.Builder(android.os.Process.myUid()).setPackageName("com.android.shell").build(),
                    AUTHORITY, "control", null, extras,
                )
                call.parameterCount == 6 -> arrayOf("com.android.shell", null, AUTHORITY, "control", null, extras)
                else -> arrayOf("com.android.shell", AUTHORITY, "control", null, extras)
            }
            return (call.invoke(provider, *values) as Bundle?)?.getBinder("app") ?: error("the app gave no answer")
        } finally {
            try {
                manager.javaClass.methods.firstOrNull { it.name == "removeContentProviderExternal" && it.parameterCount == 2 }?.invoke(manager, AUTHORITY, token)
            } catch (_: Exception) {}
        }
    }

    private class Control(private val uid: Int) : Binder() {
        private val input: Any
        private val inject: java.lang.reflect.Method

        init {
            val service = Class.forName("android.os.ServiceManager").getMethod("getService", String::class.java).invoke(null, "input") as IBinder
            input = Class.forName("android.hardware.input.IInputManager\$Stub").getMethod("asInterface", IBinder::class.java).invoke(null, service)!!
            inject = input.javaClass.getMethod("injectInputEvent", InputEvent::class.java, Int::class.javaPrimitiveType)
        }

        override fun onTransact(code: Int, data: Parcel, reply: Parcel?, flags: Int): Boolean {
            if (getCallingUid() != uid) return false
            when (code) {
                EVENT -> {
                    val event = InputEvent.CREATOR.createFromParcel(data)
                    // The system asks who injects, and that must be this process, not the app that sent the event.
                    val caller = clearCallingIdentity()
                    try { inject.invoke(input, event, 0) } catch (e: Exception) { println("lumio_control: ${e.cause ?: e}") } finally { restoreCallingIdentity(caller) }
                }
                NOTIFICATIONS -> ProcessBuilder("cmd", "statusbar", "expand-notifications").start()
                QUIT -> exitProcess(0)
                else -> return false
            }
            return true
        }
    }

    const val PACKAGE = "app.lumio.cast"
    const val AUTHORITY = "app.lumio.cast.shell"
    const val EVENT = IBinder.FIRST_CALL_TRANSACTION
    const val NOTIFICATIONS = IBinder.FIRST_CALL_TRANSACTION + 1
    const val QUIT = IBinder.FIRST_CALL_TRANSACTION + 2
}
