package app.lumio.interop

import app.lumio.core.*
import java.io.File
import java.util.Random
import java.util.concurrent.CopyOnWriteArrayList
import kotlin.system.exitProcess

private const val USAGE = """
Lumio interop node: talks to any implementation of docs/PROTOCOL.md with fake media.

  viewer <address[:port]> [options]     connect, pair when needed, check the stream, exit 0 when all checks hold
  send   <address[:port]> <file>...     pair when needed (over a session), then send files
  host   [options]                      wait for viewers

  --dir <folder>        identity and trusted devices            (default: interop-node)
  --name <text>         device name
  --seconds <n>         how long to run                         (viewer 10, host until stopped)
  --codecs a,b          h264,hevc,av1                           (default: all three)
  --size <w>x<h>  --fps <n>  --kbps <n>  --datagram <n>
  --no-audio
  --input               viewer: also send every kind of input, text and clipboard
  --dump <file>         viewer: write the received elementary stream
  --expect-fake         viewer: fail when frames do not carry the LFK1 check pattern
  --loss <percent>      drop received datagrams at random
  --yes                 host: accept every pairing request without asking (test networks only)
  --video <file.h264>   host: send this Annex B file in a loop instead of check patterns
  --port <n> --media-port <n> --no-discovery --no-control
"""

fun main(args: Array<String>) {
    System.setOut(java.io.PrintStream(java.io.FileOutputStream(java.io.FileDescriptor.out), true, "UTF-8"))
    Log.sink = { level, tag, message, error -> if (level != Log.Level.DEBUG) System.err.println("$level $tag: $message${error?.let { " ($it)" } ?: ""}") }
    val plain = ArrayList<String>()
    val options = HashMap<String, String>()
    val flags = setOf("no-audio", "input", "expect-fake", "yes", "no-discovery", "no-control")
    var i = 0
    while (i < args.size) {
        val a = args[i++]
        if (!a.startsWith("--")) plain += a
        else if (a.drop(2) in flags) options[a.drop(2)] = "true"
        else options[a.drop(2)] = args.getOrNull(i++) ?: usage("missing value for $a")
    }
    options["loss"]?.toDoubleOrNull()?.let { percent ->
        val random = Random(1)
        ViewerMedia.inboundFilter = { _, _ -> random.nextDouble() * 100 >= percent }
    }
    when (plain.firstOrNull()) {
        "viewer" -> exitProcess(viewer(plain.getOrNull(1) ?: usage("address is missing"), options))
        "send" -> exitProcess(send(plain.getOrNull(1) ?: usage("address is missing"), plain.drop(2).map(::File), options))
        "host" -> host(options)
        else -> usage(null)
    }
}

private fun usage(problem: String?): Nothing {
    if (problem != null) System.err.println(problem)
    System.err.println(USAGE)
    exitProcess(2)
}

private fun node(o: Map<String, String>, source: HostSource?): LumioNode {
    val dir = File(o["dir"] ?: "interop-node")
    return LumioNode(
        dir,
        object : NodeConfig {
            override val deviceName = o["name"] ?: "Kotlin interop"
            override val kind = DeviceKind.PHONE
            override val os = "JVM ${System.getProperty("java.version")}"
        },
        source, FolderStore(File(dir, "received")),
        controlPort = o["port"]?.toInt() ?: CONTROL_PORT, mediaPort = o["media-port"]?.toInt() ?: MEDIA_PORT,
    )
}

private fun request(o: Map<String, String>): StreamRequest {
    val (w, h) = (o["size"] ?: "1920x1080").split('x').map { it.toInt() }
    return StreamRequest(
        width = w, height = h, fps = o["fps"]?.toInt() ?: 60, bitrateKbps = o["kbps"]?.toInt() ?: 0,
        codecs = (o["codecs"] ?: "av1,hevc,h264").split(',').mapNotNull { VideoCodec.of(it) }, audio = "no-audio" !in o,
        maxDatagram = o["datagram"]?.toInt() ?: DEFAULT_MAX_DATAGRAM,
    )
}

private fun viewer(target: String, o: Map<String, String>): Int {
    val node = node(o, null)
    val dump = o["dump"]?.let { File(it).outputStream().buffered() }
    val video = CheckingSink(dump)
    val audio = CheckingAudio()
    val notices = CopyOnWriteArrayList<String>()
    val hooks = object : ViewerHooks {
        override fun onNotice(text: String) { println("notice: $text") }
        override fun onClipboardText(text: String) { notices += text; println("clipboard: ${text.take(80)}") }
        override fun onClipboardImage(png: ByteArray) { println("clipboard picture: ${png.size} bytes") }
        override fun onCursor(shape: CursorShape) { println("cursor: visible=${shape.visible} id=${shape.id} ${shape.width}x${shape.height} png=${shape.png?.size}") }
        override fun onRumble(pad: Int, low: Int, high: Int) { println("rumble: $pad $low $high") }
    }
    val session = node.connect(target, request(o), video, audio, hooks) ?: usage("bad address")
    val seconds = o["seconds"]?.toInt() ?: 10
    var phase: SessionPhase? = null
    var code: String? = null
    var streamedAt = 0L
    var inputSent = false
    var worst = 0.0
    while (true) {
        val s = session.state.value
        if (s.phase != phase) { phase = s.phase; println("phase: $phase") }
        if (s.pairingCode != null && s.pairingCode != code) { code = s.pairingCode; println("pairing code: $code") }
        if (s.phase == SessionPhase.ENDED) break
        if (s.phase == SessionPhase.STREAMING) {
            if (streamedAt == 0L) { streamedAt = System.nanoTime(); println("format: ${s.format} caps: ${s.caps} displays: ${s.displays}") }
            val t = (System.nanoTime() - streamedAt) / 1e9
            if (t >= seconds) break
            if ("input" in o && !inputSent && t > 1) { inputSent = true; exercise(session) }
            if (s.stats.rttMs > 0) worst = maxOf(worst, s.stats.rttMs)
        }
        Thread.sleep(50)
    }
    val s = session.state.value
    session.close()
    Thread.sleep(300)
    dump?.close()
    val problems = ArrayList<String>()
    if (s.endReason != null) problems += "ended: ${s.endReason}"
    if (video.frames == 0) problems += "no video"
    if ("no-audio" !in o && s.audio && audio.rms < 100) println("note: sound is silent, rms ${audio.rms.toInt()}")
    if ("expect-fake" in o && video.fake != video.frames) problems += "${video.frames - video.fake} frames without check pattern"
    problems += video.errors.take(5)
    println("result: " + Json.write(mapOf(
        "ok" to problems.isEmpty(), "problems" to problems, "frames" to video.frames, "fakeFrames" to video.fake, "keyFrames" to video.keyFrames,
        "bytes" to video.bytes, "fps" to s.stats.fps, "mbps" to s.stats.mbps, "rttMs" to s.stats.rttMs, "worstRttMs" to worst, "hostMs" to s.stats.hostMs,
        "networkMs" to s.stats.networkMs, "lossPercent" to s.stats.lossPercent, "recovered" to s.stats.recovered, "audioRms" to audio.rms,
        "audioFrames" to audio.frames, "clipboard" to notices.toList(),
    )))
    return if (problems.isEmpty()) 0 else 1
}

