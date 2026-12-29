package app.lumio.cast.session

import android.view.KeyEvent

/** Windows virtual keys used in the app, and the way from Android key codes to them. */
object Vk {
    const val BACK = 0x08
    const val TAB = 0x09
    const val ENTER = 0x0D
    const val SHIFT = 0x10
    const val CTRL = 0x11
    const val ALT = 0x12
    const val CAPS = 0x14
    const val ESC = 0x1B
    const val SPACE = 0x20
    const val PAGE_UP = 0x21
    const val PAGE_DOWN = 0x22
    const val END = 0x23
    const val HOME = 0x24
    const val LEFT = 0x25
    const val UP = 0x26
    const val RIGHT = 0x27
    const val DOWN = 0x28
    const val PRINT = 0x2C
    const val INSERT = 0x2D
    const val DELETE = 0x2E
    const val WIN = 0x5B
    const val APPS = 0x5D
    const val F1 = 0x70
    const val VOLUME_MUTE = 0xAD
    const val VOLUME_DOWN = 0xAE
    const val VOLUME_UP = 0xAF
    const val PLAY = 0xB3

    /** Mouse buttons for custom keys. They lie outside the range of virtual keys. */
    const val MOUSE_LEFT = 0x1001
    const val MOUSE_RIGHT = 0x1002
    const val MOUSE_MIDDLE = 0x1003
    const val WHEEL_UP = 0x1011
    const val WHEEL_DOWN = 0x1012

    val names: Map<Int, String> = buildMap {
        put(CTRL, "Ctrl"); put(SHIFT, "Shift"); put(ALT, "Alt"); put(WIN, "Win"); put(ESC, "Esc"); put(TAB, "Tab"); put(CAPS, "Caps")
        put(ENTER, "Enter"); put(SPACE, "空格"); put(BACK, "退格"); put(DELETE, "Del"); put(INSERT, "Ins")
        put(HOME, "Home"); put(END, "End"); put(PAGE_UP, "PgUp"); put(PAGE_DOWN, "PgDn"); put(PRINT, "PrtSc"); put(APPS, "菜单")
        put(LEFT, "←"); put(UP, "↑"); put(RIGHT, "→"); put(DOWN, "↓")
        for (i in 0..11) put(F1 + i, "F${i + 1}")
        for (c in 'A'..'Z') put(c.code, c.toString())
        for (c in '0'..'9') put(c.code, c.toString())
        put(0xBA, ";"); put(0xBB, "="); put(0xBC, ","); put(0xBD, "-"); put(0xBE, "."); put(0xBF, "/"); put(0xC0, "`")
        put(0xDB, "["); put(0xDC, "\\"); put(0xDD, "]"); put(0xDE, "'")
        put(PLAY, "播放"); put(VOLUME_MUTE, "静音"); put(VOLUME_DOWN, "音量−"); put(VOLUME_UP, "音量+")
        put(MOUSE_LEFT, "左键"); put(MOUSE_RIGHT, "右键"); put(MOUSE_MIDDLE, "中键"); put(WHEEL_UP, "滚轮↑"); put(WHEEL_DOWN, "滚轮↓")
    }

    fun label(keys: List<Int>): String = keys.joinToString("+") { names[it] ?: "?" }
}

