package app.lumio.cast.media

import app.lumio.core.AudioReceiver
import app.lumio.core.AudioSink

/**
 * Lets sound through only while it is wanted and the app is in view. While it is shut the player is
 * stopped for good, so other apps get the audio focus back, also when the session connects again.
 */
class SoundGate(private val player: AudioSink?, on: Boolean) : AudioSink {
    private var source: AudioReceiver? = null
    private var playing = false

    var on = on
        set(value) { synchronized(this) { field = value; apply() } }
    var paused = false
        set(value) { synchronized(this) { field = value; apply() } }

    override val deviceMs: Double get() = player?.deviceMs ?: 20.0

    override fun start(source: AudioReceiver) = synchronized(this) {
        this.source = source
        playing = false
        apply()
    }

    override fun stop() = synchronized(this) {
        source = null
        apply()
    }

    private fun apply() {
        val s = source
        if (s != null && on && !paused) {
            if (!playing) { playing = true; player?.start(s) }
        } else {
            playing = false
            player?.stop()
        }
    }
}
