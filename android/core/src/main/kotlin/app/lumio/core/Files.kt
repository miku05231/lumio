package app.lumio.core

import java.io.File
import java.io.FileInputStream
import java.io.IOException
import java.io.InputStream
import java.io.RandomAccessFile
import java.security.MessageDigest
import java.util.concurrent.LinkedBlockingQueue
import java.util.concurrent.TimeUnit

/** A file the user picked. [open] may be called again when the transfer is resumed. */
interface OutgoingFile {
    val name: String
    val size: Long
    fun open(): InputStream
}

class DiskFile(private val file: File) : OutgoingFile {
    override val name: String = file.name
    override val size: Long = file.length()
    override fun open(): InputStream = FileInputStream(file)
}

/** Where received files go. */
interface FileStore {
    /** [key] is stable for the same file from the same device, so that an interrupted transfer continues. */
    fun begin(key: String, name: String, size: Long): IncomingFile
}

interface IncomingFile {
    /** Bytes kept from an earlier attempt. */
    val existing: Long
    fun readExisting(sink: (ByteArray, Int) -> Unit)
    /** Appends [length] bytes of [data], beginning with index [at] of that array. */
    fun write(data: ByteArray, at: Int, length: Int)
    /** Makes the finished file visible and returns where it is. */
    fun commit(): String
    /** [keep]: the part stays for resuming. */
    fun close(keep: Boolean)
}

object FileNames {
    private val RESERVED = Regex("(?i)(con|prn|aux|nul|com[0-9]|lpt[0-9])(\\..*)?")

    /** Drops every path part and whatever a file system could stumble over. */
    fun clean(name: String): String {
        val last = name.substringAfterLast('/').substringAfterLast('\\')
        var s = buildString {
            for (c in last) append(if (c.isISOControl() || c in "<>:\"|?*" || c == '\u202E' || c == '\u202D') '_' else c)
        }.trim().trimEnd('.', ' ')
        if (s.isEmpty() || s == "." || s == "..") s = "file"
        if (RESERVED.matches(s)) s = "_$s"
        while (s.toByteArray().size > 200) {
            val dot = s.lastIndexOf('.').takeIf { it > 0 && s.length - it <= 12 } ?: s.length
            val cut = if (dot >= 2 && Character.isLowSurrogate(s[dot - 1])) 2 else 1
            s = s.removeRange((dot - cut).coerceAtLeast(0), dot)
        }
        return s
    }

    /** `name.ext`, `name (2).ext`, `name (3).ext` … until [taken] says no. */
    fun unique(name: String, taken: (String) -> Boolean): String {
        if (!taken(name)) return name
        val dot = name.lastIndexOf('.').takeIf { it > 0 } ?: name.length
        var n = 2
        while (true) {
            val candidate = "${name.substring(0, dot)} (${n++})${name.substring(dot)}"
            if (!taken(candidate)) return candidate
        }
    }
}

/** Plain folder, for the tests and the command-line node. */
class FolderStore(private val folder: File) : FileStore {
    override fun begin(key: String, name: String, size: Long): IncomingFile {
        folder.mkdirs()
        val part = File(folder, "$name.$key.part")
        val out = RandomAccessFile(part, "rw")
        if (out.length() > size) out.setLength(0)
        return object : IncomingFile {
            override val existing = out.length()
            override fun readExisting(sink: (ByteArray, Int) -> Unit) {
                val buffer = ByteArray(64 * 1024)
                out.seek(0)
                while (true) {
                    val n = out.read(buffer)
                    if (n < 0) break
                    sink(buffer, n)
                }
            }
            override fun write(data: ByteArray, at: Int, length: Int) = out.write(data, at, length)
            override fun commit(): String {
                out.close()
                val target = File(folder, FileNames.unique(name) { File(folder, it).exists() })
                if (!part.renameTo(target)) throw IOException("cannot rename ${part.name}")
                return target.path
            }
            override fun close(keep: Boolean) {
                out.close()
                if (!keep) part.delete()
            }
        }
    }
}

