package app.lumio.core

import java.io.File
import java.io.IOException

data class KnownDevice(
    val fingerprint: String, val name: String, val alias: String? = null, val kind: DeviceKind = DeviceKind.PC,
    val os: String = "", val address: String = "", val port: Int = CONTROL_PORT, val mac: String? = null, val lastSeen: Long = 0,
) {
    val id: String get() = Identity.deviceId(fingerprint)
}

/** Devices that were paired. Trust hangs on the full fingerprint. */
class TrustStore(private val file: File) {
    private val devices = LinkedHashMap<String, KnownDevice>()

    init {
        if (file.exists()) try {
            for (item in Json.parseObject(file.readText()).list("devices")) {
                @Suppress("UNCHECKED_CAST") val o = item as? JsonObject ?: continue
                val fp = o.str("fp")?.takeIf { FINGERPRINT.matches(it) } ?: continue
                devices[fp] = KnownDevice(
                    fp, o.str("name").orEmpty(), o.str("alias"), DeviceKind.of(o.str("kind")), o.str("os").orEmpty(),
                    o.str("address").orEmpty(), o.int("port") ?: CONTROL_PORT, o.str("mac"), o.long("lastSeen") ?: 0,
                )
            }
        } catch (e: Exception) {
            Log.e(TAG, "trust store is unreadable, devices must be paired again", e)
            file.renameTo(File(file.path + ".broken"))
        }
    }

    @Synchronized fun all(): List<KnownDevice> = devices.values.toList()
    @Synchronized operator fun get(fingerprint: String): KnownDevice? = devices[fingerprint]
    @Synchronized fun isTrusted(fingerprint: String): Boolean = devices.containsKey(fingerprint)

    @Synchronized
    fun put(device: KnownDevice) {
        devices[device.fingerprint] = device
        save()
    }

    /** Updates a known device only. Returns true when something worth showing changed. */
    @Synchronized
    fun update(fingerprint: String, change: (KnownDevice) -> KnownDevice): Boolean {
        val old = devices[fingerprint] ?: return false
        val new = change(old)
        if (new == old) return false
        devices[fingerprint] = new
        // The time of the last contact alone is not worth a write every three seconds.
        if (new.copy(lastSeen = old.lastSeen) != old || new.lastSeen - old.lastSeen > 60_000) save()
        return true
    }

    @Synchronized
    fun remove(fingerprint: String) {
        if (devices.remove(fingerprint) != null) save()
    }

    private fun save() {
        val json = Json.write(mapOf("devices" to devices.values.map {
            mapOf(
                "fp" to it.fingerprint, "name" to it.name, "alias" to it.alias, "kind" to it.kind.wire, "os" to it.os,
                "address" to it.address, "port" to it.port, "mac" to it.mac, "lastSeen" to it.lastSeen,
            )
        }))
        try {
            writeAtomically(file, json.toByteArray())
        } catch (e: IOException) {
            Log.e(TAG, "trust store not saved", e)
        }
    }

    companion object {
        private const val TAG = "TrustStore"
        internal val FINGERPRINT = Regex("[0-9a-f]{64}")
    }
}

fun writeAtomically(file: File, data: ByteArray) {
    file.parentFile?.mkdirs()
    val temp = File(file.path + ".tmp")
    temp.outputStream().use {
        it.write(data)
        it.fd.sync()
    }
    if (!temp.renameTo(file)) {
        // Windows does not replace on rename.
        file.delete()
        if (!temp.renameTo(file)) throw IOException("cannot replace ${file.name}")
    }
}
