package app.lumio.core

/** A small strict JSON reader and writer. Objects are ordered maps, integers are Long, other numbers Double. */
object Json {
    class ParseException(message: String) : Exception(message)

    private const val MAX_DEPTH = 32

    fun parse(text: String): Any? {
        val p = Parser(text)
        val value = p.value(0)
        p.skipSpace()
        if (!p.atEnd) throw ParseException("trailing data at ${p.pos}")
        return value
    }

    fun parseObject(text: String): JsonObject =
        @Suppress("UNCHECKED_CAST") (parse(text) as? JsonObject ?: throw ParseException("not an object"))

    fun parseObject(data: ByteArray, offset: Int = 0, length: Int = data.size - offset): JsonObject =
        parseObject(String(data, offset, length, Charsets.UTF_8))

    fun write(value: Any?): String = StringBuilder(256).also { append(it, value) }.toString()

    private fun append(out: StringBuilder, value: Any?) {
        when (value) {
            null -> out.append("null")
            is String -> quote(out, value)
            is Boolean, is Int, is Long, is Short, is Byte -> out.append(value)
            is Number -> {
                val d = value.toDouble()
                if (d.isNaN() || d.isInfinite()) out.append('0') else out.append(d)
            }
            is Map<*, *> -> {
                out.append('{')
                var first = true
                for ((k, v) in value) {
                    if (!first) out.append(',')
                    first = false
                    quote(out, k.toString())
                    out.append(':')
                    append(out, v)
                }
                out.append('}')
            }
            is Iterable<*> -> {
                out.append('[')
                var first = true
                for (v in value) {
                    if (!first) out.append(',')
                    first = false
                    append(out, v)
                }
                out.append(']')
            }
            else -> throw IllegalArgumentException("cannot write ${value.javaClass}")
        }
    }

    private fun quote(out: StringBuilder, s: String) {
        out.append('"')
        for (c in s) when {
            c == '"' -> out.append("\\\"")
            c == '\\' -> out.append("\\\\")
            c == '\n' -> out.append("\\n")
            c == '\r' -> out.append("\\r")
            c == '\t' -> out.append("\\t")
            c < ' ' || c == '\u2028' || c == '\u2029' -> {
                out.append("\\u")
                val hex = c.code.toString(16)
                repeat(4 - hex.length) { out.append('0') }
                out.append(hex)
            }
            else -> out.append(c)
        }
        out.append('"')
    }

    private class Parser(private val s: String) {
        var pos = 0
        val atEnd get() = pos >= s.length

        fun fail(what: String): Nothing = throw ParseException("$what at $pos")

        fun skipSpace() {
            while (pos < s.length && s[pos].let { it == ' ' || it == '\n' || it == '\r' || it == '\t' }) pos++
        }

        fun value(depth: Int): Any? {
            if (depth > MAX_DEPTH) fail("too deep")
            skipSpace()
            if (atEnd) fail("unexpected end")
            return when (val c = s[pos]) {
                '{' -> obj(depth)
                '[' -> array(depth)
                '"' -> string()
                't' -> word("true", true)
                'f' -> word("false", false)
                'n' -> word("null", null)
                else -> if (c == '-' || c in '0'..'9') number() else fail("unexpected '$c'")
            }
        }

        private fun word(w: String, v: Any?): Any? {
            if (!s.startsWith(w, pos)) fail("unexpected token")
            pos += w.length
            return v
        }

        private fun obj(depth: Int): JsonObject {
            pos++
            val map = LinkedHashMap<String, Any?>()
            skipSpace()
            if (!atEnd && s[pos] == '}') { pos++; return map }
            while (true) {
                skipSpace()
                if (atEnd || s[pos] != '"') fail("expected key")
                val key = string()
                skipSpace()
                if (atEnd || s[pos] != ':') fail("expected ':'")
                pos++
                map[key] = value(depth + 1)
                skipSpace()
                if (atEnd) fail("unexpected end")
                when (s[pos++]) {
                    ',' -> continue
                    '}' -> return map
                    else -> { pos--; fail("expected ',' or '}'") }
                }
            }
        }

        private fun array(depth: Int): List<Any?> {
            pos++
            val list = ArrayList<Any?>()
            skipSpace()
            if (!atEnd && s[pos] == ']') { pos++; return list }
            while (true) {
                list.add(value(depth + 1))
                skipSpace()
                if (atEnd) fail("unexpected end")
                when (s[pos++]) {
                    ',' -> continue
                    ']' -> return list
                    else -> { pos--; fail("expected ',' or ']'") }
                }
            }
        }

        private fun string(): String {
            pos++
            val start = pos
            while (pos < s.length && s[pos] != '"' && s[pos] != '\\' && s[pos] >= ' ') pos++
            if (pos < s.length && s[pos] == '"') return s.substring(start, pos++)
            val out = StringBuilder(s.length.coerceAtMost(256)).append(s, start, pos)
            while (true) {
                if (atEnd) fail("open string")
                val c = s[pos++]
                when {
                    c == '"' -> return out.toString()
                    c < ' ' -> fail("control character in string")
                    c != '\\' -> out.append(c)
                    atEnd -> fail("open string")
                    else -> when (val e = s[pos++]) {
                        '"', '\\', '/' -> out.append(e)
                        'n' -> out.append('\n')
                        'r' -> out.append('\r')
                        't' -> out.append('\t')
                        'b' -> out.append('\b')
                        'f' -> out.append('\u000C')
                        'u' -> {
                            if (pos + 4 > s.length) fail("bad escape")
                            var code = 0
                            repeat(4) {
                                val digit = Character.digit(s[pos++], 16)
                                if (digit < 0) fail("bad escape")
                                code = code * 16 + digit
                            }
                            out.append(code.toChar())
                        }
                        else -> fail("bad escape")
                    }
                }
            }
        }

        private fun number(): Number {
            val start = pos
            if (s[pos] == '-') pos++
            var integral = true
            while (pos < s.length) {
                val c = s[pos]
                if (c in '0'..'9') pos++
                else if (c == '.' || c == 'e' || c == 'E' || c == '+' || c == '-') { integral = false; pos++ }
                else break
            }
            val text = s.substring(start, pos)
            if (integral) text.toLongOrNull()?.let { return it }
            return text.toDoubleOrNull() ?: fail("bad number")
        }
    }
}

typealias JsonObject = Map<String, Any?>

fun JsonObject.str(key: String): String? = this[key] as? String
fun JsonObject.long(key: String): Long? = when (val v = this[key]) {
    is Number -> v.toLong()
    is String -> v.toLongOrNull()
    else -> null
}
fun JsonObject.int(key: String): Int? = long(key)?.coerceIn(Int.MIN_VALUE.toLong(), Int.MAX_VALUE.toLong())?.toInt()
fun JsonObject.double(key: String): Double? = (this[key] as? Number)?.toDouble()
fun JsonObject.bool(key: String): Boolean? = this[key] as? Boolean
@Suppress("UNCHECKED_CAST")
fun JsonObject.obj(key: String): JsonObject? = this[key] as? JsonObject
fun JsonObject.list(key: String): List<Any?> = this[key] as? List<Any?> ?: emptyList()