/** Runs on the receiving side of a `purpose: "file"` connection. */
internal class FileReceiver(
    private val connection: ControlConnection, private val store: FileStore, private val allowed: () -> Boolean,
    private val peer: String, private val progress: (FileProgress) -> Unit,
) {
    private var file: IncomingFile? = null
    private var digest = MessageDigest.getInstance("SHA-256")
    private var transferId = -1L
    private var name = ""
    private var size = 0L
    private var done = 0L
    private var key = ""
    private var reportedMs = 0L

    fun onMessage(m: JsonObject) {
        when (m.str("t")) {
            "offer" -> offer(m)
            "done" -> finish(m)
        }
    }

    private fun offer(m: JsonObject) {
        abandon("被新的文件取代")
        transferId = m.long("transferId") ?: return
        name = FileNames.clean(m.str("name").orEmpty())
        size = m.long("size") ?: -1
        if (!allowed()) return refuse("对方没有开启接收文件")
        if (size < 0) return refuse("文件信息不完整")
        key = sha256("${connection.peerFingerprintHex}|$name|$size".toByteArray()).toHex().take(12)
        digest = MessageDigest.getInstance("SHA-256")
        try {
            val f = store.begin(key, name, size)
            file = f
            if (f.existing > 0) f.readExisting { data, n -> digest.update(data, 0, n) }
            done = f.existing
            connection.send("accept", "transferId" to transferId, "offset" to done)
            report(force = true)
        } catch (e: Exception) {
            Log.e(TAG, "cannot create $name", e)
            refuse("对方无法保存文件")
            report(error = "无法保存：${e.message}")
        }
    }

    fun onBinary(id: Long, offset: Long, data: ByteArray, at: Int, length: Int) {
        val f = file ?: return
        if (id != transferId) return
        if (offset != done || done + length > size) return fail("数据顺序有误")
        try {
            f.write(data, at, length)
        } catch (e: IOException) {
            Log.e(TAG, "write failed", e)
            return fail(if (e.message.orEmpty().contains("ENOSPC")) "存储空间不足" else "写入失败")
        }
        digest.update(data, at, length)
        done += length
        report()
    }

    private fun finish(m: JsonObject) {
        val f = file ?: return
        if (m.long("transferId") != transferId) return
        file = null
        if (done != size || digest.digest().toHex() != m.str("sha256")?.lowercase()) {
            f.close(keep = false)
            refuse("校验不一致，请重新发送")
            return report(error = "校验不一致")
        }
        try {
            val location = f.commit()
            connection.send("ok", "transferId" to transferId)
            progress(FileProgress(key, name, size, size, incoming = true, finished = true, location = location, peer = peer))
        } catch (e: Exception) {
            Log.e(TAG, "cannot finish $name", e)
            f.close(keep = false)
            refuse("对方无法保存文件")
            report(error = "无法保存：${e.message}")
        }
    }

    private fun refuse(reason: String) {
        connection.send("refuse", "transferId" to transferId, "reason" to reason)
    }

    private fun fail(reason: String) {
        file?.close(keep = false)
        file = null
        refuse(reason)
        report(error = reason)
    }

    /** The connection ended or another file begins: what arrived stays for resuming. */
    fun abandon(reason: String) {
        val f = file ?: return
        file = null
        f.close(keep = true)
        report(error = reason)
    }

    private fun report(force: Boolean = false, error: String? = null) {
        val now = System.nanoTime() / 1_000_000
        if (!force && error == null && now - reportedMs < 100) return
        reportedMs = now
        progress(FileProgress(key, name, done, size, incoming = true, finished = false, error = error, peer = peer))
    }

    private companion object { const val TAG = "FileReceiver" }
}

open class TransferException(message: String) : Exception(message)

private class Mismatch(message: String) : TransferException(message)