/** One of everything, so that the other side can log what it understood. */
private fun exercise(s: ViewerSession) {
    s.pointerAbsolute(0.25, 0.5)
    s.pointerRelative(12, -7)
    s.button(1, true, 0.25, 0.5)
    s.button(1, false, 0.25, 0.5)
    s.wheel(-120, 0)
    s.chord(0x11, 0x41)
    s.touch(0, TouchPhase.DOWN, 0.5, 0.5, 1.0)
    s.touch(0, TouchPhase.MOVE, 0.6, 0.5, 1.0)
    s.touch(0, TouchPhase.UP, 0.6, 0.5, 0.0)
    s.gamepad(0, PadState(PadButton.A, 0, 255, -32768, 32767))
    s.gamepad(0, PadState())
    s.system(SystemAction.HOME)
    s.sendText("你好，流光")
    s.sendClipboardText("来自 Kotlin 的剪贴板")
    s.sendClipboardImage(tinyPng)
    println("input sent")
}

/** 1 x 1 transparent PNG. */
val tinyPng: ByteArray = java.util.Base64.getDecoder().decode("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNk+M9QDwADhgGAWjR9awAAAABJRU5ErkJggg==")

private fun send(target: String, files: List<File>, o: Map<String, String>): Int {
    if (files.isEmpty() || files.any { !it.isFile }) usage("files are missing")
    val node = node(o, null)
    // A short session pairs the two and tells the fingerprint.
    val session = node.connect(target, request(o), CheckingSink(), null, object : ViewerHooks {}) ?: usage("bad address")
    var code: String? = null
    while (true) {
        val s = session.state.value
        if (s.pairingCode != null && s.pairingCode != code) { code = s.pairingCode; println("pairing code: $code") }
        if (node.trust.isTrusted(s.fingerprint)) break
        if (s.phase == SessionPhase.ENDED) { println("ended: ${s.endReason}"); return 1 }
        Thread.sleep(50)
    }
    val fingerprint = session.state.value.fingerprint
    session.close()
    val device = node.devices.value.first { it.fingerprint == fingerprint }
    val keys = node.sendFiles(device, files.map(::DiskFile))
    while (true) {
        val t = node.transfers.value.filter { it.key in keys }
        if (t.size == keys.size && t.all { it.finished || it.error != null }) {
            t.forEach { println("${it.name}: ${it.error ?: "ok"}, ${it.done} of ${it.size}") }
            return if (t.all { it.finished }) 0 else 1
        }
        Thread.sleep(50)
    }
}

private fun host(o: Map<String, String>) {
    val source = FakeSource(o["video"]?.let(::File), "no-control" !in o)
    val node = node(o, source)
    node.start()
    node.setHosting(true)
    if ("no-discovery" !in o) node.startDiscovery()
    println("listening on ${node.port}, ${node.identity.deviceId}, ${node.identity.fingerprint}")
    val end = o["seconds"]?.toLong()?.let { System.nanoTime() + it * 1_000_000_000 } ?: Long.MAX_VALUE
    var shown = 0
    var status: HostStatus? = null
    while (System.nanoTime() < end) {
        node.pairing.value?.let { p ->
            println("pairing: ${p.deviceName} (${p.kind}) ${p.address} code ${p.code}")
            p.answer("yes" in o)
            Thread.sleep(300)
        }
        val h = node.host.value
        if (h.phase != status?.phase || h.viewers != status?.viewers) println("host: ${h.phase} ${h.viewers} ${h.format}")
        status = h
        while (shown < source.events.size) println("event: ${source.events[shown++]}")
        source.texts.let { t -> while (t.isNotEmpty()) println("text: ${t.removeAt(0)}") }
        source.clipboard?.let { println("clipboard: $it"); source.clipboard = null }
        source.image?.let { println("clipboard picture: ${it.size} bytes"); source.image = null }
        for (f in node.transfers.value) if (f.finished || f.error != null) println("file: ${f.name} ${f.error ?: f.location}")
        if (node.transfers.value.any { it.finished || it.error != null }) node.clearTransfers()
        Thread.sleep(100)
    }
    node.stop()
    Thread.sleep(300)
    exitProcess(0)
}
