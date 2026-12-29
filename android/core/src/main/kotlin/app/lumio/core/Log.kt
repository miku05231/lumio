package app.lumio.core

/** Where the core reports what happens. The app points it at logcat, tests at the console. */
object Log {
    enum class Level { DEBUG, INFO, WARN, ERROR }

    @Volatile
    var sink: (Level, String, String, Throwable?) -> Unit = { _, _, _, _ -> }

    fun d(tag: String, message: String) = sink(Level.DEBUG, tag, message, null)
    fun i(tag: String, message: String) = sink(Level.INFO, tag, message, null)
    fun w(tag: String, message: String, error: Throwable? = null) = sink(Level.WARN, tag, message, error)
    fun e(tag: String, message: String, error: Throwable? = null) = sink(Level.ERROR, tag, message, error)
}