/** Sends files over an opened and trusted `purpose: "file"` connection. Blocks its thread. */
internal class FileSender(private val connection: ControlConnection, private val peer: String, private val progress: (FileProgress) -> Unit) {
    val inbox = LinkedBlockingQueue<JsonObject>()
    @Volatile private var cancelled = false

    fun cancel() {
        cancelled = true
        connection.close("cancelled")
    }

    fun send(files: List<OutgoingFile>, keys: List<String>) {
        val frame = ByteArray(ControlConnection.BINARY_ROOM + ControlConnection.BINARY_CHUNK)
        files.forEachIndexed { index, file ->
            val id = sha256("${file.name}|${file.size}|$index".toByteArray()).u32(0).toLong() and 0x7FFFFFFF
            // Something was wrong with what the other side had kept from before: once more from the start.
            try { sendOne(file, keys[index], id, index, files.size, frame) }
            catch (_: Mismatch) { sendOne(file, keys[index], id, index, files.size, frame) }
        }
    }

    private fun sendOne(file: OutgoingFile, key: String, id: Long, index: Int, count: Int, frame: ByteArray) {
        var done = 0L
        fun report(finished: Boolean = false) = progress(FileProgress(key, file.name, done, file.size, incoming = false, finished = finished, peer = peer))
        connection.send("offer", "transferId" to id, "name" to file.name, "size" to file.size, "index" to index, "count" to count)
        val answer = await(id, 60_000, "accept")
        val offset = answer.long("offset")?.coerceIn(0, file.size) ?: 0
        val digest = MessageDigest.getInstance("SHA-256")
        var reported = 0L
        file.open().use { input ->
            while (done < file.size) {
                if (cancelled) throw TransferException("已取消")
                // Up to the resume point the bytes only go into the hash.
                val limit = if (done < offset) minOf(offset - done, ControlConnection.BINARY_CHUNK.toLong()) else ControlConnection.BINARY_CHUNK.toLong()
                val n = input.read(frame, ControlConnection.BINARY_ROOM, minOf(limit, file.size - done).toInt())
                if (n < 0) throw TransferException("文件在发送时变短了")
                digest.update(frame, ControlConnection.BINARY_ROOM, n)
                if (done >= offset) {
                    connection.sendBinary(id, done, frame, n)
                    inbox.peek()?.let { if (it.str("t") == "refuse" || it.str("t") == "failed") await(id, 0, "ok") }
                }
                done += n
                val now = System.nanoTime() / 1_000_000
                if (now - reported >= 100) { reported = now; report() }
            }
        }
        connection.send("done", "transferId" to id, "sha256" to digest.digest().toHex())
        await(id, 120_000, "ok")
        report(finished = true)
    }

    private fun await(id: Long, timeoutMs: Long, type: String): JsonObject {
        val end = System.nanoTime() + timeoutMs * 1_000_000
        while (true) {
            val m = inbox.poll((end - System.nanoTime()).coerceAtLeast(0), TimeUnit.NANOSECONDS) ?: throw TransferException("对方没有回应")
            when {
                m === CLOSED -> throw TransferException(if (cancelled) "已取消" else "连接断开，再次发送会从中断处继续")
                // This one never says which file it is about; there is only one at a time.
                m.str("t") == "failed" -> (m.str("message")?.take(80) ?: "对方无法保存文件").let { throw if (m.str("code") == "hash") Mismatch(it) else TransferException(it) }
                m.str("t") == "refuse" && (m.long("transferId") ?: 0L) == 0L -> throw TransferException(m.str("reason")?.take(80) ?: "对方拒绝接收")
                m.long("transferId") != id -> continue
                m.str("t") == type -> return m
                m.str("t") == "refuse" -> throw TransferException(m.str("reason")?.take(80) ?: "对方拒绝接收")
            }
        }
    }

    companion object { val CLOSED: JsonObject = mapOf("t" to "closed") }
}
