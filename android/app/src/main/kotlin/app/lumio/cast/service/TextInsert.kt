package app.lumio.cast.service

internal object TextInsert {
    /** Puts [text] in the place of the selection, or at the end when there is none. Returns everything and the place behind it. */
    fun at(old: String, start: Int, end: Int, text: String): Pair<String, Int> {
        val known = start in 0..old.length && end in 0..old.length
        val from = if (known) minOf(start, end) else old.length
        val to = if (known) maxOf(start, end) else old.length
        return old.substring(0, from) + text + old.substring(to) to from + text.length
    }
}
