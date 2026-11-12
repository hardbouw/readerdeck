package local.readerdeck.engine

import java.io.ByteArrayOutputStream

/**
 * Drops objects PDFium re-wrote unchanged from its incremental update
 * section, so signature validators only see real edits. Port of
 * macos/ReaderDeckEngine/IncrementalPruner.swift (see there for the why).
 * Returns null when the input is not in the expected shape; the caller then
 * keeps PDFium's unpruned output.
 */
object IncrementalPruner {
    class Section(val objects: Map<Int, Pair<Int, ByteArray>>, val trailer: ByteArray)

    fun prune(original: ByteArray, output: ByteArray, reference: ByteArray): ByteArray? {
        if (output.size <= original.size || !startsWith(output, original)) return null
        if (reference.size < original.size || !startsWith(reference, original)) return null
        val out = parseSection(output, original.size) ?: return null
        val ref = parseSection(reference, original.size) ?: return null
        val originalSize = lastSize(original) ?: return null
        val kept = out.objects.filter { (num, obj) ->
            val r = ref.objects[num]
            num >= originalSize || r == null || r.first != obj.first || !trim(r.second).contentEquals(trim(obj.second))
        }
        if (kept.isEmpty()) return original
        if (kept.size == out.objects.size) return output

        val result = ByteArrayOutputStream()
        result.write(original)
        if (original.isNotEmpty() && original.last() != '\n'.code.toByte() && original.last() != '\r'.code.toByte()) result.write('\n'.code)
        val offsets = ArrayList<Triple<Int, Int, Int>>()  // num, gen, offset
        for (num in kept.keys.sorted()) {
            val (gen, bytes) = kept.getValue(num)
            offsets.add(Triple(num, gen, result.size()))
            result.write(trim(bytes))
            result.write('\n'.code)
        }
        val xrefOffset = result.size()
        val xref = StringBuilder("xref\n")
        var i = 0
        while (i < offsets.size) {
            var j = i
            while (j + 1 < offsets.size && offsets[j + 1].first == offsets[j].first + 1) j++
            xref.append("${offsets[i].first} ${j - i + 1}\n")
            for (k in i..j) xref.append(String.format("%010d %05d n\r\n", offsets[k].third, offsets[k].second))
            i = j + 1
        }
        result.write(xref.toString().toByteArray(Charsets.ISO_8859_1))
        result.write("trailer\n".toByteArray())
        result.write(out.trailer)
        result.write("\nstartxref\n$xrefOffset\n%%EOF\n".toByteArray())
        return result.toByteArray()
    }

    fun parseSection(data: ByteArray, start: Int): Section? {
        val xrefPos = lastToken("xref", data, start) ?: return null
        val trailerPos = lastToken("trailer", data, xrefPos) ?: return null
        val lines = String(data, xrefPos + 4, trailerPos - xrefPos - 4, Charsets.ISO_8859_1)
            .split('\n', '\r').map { it.trim() }.filter { it.isNotEmpty() }
        val entries = ArrayList<Triple<Int, Int, Int>>()  // num, offset, gen
        var li = 0
        while (li < lines.size) {
            val header = lines[li++].split(" ")
            if (header.size != 2) return null
            val first = header[0].toIntOrNull() ?: return null
            val count = header[1].toIntOrNull() ?: return null
            for (k in 0 until count) {
                if (li >= lines.size) return null
                val f = lines[li++].split(" ")
                if (f.size != 3) return null
                val off = f[0].toIntOrNull() ?: return null
                val gen = f[1].toIntOrNull() ?: return null
                when (f[2]) {
                    "n" -> entries.add(Triple(first + k, off, gen))
                    "f" -> if (first + k != 0) return null
                    else -> return null
                }
            }
        }
        if (entries.isEmpty() || entries.any { it.second < start || it.second >= xrefPos }) return null
        val sorted = entries.sortedBy { it.second }
        val objects = HashMap<Int, Pair<Int, ByteArray>>()
        for ((k, e) in sorted.withIndex()) {
            val end = if (k + 1 < sorted.size) sorted[k + 1].second else xrefPos
            val chunk = data.copyOfRange(e.second, end)
            val head = String(chunk, 0, minOf(32, chunk.size), Charsets.ISO_8859_1)
            if (!head.startsWith("${e.first} ${e.third} obj")) return null
            objects[e.first] = e.third to chunk
        }
        // trailer dictionary
        var p = trailerPos + 7
        while (p < data.size && data[p] != '<'.code.toByte()) p++
        var depth = 0
        var q = p
        while (q + 1 < data.size) {
            if (data[q] == '<'.code.toByte() && data[q + 1] == '<'.code.toByte()) { depth++; q += 2; continue }
            if (data[q] == '>'.code.toByte() && data[q + 1] == '>'.code.toByte()) { depth--; q += 2; if (depth == 0) break; continue }
            q++
        }
        if (depth != 0 || q <= p) return null
        return Section(objects, data.copyOfRange(p, q))
    }

    fun lastSize(data: ByteArray): Int? {
        val from = maxOf(0, data.size - 262_144)
        val text = String(data, from, data.size - from, Charsets.ISO_8859_1)
        return Regex("/Size\\s+(\\d+)").findAll(text).lastOrNull()?.groupValues?.get(1)?.toIntOrNull()
    }

    private fun lastToken(token: String, b: ByteArray, from: Int): Int? {
        val t = token.toByteArray()
        var i = b.size - t.size
        while (i >= from) {
            var ok = true
            for (k in t.indices) if (b[i + k] != t[k]) { ok = false; break }
            if (ok && (i == 0 || b[i - 1] == '\n'.code.toByte() || b[i - 1] == '\r'.code.toByte())) return i
            i--
        }
        return null
    }

    private fun startsWith(a: ByteArray, prefix: ByteArray): Boolean {
        if (a.size < prefix.size) return false
        for (i in prefix.indices) if (a[i] != prefix[i]) return false
        return true
    }

    private fun trim(d: ByteArray): ByteArray {
        var s = 0
        var e = d.size
        fun ws(b: Byte) = b == 10.toByte() || b == 13.toByte() || b == 32.toByte() || b == 9.toByte()
        while (e > s && ws(d[e - 1])) e--
        while (s < e && ws(d[s])) s++
        return d.copyOfRange(s, e)
    }
}
