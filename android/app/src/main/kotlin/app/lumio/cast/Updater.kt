package app.lumio.cast

import android.content.Context
import android.content.Intent
import android.net.Uri
import android.provider.Settings
import androidx.core.content.FileProvider
import app.lumio.core.APP_VERSION
import app.lumio.core.Log
import java.io.File
import java.io.IOException
import java.net.HttpURLConnection
import java.net.URL
import java.security.MessageDigest
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.launch
import org.json.JSONObject

data class Release(val version: String, val url: String, val sha256: String, val size: Long)

sealed interface UpdateState {
    data object Idle : UpdateState
    data object Checking : UpdateState
    data object Current : UpdateState
    data class Available(val release: Release) : UpdateState
    data class Downloading(val release: Release, val part: Float) : UpdateState
    data class Ready(val release: Release, val file: File) : UpdateState
    data class Failed(val message: String) : UpdateState
}

/** Asks GitHub for a newer version, only when the person taps the button. Android itself asks before anything is installed and
 *  accepts a package only when it is signed with the key of the installed one. */
class Updater(private val context: Context, private val scope: CoroutineScope) {
    private val _state = MutableStateFlow<UpdateState>(UpdateState.Idle)
    val state: StateFlow<UpdateState> get() = _state

    /** The one button: look, download, install, whatever comes next. */
    fun next() {
        when (val s = _state.value) {
            is UpdateState.Checking, is UpdateState.Downloading -> Unit
            is UpdateState.Available -> download(s.release)
            is UpdateState.Ready -> install(s.file)
            else -> check()
        }
    }

    private fun check() {
        _state.value = UpdateState.Checking
        scope.launch(Dispatchers.IO) {
            _state.value = try {
                val text = open(URL(RELEASES)).run { try { inputStream.bufferedReader().use { it.readText() } } finally { disconnect() } }
                val found = parse(text)
                when {
                    found == null -> UpdateState.Failed("最新版本里没有安卓安装包")
                    compare(found.version, APP_VERSION) > 0 -> UpdateState.Available(found)
                    else -> UpdateState.Current
                }
            } catch (e: IOException) {
                Log.w(TAG, "check: ${e.message}"); UpdateState.Failed("连不上 GitHub，请检查网络后再试")
            } catch (e: org.json.JSONException) {
                Log.w(TAG, "check: ${e.message}"); UpdateState.Failed("GitHub 的回答看不懂，请稍后再试")
            }
        }
    }

    private fun download(release: Release) {
        _state.value = UpdateState.Downloading(release, 0f)
        scope.launch(Dispatchers.IO) {
            val folder = File(context.cacheDir, "updates")
            val file = File(folder, "Lumio-${release.version.filter { it.isLetterOrDigit() || it == '.' }}.apk")
            // Android ends the app when the person allows it to install packages; what was fetched before is used then.
            if (holds(file, release.sha256)) {
                _state.value = UpdateState.Ready(release, file)
                launch(Dispatchers.Main) { install(file) }
                return@launch
            }
            folder.deleteRecursively(); folder.mkdirs()
            _state.value = try {
                val digest = MessageDigest.getInstance("SHA-256")
                val connection = open(URL(release.url))
                try {
                    val all = connection.contentLengthLong.takeIf { it > 0 } ?: release.size
                    connection.inputStream.use { from ->
                        file.outputStream().use { to ->
                            val buffer = ByteArray(1 shl 16)
                            var done = 0L
                            while (true) {
                                val n = from.read(buffer)
                                if (n < 0) break
                                digest.update(buffer, 0, n); to.write(buffer, 0, n); done += n
                                if (all > 0) _state.value = UpdateState.Downloading(release, (done.toFloat() / all).coerceAtMost(1f))
                            }
                        }
                    }
                } finally { connection.disconnect() }
                if (digest.digest().joinToString("") { "%02x".format(it) } == release.sha256) UpdateState.Ready(release, file)
                else { file.delete(); UpdateState.Failed("下载的文件校验失败，没有安装") }
            } catch (e: IOException) {
                Log.w(TAG, "download: ${e.message}"); file.delete(); UpdateState.Failed("下载中断了，请稍后再试")
            }
            (_state.value as? UpdateState.Ready)?.let { launch(Dispatchers.Main) { install(it.file) } }
        }
    }

    private fun install(file: File) {
        if (!file.exists()) { _state.value = UpdateState.Idle; return }
        try {
            if (!context.packageManager.canRequestPackageInstalls()) {
                // The person allows this source once. Android then ends the app; the next check finds the package again.
                context.startActivity(Intent(Settings.ACTION_MANAGE_UNKNOWN_APP_SOURCES, Uri.parse("package:${context.packageName}")).addFlags(Intent.FLAG_ACTIVITY_NEW_TASK))
                return
            }
            val uri = FileProvider.getUriForFile(context, "${context.packageName}.updates", file)
            context.startActivity(
                Intent(Intent.ACTION_VIEW).setDataAndType(uri, "application/vnd.android.package-archive")
                    .addFlags(Intent.FLAG_ACTIVITY_NEW_TASK or Intent.FLAG_GRANT_READ_URI_PERMISSION),
            )
        } catch (e: Exception) {
            Log.w(TAG, "install: ${e.message}"); _state.value = UpdateState.Failed("系统没有打开安装界面")
        }
    }

    private fun open(url: URL): HttpURLConnection {
        val c = url.openConnection() as HttpURLConnection
        c.connectTimeout = 15_000; c.readTimeout = 30_000
        c.setRequestProperty("User-Agent", "Lumio")
        if (c.responseCode != 200) { c.disconnect(); throw IOException("HTTP ${c.responseCode}") }
        return c
    }

    companion object {
        private const val TAG = "Updater"
        const val RELEASES = "https://api.github.com/repos/miku05231/lumio/releases/latest"

        fun parse(text: String): Release? {
            val root = JSONObject(text)
            val version = root.optString("tag_name").trimStart('v', 'V').ifEmpty { return null }
            val assets = root.optJSONArray("assets") ?: return null
            for (i in 0 until assets.length()) {
                val a = assets.optJSONObject(i) ?: continue
                val url = a.optString("browser_download_url")
                val digest = a.optString("digest")
                // Without a checksum, or from another place, it is not touched.
                if (a.optString("name").endsWith("-android.apk") && url.startsWith("https://github.com/") && digest.startsWith("sha256:") && digest.length == 71)
                    return Release(version, url, digest.substring(7).lowercase(), a.optLong("size"))
            }
            return null
        }

        fun holds(file: File, sha256: String): Boolean = try {
            val digest = MessageDigest.getInstance("SHA-256")
            file.inputStream().use { from ->
                val buffer = ByteArray(1 shl 16)
                while (true) { val n = from.read(buffer); if (n < 0) break; digest.update(buffer, 0, n) }
            }
            digest.digest().joinToString("") { "%02x".format(it) } == sha256
        } catch (_: IOException) { false }

        fun compare(a: String, b: String): Int {
            fun parts(s: String) = s.trimStart('v', 'V').split('-', '+')[0].split('.').map { it.toIntOrNull() ?: 0 }
            val x = parts(a); val y = parts(b)
            for (i in 0 until maxOf(x.size, y.size)) { val d = (x.getOrNull(i) ?: 0).compareTo(y.getOrNull(i) ?: 0); if (d != 0) return d }
            return 0
        }
    }
}