object KeyMap {
    private val map = HashMap<Int, Int>().apply {
        for (i in 0..25) put(KeyEvent.KEYCODE_A + i, 'A'.code + i)
        for (i in 0..9) put(KeyEvent.KEYCODE_0 + i, '0'.code + i)
        for (i in 0..11) put(KeyEvent.KEYCODE_F1 + i, Vk.F1 + i)
        for (i in 0..9) put(KeyEvent.KEYCODE_NUMPAD_0 + i, 0x60 + i)
        put(KeyEvent.KEYCODE_NUMPAD_MULTIPLY, 0x6A)
        put(KeyEvent.KEYCODE_NUMPAD_ADD, 0x6B)
        put(KeyEvent.KEYCODE_NUMPAD_SUBTRACT, 0x6D)
        put(KeyEvent.KEYCODE_NUMPAD_DOT, 0x6E)
        put(KeyEvent.KEYCODE_NUMPAD_DIVIDE, 0x6F)
        put(KeyEvent.KEYCODE_NUMPAD_ENTER, Vk.ENTER)
        put(KeyEvent.KEYCODE_NUM_LOCK, 0x90)
        put(KeyEvent.KEYCODE_SCROLL_LOCK, 0x91)
        put(KeyEvent.KEYCODE_DEL, Vk.BACK)
        put(KeyEvent.KEYCODE_FORWARD_DEL, Vk.DELETE)
        put(KeyEvent.KEYCODE_INSERT, Vk.INSERT)
        put(KeyEvent.KEYCODE_TAB, Vk.TAB)
        put(KeyEvent.KEYCODE_ENTER, Vk.ENTER)
        put(KeyEvent.KEYCODE_ESCAPE, Vk.ESC)
        put(KeyEvent.KEYCODE_SPACE, Vk.SPACE)
        put(KeyEvent.KEYCODE_MOVE_HOME, Vk.HOME)
        put(KeyEvent.KEYCODE_MOVE_END, Vk.END)
        put(KeyEvent.KEYCODE_PAGE_UP, Vk.PAGE_UP)
        put(KeyEvent.KEYCODE_PAGE_DOWN, Vk.PAGE_DOWN)
        put(KeyEvent.KEYCODE_DPAD_LEFT, Vk.LEFT)
        put(KeyEvent.KEYCODE_DPAD_UP, Vk.UP)
        put(KeyEvent.KEYCODE_DPAD_RIGHT, Vk.RIGHT)
        put(KeyEvent.KEYCODE_DPAD_DOWN, Vk.DOWN)
        put(KeyEvent.KEYCODE_SYSRQ, Vk.PRINT)
        put(KeyEvent.KEYCODE_BREAK, 0x13)
        put(KeyEvent.KEYCODE_CAPS_LOCK, Vk.CAPS)
        put(KeyEvent.KEYCODE_SHIFT_LEFT, 0xA0)
        put(KeyEvent.KEYCODE_SHIFT_RIGHT, 0xA1)
        put(KeyEvent.KEYCODE_CTRL_LEFT, 0xA2)
        put(KeyEvent.KEYCODE_CTRL_RIGHT, 0xA3)
        put(KeyEvent.KEYCODE_ALT_LEFT, 0xA4)
        put(KeyEvent.KEYCODE_ALT_RIGHT, 0xA5)
        put(KeyEvent.KEYCODE_META_LEFT, Vk.WIN)
        put(KeyEvent.KEYCODE_META_RIGHT, 0x5C)
        put(KeyEvent.KEYCODE_MENU, Vk.APPS)
        put(KeyEvent.KEYCODE_SEMICOLON, 0xBA)
        put(KeyEvent.KEYCODE_EQUALS, 0xBB)
        put(KeyEvent.KEYCODE_PLUS, 0xBB)
        put(KeyEvent.KEYCODE_COMMA, 0xBC)
        put(KeyEvent.KEYCODE_MINUS, 0xBD)
        put(KeyEvent.KEYCODE_PERIOD, 0xBE)
        put(KeyEvent.KEYCODE_SLASH, 0xBF)
        put(KeyEvent.KEYCODE_GRAVE, 0xC0)
        put(KeyEvent.KEYCODE_LEFT_BRACKET, 0xDB)
        put(KeyEvent.KEYCODE_BACKSLASH, 0xDC)
        put(KeyEvent.KEYCODE_RIGHT_BRACKET, 0xDD)
        put(KeyEvent.KEYCODE_APOSTROPHE, 0xDE)
        put(KeyEvent.KEYCODE_YEN, 0xDC)
        put(KeyEvent.KEYCODE_KATAKANA_HIRAGANA, 0x15)
        put(KeyEvent.KEYCODE_HENKAN, 0x1C)
        put(KeyEvent.KEYCODE_MUHENKAN, 0x1D)
        put(KeyEvent.KEYCODE_ZENKAKU_HANKAKU, 0x19)
        put(KeyEvent.KEYCODE_MEDIA_PLAY_PAUSE, Vk.PLAY)
        put(KeyEvent.KEYCODE_MEDIA_NEXT, 0xB0)
        put(KeyEvent.KEYCODE_MEDIA_PREVIOUS, 0xB1)
        put(KeyEvent.KEYCODE_MEDIA_STOP, 0xB2)
    }

    /** Extended keys: the scan code itself is derived by the host, only bit 15 matters. */
    private val extended = setOf(
        KeyEvent.KEYCODE_NUMPAD_ENTER, KeyEvent.KEYCODE_NUMPAD_DIVIDE,
    )

    fun virtualKey(keyCode: Int): Int? = map[keyCode]
    fun scanCode(keyCode: Int): Int = if (keyCode in extended) 0x8000 else 0

    /** US layout, for text that arrives as keys. Second: with shift. */
    private val plain = "abcdefghijklmnopqrstuvwxyz"
    fun character(vk: Int, shift: Boolean): Char? = when (vk) {
        in 0x41..0x5A -> plain[vk - 0x41].let { if (shift) it.uppercaseChar() else it }
        in 0x30..0x39 -> if (shift) ")!@#$%^&*("[vk - 0x30] else '0' + (vk - 0x30)
        in 0x60..0x69 -> '0' + (vk - 0x60)
        0x6A -> '*'
        0x6B -> '+'
        0x6D -> '-'
        0x6E -> '.'
        0x6F -> '/'
        Vk.SPACE -> ' '
        0xBA -> if (shift) ':' else ';'
        0xBB -> if (shift) '+' else '='
        0xBC -> if (shift) '<' else ','
        0xBD -> if (shift) '_' else '-'
        0xBE -> if (shift) '>' else '.'
        0xBF -> if (shift) '?' else '/'
        0xC0 -> if (shift) '~' else '`'
        0xDB -> if (shift) '{' else '['
        0xDC -> if (shift) '|' else '\\'
        0xDD -> if (shift) '}' else ']'
        0xDE -> if (shift) '"' else '\''
        else -> null
    }
}
