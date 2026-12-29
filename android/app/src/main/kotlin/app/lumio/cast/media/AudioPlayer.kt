package app.lumio.cast.media

import android.content.Context
import android.media.AudioAttributes
import android.media.AudioFocusRequest
import android.media.AudioFormat
import android.media.AudioManager
import android.media.AudioTrack
import android.os.Process
import app.lumio.core.AUDIO_RATE
import app.lumio.core.AudioReceiver
import app.lumio.core.AudioSink
import app.lumio.core.Log

/** Low-latency playback. The blocking write to the device sets the pace of the decoder. */
class AudioPlayer(context: Context) : AudioSink {
    private val manager = context.getSystemService(AudioManager::class.java)
    private val attributes = AudioAttributes.Builder().setUsage(AudioAttributes.USAGE_GAME).setContentType(AudioAttributes.CONTENT_TYPE_MOVIE).build()
    @Volatile private var ducked = false
    @Volatile private var pausedByFocus = false
    @Volatile private var ownsFocus = false
    private val focus = AudioFocusRequest.Builder(AudioManager.AUDIOFOCUS_GAIN).setAudioAttributes(attributes)
        .setOnAudioFocusChangeListener { change -> onFocusChange(change) }.build()
    @Volatile private var thread: Thread? = null
    @Volatile override var deviceMs = 20.0
        private set

    override fun start(source: AudioReceiver) {
        stop()
        ducked = false
        pausedByFocus = false
        val granted = try {
            manager.requestAudioFocus(focus) == AudioManager.AUDIOFOCUS_REQUEST_GRANTED
        } catch (e: Exception) {
            Log.w(TAG, "audio focus request failed: ${e.message}")
            false
        }
        if (!granted) {
            Log.w(TAG, "audio focus was not granted; sound stays silent")
            return
        }
        ownsFocus = true
        thread = Thread({ play(source) }, "lumio-audio").apply { start() }
    }

    override fun stop() {
        val t = thread
        thread = null
        pausedByFocus = false
        ducked = false
        t?.interrupt()
        abandonFocus()
    }

    private fun abandonFocus() {
        if (!ownsFocus) return
        ownsFocus = false
        try { manager.abandonAudioFocusRequest(focus) } catch (_: Exception) {}
    }

    private fun onFocusChange(change: Int) {
        when (change) {
            AudioManager.AUDIOFOCUS_GAIN -> {
                ducked = false
                pausedByFocus = false
            }
            AudioManager.AUDIOFOCUS_LOSS_TRANSIENT_CAN_DUCK -> ducked = true
            AudioManager.AUDIOFOCUS_LOSS_TRANSIENT -> {
                ducked = false
                pausedByFocus = true
            }
            AudioManager.AUDIOFOCUS_LOSS -> {
                // A permanent loss belongs to another player: stop our thread and give up focus.
                val t = thread
                thread = null
                pausedByFocus = false
                ducked = false
                t?.interrupt()
                abandonFocus()
            }
        }
    }

    private fun open(): AudioTrack {
        val format = AudioFormat.Builder().setSampleRate(AUDIO_RATE).setEncoding(AudioFormat.ENCODING_PCM_16BIT)
            .setChannelMask(AudioFormat.CHANNEL_OUT_STEREO).build()
        val least = AudioTrack.getMinBufferSize(AUDIO_RATE, AudioFormat.CHANNEL_OUT_STEREO, AudioFormat.ENCODING_PCM_16BIT).coerceAtLeast(4 * 960)
        return AudioTrack.Builder().setAudioAttributes(attributes).setAudioFormat(format).setBufferSizeInBytes(least * 2)
            .setPerformanceMode(AudioTrack.PERFORMANCE_MODE_LOW_LATENCY).setTransferMode(AudioTrack.MODE_STREAM).build()
    }

    private fun play(source: AudioReceiver) {
        Process.setThreadPriority(Process.THREAD_PRIORITY_URGENT_AUDIO)
        val pcm = ShortArray(AudioReceiver.MAX_OUT * 2)
        var track: AudioTrack? = null
        try {
            var t = open()
            track = t
            // Starts with 20 ms and grows only when the device really runs dry.
            var frames = t.setBufferSizeInFrames(AUDIO_RATE / 50)
            var underruns = 0
            t.play()
            while (thread === Thread.currentThread()) {
                if (pausedByFocus) {
                    if (t.playState == AudioTrack.PLAYSTATE_PLAYING) t.pause()
                    try { Thread.sleep(8) } catch (_: InterruptedException) { break }
                    continue
                }
                if (t.playState != AudioTrack.PLAYSTATE_PLAYING) t.play()
                val n = source.next(pcm, deviceMs)
                if (ducked) for (i in 0 until n * 2) pcm[i] = (pcm[i] / 5).toShort()
                val written = t.write(pcm, 0, n * 2, AudioTrack.WRITE_BLOCKING)
                if (written < 0) {
                    // The output was unplugged or restarted by the system.
                    Log.w(TAG, "write returned $written, opening the output again")
                    t.release()
                    t = open()
                    track = t
                    t.play()
                    continue
                }
                val count = t.underrunCount
                if (count > underruns) {
                    underruns = count
                    if (frames < AUDIO_RATE / 12) frames = t.setBufferSizeInFrames(frames + AUDIO_RATE / 200)
                }
                deviceMs = frames * 1000.0 / AUDIO_RATE
            }
        } catch (e: Exception) {
            if (e !is InterruptedException) Log.e(TAG, "playback ended", e)
        } finally {
            track?.release()
        }
    }

    private companion object { const val TAG = "AudioPlayer" }
}
