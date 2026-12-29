package app.lumio.cast.session

import app.lumio.core.Json
import app.lumio.core.JsonObject
import app.lumio.core.PadButton
import app.lumio.core.bool
import app.lumio.core.double
import app.lumio.core.int
import app.lumio.core.list
import app.lumio.core.str
import kotlin.math.roundToInt

/** What a control on the glass does. */
enum class ControlKind { STICK_LEFT, STICK_RIGHT, DPAD, PAD_BUTTON, TRIGGER_LEFT, TRIGGER_RIGHT, KEYS, MACRO }

/** One instruction in a key macro. [TAP] holds the key for [OverlayLayout.TAP_HOLD_MS]. */
enum class MacroAction(val code: Int) { DOWN(1), UP(2), TAP(3), PAUSE(4) }

/** A macro is data only: it is validated before it ever reaches a key sender. */
data class MacroStep(val action: MacroAction, val key: Int = 0, val ms: Int = 0) {
    fun toJson(): JsonObject = mapOf("op" to action.name, "key" to key, "ms" to ms)
}

/** One control. The centre lies at [x], [y] as a share of the screen, so a layout fits every size. */
data class OverlayControl(
    val id: Int, val kind: ControlKind, val label: String, val x: Float, val y: Float, val scale: Float = 1f,
    val button: Int = 0, val keys: List<Int> = emptyList(), val latch: Boolean = false, val macro: List<MacroStep> = emptyList(),
) {
    fun toJson(): JsonObject = mapOf(
        "id" to id, "kind" to kind.name, "label" to label, "x" to x, "y" to y, "scale" to scale, "button" to button, "keys" to keys, "latch" to latch,
        "macro" to macro.map { it.toJson() },
    )
}

data class OverlayLayout(val controls: List<OverlayControl> = emptyList(), val opacity: Float = 0.6f) {
    fun toJson(): JsonObject = mapOf("controls" to controls.map { it.toJson() }, "opacity" to opacity)

    fun with(control: OverlayControl) = copy(controls = controls.map { if (it.id == control.id) control else it })
    fun without(id: Int) = copy(controls = controls.filter { it.id != id })
    fun plus(make: (Int) -> OverlayControl) = copy(controls = controls + make((controls.maxOfOrNull { it.id } ?: 0) + 1))

    /**
     * One compact, versioned line to pass a layout on. Numbers are fixed point
     * (positions per mille, scale and opacity per cent) so the text stays short.
     */
    fun share(): String {
        val rows = controls.map { c ->
            listOf(
                c.id, c.kind.ordinal, c.label, (c.x.coerceIn(0f, 1f) * 1000f).roundToInt(),
                (c.y.coerceIn(0f, 1f) * 1000f).roundToInt(), (c.scale.coerceIn(0.5f, 2.5f) * 100f).roundToInt(),
                c.button, c.keys, if (c.latch) 1 else 0,
                c.macro.takeIf { it.isNotEmpty() }?.map { m ->
                    if (m.action == MacroAction.PAUSE) listOf(m.action.code, m.ms) else listOf(m.action.code, m.key)
                },
            )
        }
        return HEADER + Json.write(mapOf("o" to (opacity.coerceIn(0.15f, 1f) * 100f).roundToInt(), "c" to rows))
    }

