package local.readerdeck.engine

/**
 * Reads the /Encrypt dictionary straight from the file bytes. Port of
 * macos/ReaderDeckEngine/EncryptDictionary.swift; see there for why
 * (PDFium exposes neither the filter name nor key length, and nothing at all
 * for files it refuses such as Adobe.APS / Adobe.PubSec).
 */
object EncryptDictionary {
    fun parse(data: ByteArray): SecurityInfo? {
        val range = locate(data) ?: return null
        val top = HashMap<String, Any>()
        var cfm: String? = null
        val tok = Tokenizer(data, range.first, range.last + 1)
        var depth = 0
        var pendingKey: String? = null
        var lastName: String? = null
        while (true) {
            val t = tok.next() ?: break
            when (t) {
                Tok.DictOpen -> { depth++; if (depth > 1) pendingKey = null }
                Tok.DictClose -> depth--
                is Tok.Name -> {
                    if (lastName == "CFM" && cfm == null) cfm = t.v
                    if (depth == 1) {
                        if (pendingKey != null) { top[pendingKey] = t; pendingKey = null } else pendingKey = t.v
                    }
                    lastName = t.v
                    continue
                }
                else -> if (depth == 1 && pendingKey != null) { top[pendingKey] = t; pendingKey = null }
            }
            lastName = null
            if (depth <= 0) break
        }
        fun name(k: String) = (top[k] as? Tok.Name)?.v
        fun int(k: String) = (top[k] as? Tok.Num)?.v?.toInt()
        val filterName = name("Filter") ?: return null
        val v = int("V")
        val filter = when (filterName) {
            "Standard" -> SecurityFilter.STANDARD
            "Adobe.APS" -> SecurityFilter.ADOBE_APS
            "Adobe.PubSec" -> SecurityFilter.ADOBE_PUBSEC
            else -> SecurityFilter.OTHER
        }
        return SecurityInfo(filter, filterName, name("SubFilter"), v, int("R"),
            int("Length") ?: if (v == 1) 40 else null, cfm, int("P"))
    }

    private fun locate(b: ByteArray): IntRange? {
        val key = "/Encrypt".toByteArray()
        var end = b.size
        var keyPos = -1
        while (true) {
            val p = lastIndexOf(b, key, end)
            if (p < 0) break
            val after = p + key.size
            if (after >= b.size || isWhite(b[after]) || isDelim(b[after])) { keyPos = p; break }
            end = p + key.size - 1
        }
        if (keyPos < 0) return null
        val tok = Tokenizer(b, keyPos + key.size, minOf(b.size, keyPos + 200))
        return when (val t = tok.next()) {
            Tok.DictOpen -> extent(b, tok.pos - 2)
            is Tok.Num -> {
                val gen = tok.next() as? Tok.Num ?: return null
                if (tok.next() != Tok.Ref) return null
                val header = "${t.v.toInt()} ${gen.v.toInt()} obj".toByteArray()
                var search = b.size
                while (true) {
                    val p = lastIndexOf(b, header, search)
                    if (p < 0) return null
                    if (p == 0 || isWhite(b[p - 1])) {
                        val t2 = Tokenizer(b, p + header.size, minOf(b.size, p + header.size + 64))
                        return if (t2.next() == Tok.DictOpen) extent(b, t2.pos - 2) else null
                    }
                    search = p
                }
                @Suppress("UNREACHABLE_CODE") null
            }
            else -> null
        }
    }

    private fun extent(b: ByteArray, start: Int): IntRange? {
        val tok = Tokenizer(b, start, minOf(b.size, start + 65536))
        var depth = 0
        while (true) {
            when (tok.next() ?: return null) {
                Tok.DictOpen -> depth++
                Tok.DictClose -> { depth--; if (depth == 0) return start until tok.pos }
                else -> {}
            }
        }
    }

    private fun lastIndexOf(hay: ByteArray, needle: ByteArray, before: Int): Int {
        var i = before - needle.size
        while (i >= 0) {
            var ok = true
            for (k in needle.indices) if (hay[i + k] != needle[k]) { ok = false; break }
            if (ok) return i
            i--
        }
        return -1
    }

    internal fun isWhite(c: Byte) = c.toInt().let { it == 0 || it == 9 || it == 10 || it == 12 || it == 13 || it == 32 }
    internal fun isDelim(c: Byte) = "()<>[]{}/%".indexOf(c.toInt().toChar()) >= 0

    sealed class Tok {
        data object DictOpen : Tok(); data object DictClose : Tok(); data object Ref : Tok(); data object Other : Tok()
        data class Name(val v: String) : Tok(); data class Num(val v: Double) : Tok()
    }

    private class Tokenizer(val b: ByteArray, var pos: Int, val end: Int) {
        fun next(): Tok? {
            while (pos < end) {
                val c = b[pos]
                if (isWhite(c)) { pos++; continue }
                if (c == '%'.code.toByte()) { while (pos < end && b[pos] != 10.toByte() && b[pos] != 13.toByte()) pos++; continue }
                break
            }
            if (pos >= end) return null
            when (b[pos].toInt().toChar()) {
                '<' -> {
                    if (pos + 1 < end && b[pos + 1] == '<'.code.toByte()) { pos += 2; return Tok.DictOpen }
                    while (pos < end && b[pos] != '>'.code.toByte()) pos++
                    pos++; return Tok.Other
                }
                '>' -> {
                    if (pos + 1 < end && b[pos + 1] == '>'.code.toByte()) { pos += 2; return Tok.DictClose }
                    pos++; return Tok.Other
                }
                '[', ']' -> { pos++; return Tok.Other }
                '(' -> {
                    var depth = 0
                    while (pos < end) {
                        val d = b[pos].toInt().toChar()
                        if (d == '\\') { pos += 2; continue }
                        if (d == '(') depth++
                        if (d == ')') { depth--; if (depth == 0) { pos++; break } }
                        pos++
                    }
                    return Tok.Other
                }
                '/' -> {
                    pos++
                    val s = pos
                    while (pos < end && !isWhite(b[pos]) && !isDelim(b[pos])) pos++
                    return Tok.Name(String(b, s, pos - s, Charsets.ISO_8859_1))
                }
                else -> {
                    val s = pos
                    while (pos < end && !isWhite(b[pos]) && !isDelim(b[pos])) pos++
                    if (pos == s) { pos++; return Tok.Other }
                    val word = String(b, s, pos - s, Charsets.ISO_8859_1)
                    if (word == "R") return Tok.Ref
                    return word.toDoubleOrNull()?.let { Tok.Num(it) } ?: Tok.Other
                }
            }
        }
    }
}