    companion object {
        private const val PREFIX = "lumio-layout:"
        private const val VERSION = 2
        private const val HEADER = "$PREFIX$VERSION:"
        private const val MAX_CONTROLS = 60
        private const val MAX_TEXT = 20_000
        const val MAX_MACRO_STEPS = 64
        const val MAX_MACRO_MS = 10_000
        const val TAP_HOLD_MS = 35
        const val MACRO_PAUSE_MS = 350

        /** Wall-clock time one pass over [steps] needs, including the hold of every tap. */
        fun macroDurationMs(steps: List<MacroStep>): Int =
            steps.sumOf { if (it.action == MacroAction.TAP) TAP_HOLD_MS else if (it.action == MacroAction.PAUSE) it.ms else 0 }

        private fun isKeyboardKey(key: Int): Boolean = key in Vk.names && key > 0 && key < Vk.MOUSE_LEFT

        /** The single validation rule used by the clipboard importer and the macro editor. */
        fun validMacro(steps: List<MacroStep>): Boolean {
            if (steps.isEmpty() || steps.size > MAX_MACRO_STEPS) return false
            var hasKey = false
            for (step in steps) when (step.action) {
                MacroAction.DOWN, MacroAction.UP, MacroAction.TAP -> {
                    if (!isKeyboardKey(step.key) || step.ms != 0) return false
                    hasKey = true
                }
                MacroAction.PAUSE -> if (step.key != 0 || step.ms !in 1..MAX_MACRO_MS) return false
            }
            return hasKey && macroDurationMs(steps) <= MAX_MACRO_MS
        }

        private fun macroOf(value: Any?): List<MacroStep>? {
            val rows = value as? List<*> ?: return null
            if (rows.size !in 1..MAX_MACRO_STEPS) return null
            val steps = rows.map { row ->
                val pair = row as? List<*> ?: return null
                if (pair.size != 2) return null
                val op = (pair[0] as? Long)?.toInt() ?: return null
                val arg = (pair[1] as? Long)?.toInt() ?: return null
                when (MacroAction.entries.firstOrNull { it.code == op }) {
                    MacroAction.DOWN, MacroAction.UP, MacroAction.TAP -> MacroStep(MacroAction.entries.first { it.code == op }, key = arg)
                    MacroAction.PAUSE -> MacroStep(MacroAction.PAUSE, ms = arg)
                    null -> return null
                }
            }
            return steps.takeIf { validMacro(it) }
        }

        /** Strict reader for the versioned share text. Unknown versions, extra fields and bad values are refused. */
        private fun parseShared(payload: String): OverlayLayout? {
            val root = Json.parseObject(payload)
            if (root.keys != setOf("o", "c")) return null
            // Json.write is canonical and compact. Comparing with it also refuses duplicate JSON keys.
            if (Json.write(root) != payload) return null
            val opacity = (root["o"] as? Long)?.toInt() ?: return null
            if (opacity !in 15..100) return null
            val rows = root["c"] as? List<*> ?: return null
            if (rows.isEmpty() || rows.size > MAX_CONTROLS) return null
            val ids = HashSet<Int>()
            val controls = rows.map { row ->
                val c = row as? List<*> ?: return null
                if (c.size != 10) return null
                val id = (c[0] as? Long)?.toInt() ?: return null
                val kindIndex = (c[1] as? Long)?.toInt() ?: return null
                if (id !in 1..100_000 || !ids.add(id)) return null
                val kind = ControlKind.entries.getOrNull(kindIndex) ?: return null
                val label = c[2] as? String ?: return null
                if (label.length > 12 || label.any { it < ' ' || it == '\u007f' }) return null
                val x = (c[3] as? Long)?.toInt() ?: return null
                val y = (c[4] as? Long)?.toInt() ?: return null
                val scale = (c[5] as? Long)?.toInt() ?: return null
                if (x !in 0..1000 || y !in 0..1000 || scale !in 50..250) return null
                val button = (c[6] as? Long)?.toInt() ?: return null
                if (button !in 0..0xFFFF || (kind == ControlKind.PAD_BUTTON && button == 0) || (kind != ControlKind.PAD_BUTTON && button != 0)) return null
                val keyRows = c[7] as? List<*> ?: return null
                if (keyRows.size > 4) return null
                val keys = keyRows.map { raw ->
                    val key = (raw as? Long)?.toInt() ?: return null
                    if (!isKeyboardKey(key)) return null
                    key
                }
                if (keys.toSet().size != keys.size) return null
                if ((kind == ControlKind.KEYS) != keys.isNotEmpty()) return null
                val latch = (c[8] as? Long)?.toInt() ?: return null
                if (latch !in 0..1) return null
                val steps = if (c[9] == null) emptyList() else macroOf(c[9]) ?: return null
                if ((kind == ControlKind.MACRO) != steps.isNotEmpty()) return null
                OverlayControl(id, kind, label, x / 1000f, y / 1000f, scale / 100f, button, keys, latch == 1, steps)
            }
            return OverlayLayout(controls, opacity / 100f)
        }

        fun of(o: JsonObject): OverlayLayout = OverlayLayout(
            o.list("controls").take(MAX_CONTROLS).mapNotNull { item ->
                @Suppress("UNCHECKED_CAST") val c = item as? JsonObject ?: return@mapNotNull null
                OverlayControl(
                    c.int("id") ?: return@mapNotNull null,
                    ControlKind.entries.firstOrNull { it.name == c.str("kind") } ?: return@mapNotNull null,
                    c.str("label").orEmpty().take(12), (c.double("x") ?: 0.5).toFloat().coerceIn(0f, 1f), (c.double("y") ?: 0.5).toFloat().coerceIn(0f, 1f),
                    (c.double("scale") ?: 1.0).toFloat().coerceIn(0.5f, 2.5f), c.int("button") ?: 0,
                    c.list("keys").mapNotNull { (it as? Number)?.toInt()?.takeIf { k -> k in Vk.names } }.take(4), c.bool("latch") ?: false,
                    c.list("macro").mapNotNull { item ->
                        val step = item as? JsonObject ?: return@mapNotNull null
                        val action = MacroAction.entries.firstOrNull { it.name == step.str("op") } ?: return@mapNotNull null
                        MacroStep(action, step.int("key") ?: 0, step.int("ms") ?: 0)
                    }.let { if (validMacro(it)) it else emptyList() },
                )
            }.distinctBy { it.id },
            (o.double("opacity") ?: 0.6).toFloat().coerceIn(0.15f, 1f),
        )

        /** Reads what [share] wrote, or null. Import never evaluates text and never changes a layout by itself. */
        fun parse(text: String): OverlayLayout? {
            val t = text.trim()
            if (!t.startsWith(HEADER) || t.length > MAX_TEXT) return null
            return try {
                parseShared(t.removePrefix(HEADER))
            } catch (_: Exception) {
                null
            }
        }

        val gamepad = OverlayLayout(
            listOf(
                OverlayControl(1, ControlKind.STICK_LEFT, "L", 0.13f, 0.615f),
                OverlayControl(2, ControlKind.DPAD, "", 0.40f, 0.80f),
                OverlayControl(3, ControlKind.STICK_RIGHT, "R", 0.72f, 0.92f),
                OverlayControl(4, ControlKind.PAD_BUTTON, "Y", 0.87f, 0.45f, 0.9f, button = PadButton.Y),
                OverlayControl(5, ControlKind.PAD_BUTTON, "X", 0.785f, 0.543f, 0.9f, button = PadButton.X),
                OverlayControl(6, ControlKind.PAD_BUTTON, "B", 0.94f, 0.61f, 0.9f, button = PadButton.B),
                OverlayControl(7, ControlKind.PAD_BUTTON, "A", 0.87f, 0.73f, 0.9f, button = PadButton.A),
                OverlayControl(8, ControlKind.TRIGGER_LEFT, "LT", 0.07f, 0.10f),
                OverlayControl(9, ControlKind.PAD_BUTTON, "LB", 0.07f, 0.30f, button = PadButton.LB),
                OverlayControl(10, ControlKind.TRIGGER_RIGHT, "RT", 0.93f, 0.10f),
                OverlayControl(11, ControlKind.PAD_BUTTON, "RB", 0.93f, 0.295f, button = PadButton.RB),
                OverlayControl(12, ControlKind.PAD_BUTTON, "选择", 0.445f, 0.50f, 0.8f, button = PadButton.BACK),
                OverlayControl(13, ControlKind.PAD_BUTTON, "开始", 0.555f, 0.50f, 0.8f, button = PadButton.START),
                OverlayControl(14, ControlKind.PAD_BUTTON, "L3", 0.28f, 0.30f, 0.8f, button = PadButton.L3),
                OverlayControl(15, ControlKind.PAD_BUTTON, "R3", 0.72f, 0.30f, 0.8f, button = PadButton.R3),
            ),
        )

        val keys = OverlayLayout(
            listOf(
                OverlayControl(1, ControlKind.KEYS, "Esc", 0.06f, 0.16f, keys = listOf(Vk.ESC)),
                OverlayControl(2, ControlKind.KEYS, "复制", 0.94f, 0.46f, keys = listOf(Vk.CTRL, 'C'.code)),
                OverlayControl(3, ControlKind.KEYS, "粘贴", 0.94f, 0.62f, keys = listOf(Vk.CTRL, 'V'.code)),
                OverlayControl(4, ControlKind.KEYS, "撤销", 0.94f, 0.30f, keys = listOf(Vk.CTRL, 'Z'.code)),
            ),
        )
    }
}
