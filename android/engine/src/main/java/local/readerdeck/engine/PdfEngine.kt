package local.readerdeck.engine

import android.graphics.Bitmap
import android.graphics.PointF
import android.graphics.RectF
import java.io.File
import java.util.concurrent.Executors
import kotlinx.coroutines.CoroutineDispatcher
import kotlinx.coroutines.asCoroutineDispatcher
import kotlinx.coroutines.withContext

/**
 * Every PDFium call runs on this ONE thread (PDFium is not thread-safe),
 * shared by all engines: the Android counterpart of the Swift PDFiumActor.
 */
object PdfiumDispatcher {
    private val executor = Executors.newSingleThreadExecutor { r -> Thread(r, "pdfium").apply { isDaemon = true } }
    val dispatcher: CoroutineDispatcher = executor.asCoroutineDispatcher()
    @Volatile private var initialized = false

    internal fun ensureInit() {
        if (!initialized) { Native.init(); initialized = true }
    }

    val isV8: Boolean get() = Native.isV8()
}

/**
 * One open PDF. Same API and behaviour as macos PdfEngine; every method is
 * a suspend function that hops to [PdfiumDispatcher].
 */
class PdfEngine {
    private var doc = 0L
    private var source: ByteArray? = null
    private var password: String? = null

    private suspend fun <T> pdfium(block: () -> T): T = withContext(PdfiumDispatcher.dispatcher) {
        PdfiumDispatcher.ensureInit()
        block()
    }

    private fun requireDoc(): Long = if (doc != 0L) doc else throw PdfEngineException("not open")

    // ---------------------------------------------------------------- open

    suspend fun open(file: File, password: String? = null): OpenResult =
        try { open(file.readBytes(), password) } catch (e: java.io.IOException) { OpenResult.Other(2) }

    suspend fun open(data: ByteArray, password: String? = null): OpenResult = pdfium {
        closeNow()
        val h = Native.open(data, password)
        if (h == 0L) {
            when (val err = Native.lastError()) {
                4L -> if (password.isNullOrEmpty()) OpenResult.PasswordRequired else OpenResult.WrongPassword
                5L -> OpenResult.UnsupportedSecurity(EncryptDictionary.parse(data)?.filterName)
                3L -> OpenResult.Corrupt
                else -> OpenResult.Other(err)
            }
        } else {
            doc = h
            source = data
            this.password = password
            OpenResult.Ok
        }
    }

    suspend fun close() = pdfium { closeNow() }

    private fun closeNow() {
        if (doc != 0L) Native.close(doc)
        doc = 0L
        source = null
        password = null
    }

    // ---------------------------------------------------------------- info

    suspend fun pageCount(): Int = pdfium { if (doc == 0L) 0 else Native.pageCount(doc) }

    /** Page size in points, rotation applied. */
    suspend fun pageSize(index: Int): PointF = pdfium {
        val s = Native.pageSize(requireDoc(), index) ?: throw PdfEngineException("page $index out of range")
        PointF(s[0], s[1])
    }

    suspend fun formType(): FormType = pdfium {
        when (Native.formType(requireDoc())) { 1 -> FormType.ACRO_FORM; 2 -> FormType.XFA_FULL; 3 -> FormType.XFA_FOREGROUND; else -> FormType.NONE }
    }

    suspend fun xfaLoaded(): Boolean = pdfium { Native.xfaLoaded(requireDoc()) }
    suspend fun isSigned(): Boolean = pdfium { Native.signatureCount(requireDoc()) > 0 }
    suspend fun metadata(key: String): String? = pdfium { Native.metaText(requireDoc(), key).ifEmpty { null } }

    suspend fun securityInfo(): SecurityInfo = pdfium {
        val raw = source?.let { EncryptDictionary.parse(it) } ?: SecurityInfo.NONE
        raw.copy(pdfiumRevision = Native.securityRevision(requireDoc()))
    }

    // ---------------------------------------------------------------- render

    /** Renders `bitmap.width x bitmap.height` pixels of the page laid out at
     *  pageW x pageH, starting at (tileX, tileY). Bitmap must be ARGB_8888. */
    suspend fun render(index: Int, bitmap: Bitmap, pageW: Int, pageH: Int, tileX: Int = 0, tileY: Int = 0, printing: Boolean = false) = pdfium {
        if (!Native.render(requireDoc(), index, bitmap, pageW, pageH, tileX, tileY, printing)) throw PdfEngineException("render failed")
    }

    suspend fun renderPage(index: Int, widthPx: Int, heightPx: Int, printing: Boolean = false): Bitmap {
        val bmp = Bitmap.createBitmap(widthPx, heightPx, Bitmap.Config.ARGB_8888)
        render(index, bmp, widthPx, heightPx, printing = printing)
        return bmp
    }

    // ---------------------------------------------------------------- forms

    suspend fun listFormFields(page: Int): List<FormField> = pdfium { parseFields(Native.listFields(requireDoc(), page)) }

    suspend fun listAllFormFields(): List<FormField> = pdfium {
        val d = requireDoc()
        (0 until Native.pageCount(d)).flatMap { parseFields(Native.listFields(d, it)) }
    }

    suspend fun setFieldValue(name: String, value: FieldValue) = pdfium {
        val (kind, v) = when (value) {
            is FieldValue.Text -> 0 to value.text
            is FieldValue.Checked -> 1 to (if (value.on) "1" else "0")
            is FieldValue.Select -> 2 to value.option
        }
        when (Native.setFieldValue(requireDoc(), name, kind, v)) {
            0 -> Unit
            1 -> throw PdfEngineException("field not found: $name")
            else -> throw PdfEngineException("value not supported: $name <- $value")
        }
    }

    suspend fun fieldAt(page: Int, point: PointF): FieldType? = pdfium {
        val t = Native.fieldAt(requireDoc(), page, point.x.toDouble(), point.y.toDouble())
        if (t >= 0) FieldType.of(t) else null
    }

    /** kind: 0 move, 1 down, 2 up, 3 double-click (page points). */
    suspend fun formMouse(page: Int, kind: Int, point: PointF): Boolean =
        pdfium { Native.formMouse(requireDoc(), page, kind, point.x.toDouble(), point.y.toDouble()) }

    suspend fun focusedPage(): Int? = pdfium { Native.focusedPage(requireDoc()).takeIf { it >= 0 } }
    suspend fun formKey(page: Int, key: FormKey): Boolean = pdfium { Native.formKey(requireDoc(), page, key.code) }
    suspend fun formType(page: Int, text: String): Boolean = pdfium { Native.typeText(requireDoc(), page, text) }
    suspend fun killFormFocus() = pdfium { Native.killFocus(requireDoc()) }

    /** Acrobat-style tint on fillable fields; null = off (default). */
    suspend fun setFieldHighlight(rgb: Int?, alpha: Int = 90) = pdfium {
        Native.setFieldHighlight(requireDoc(), rgb ?: 0, if (rgb == null) 0 else alpha)
    }

    private fun parseFields(s: String): List<FormField> = s.split('\u001e').filter { it.isNotEmpty() }.map { rec ->
        val f = rec.split('\u0001')
        FormField(
            name = f[0], type = FieldType.of(f[1].toInt()), page = f[2].toInt(),
            bounds = RectF(f[3].toFloat(), f[4].toFloat(), f[5].toFloat(), f[6].toFloat()),  // l, b, r, t
            value = f[7], isChecked = when (f[8]) { "1" -> true; "0" -> false; else -> null },
            exportValue = f[9].ifEmpty { null }.takeIf { f[8] != "-1" },
            options = if (f[10].isEmpty()) emptyList() else f[10].split('\u0002'),
            isReadOnly = f[11] == "1",
        )
    }

    // ---------------------------------------------------------------- save

    /**
     * Full rewrite, or incremental update. With [pruneUnchanged], objects
     * PDFium re-wrote without change are dropped (keeps signatures valid
     * under strict validators; Phase 0 Q3).
     */
    suspend fun saveData(incremental: Boolean, pruneUnchanged: Boolean = true): ByteArray = pdfium {
        val d = requireDoc()
        val raw = Native.saveRaw(d, incremental) ?: throw PdfEngineException("save failed")
        val original = source
        if (!incremental || !pruneUnchanged || original == null) return@pdfium raw
        val reference = referenceSave(d, original) ?: return@pdfium raw
        IncrementalPruner.prune(original, raw, reference) ?: raw
    }

    /** Incremental save of a pristine copy after parsing the same pages. */
    private fun referenceSave(d: Long, original: ByteArray): ByteArray? {
        val ref = Native.open(original, password)
        if (ref == 0L) return null
        try {
            val count = Native.pageCount(ref)
            val probe = Bitmap.createBitmap(32, 32, Bitmap.Config.ARGB_8888)
            for (i in Native.touchedPages(d)) {
                if (i >= count) continue
                Native.loadPage(ref, i, Native.hasTextPage(d, i))
                Native.render(ref, i, probe, 32, 32, 0, 0, false)
            }
            return Native.saveRaw(ref, true)
        } finally {
            Native.close(ref)
        }
    }

    // ---------------------------------------------------------------- text & search

    suspend fun text(page: Int, start: Int = 0, count: Int = -1): String = pdfium { Native.text(requireDoc(), page, start, count) }

    suspend fun charIndexAt(page: Int, point: PointF, tolerance: Double = 6.0): Int? =
        pdfium { Native.charIndexAt(requireDoc(), page, point.x.toDouble(), point.y.toDouble(), tolerance).takeIf { it >= 0 } }

    suspend fun textRects(page: Int, start: Int, count: Int): List<RectF> = pdfium { rects(Native.textRects(requireDoc(), page, start, count)) }

    suspend fun search(query: String, matchCase: Boolean = false, wholeWord: Boolean = false, limit: Int = 2000): List<SearchHit> = pdfium {
        if (query.isEmpty()) return@pdfium emptyList()
        val d = requireDoc()
        val flags = (if (matchCase) 1 else 0) or (if (wholeWord) 2 else 0)
        val hits = ArrayList<SearchHit>()
        for (p in 0 until Native.pageCount(d)) {
            val r = Native.search(d, p, query, flags)
            var i = 0
            while (i + 1 < r.size && hits.size < limit) {
                val start = r[i]; val count = r[i + 1]
                val ctxStart = maxOf(0, start - 30)
                val context = Native.text(d, p, ctxStart, start - ctxStart + count + 30).replace("\r\n", " ").replace('\n', ' ')
                hits.add(SearchHit(p, start, count, rects(Native.textRects(d, p, start, count)), context))
                i += 2
            }
            if (hits.size >= limit) break
        }
        hits
    }

    suspend fun outline(): List<OutlineItem> = pdfium {
        Native.outline(requireDoc()).split('\u001e').filter { it.isNotEmpty() }.map {
            val f = it.split('\u0001')
            OutlineItem(f[0].toInt(), f[1], f[2].toInt().takeIf { p -> p >= 0 })
        }
    }

    private fun rects(v: FloatArray): List<RectF> = (0 until v.size / 4).map { RectF(v[it * 4], v[it * 4 + 1], v[it * 4 + 2], v[it * 4 + 3]) }

    // ---------------------------------------------------------------- page tools

    suspend fun rotation(page: Int): Int = pdfium { Native.rotation(requireDoc(), page) }
    suspend fun rotatePage(page: Int, quarterTurns: Int) = pdfium { Native.rotate(requireDoc(), page, quarterTurns) }

    suspend fun deletePage(page: Int) = pdfium {
        val d = requireDoc()
        if (Native.pageCount(d) <= 1 || page !in 0 until Native.pageCount(d)) throw PdfEngineException("cannot delete page $page")
        Native.deletePage(d, page)
    }

    suspend fun movePages(pages: IntArray, to: Int) = pdfium {
        if (!Native.movePages(requireDoc(), pages, to)) throw PdfEngineException("move failed")
    }

    suspend fun insertBlankPage(at: Int, width: Double = 595.28, height: Double = 841.89) = pdfium { Native.insertBlankPage(requireDoc(), at, width, height) }

    suspend fun importPages(data: ByteArray, password: String? = null, pages: IntArray? = null, at: Int): Int = pdfium {
        val src = Native.open(data, password)
        if (src == 0L) throw PdfEngineException("cannot open source")
        try {
            val list = pages ?: IntArray(Native.pageCount(src)) { it }
            if (!Native.importPages(requireDoc(), src, list, at)) throw PdfEngineException("import failed")
            list.size
        } finally { Native.close(src) }
    }

    suspend fun extractPages(pages: IntArray): ByteArray = pdfium { Native.extractPages(requireDoc(), pages) ?: throw PdfEngineException("extract failed") }

    // ---------------------------------------------------------------- annotations

    suspend fun annotations(page: Int): List<AnnotationInfo> = pdfium {
        Native.annotations(requireDoc(), page).split('\u001e').filter { it.isNotEmpty() }.map {
            val f = it.split('\u0001')
            AnnotationInfo(f[0].toInt(), f[1].toInt(), RectF(f[2].toFloat(), f[3].toFloat(), f[4].toFloat(), f[5].toFloat()), f[6])
        }
    }

    suspend fun removeAnnotation(page: Int, index: Int) = pdfium {
        if (!Native.removeAnnotation(requireDoc(), page, index)) throw PdfEngineException("remove failed")
    }

    /** rects in page points (l, b, r, t). */
    suspend fun addMarkup(kind: MarkupKind, page: Int, rects: List<RectF>, argb: Int = if (kind == MarkupKind.HIGHLIGHT) 0xFFFFDC00.toInt() else 0xFFDC1E1E.toInt()) = pdfium {
        val v = FloatArray(rects.size * 4)
        rects.forEachIndexed { i, r -> v[i * 4] = r.left; v[i * 4 + 1] = r.top; v[i * 4 + 2] = r.right; v[i * 4 + 3] = r.bottom }
        if (!Native.addMarkup(requireDoc(), page, kind.subtype, v, argb)) throw PdfEngineException("markup failed")
    }

    suspend fun addInk(page: Int, strokes: List<List<PointF>>, argb: Int = 0xFF143CC8.toInt(), width: Float = 2f) = pdfium {
        val s = strokes.filter { it.size > 1 }
        if (s.isEmpty()) return@pdfium
        val pts = FloatArray(s.sumOf { it.size } * 2)
        var k = 0
        for (stroke in s) for (p in stroke) { pts[k++] = p.x; pts[k++] = p.y }
        if (!Native.addInk(requireDoc(), page, pts, s.map { it.size }.toIntArray(), argb, width)) throw PdfEngineException("ink failed")
    }

    suspend fun addNote(page: Int, at: PointF, text: String, argb: Int = 0xFFFFDC00.toInt()) = pdfium {
        if (!Native.addNote(requireDoc(), page, at.x.toDouble(), at.y.toDouble(), text, argb)) throw PdfEngineException("note failed")
    }

    /** Text stamp (filling form-less PDFs). `origin` = first baseline, page points. */
    suspend fun addText(page: Int, text: String, origin: PointF, fontSize: Double = 12.0, argb: Int = 0xFF000000.toInt()): RectF = pdfium {
        val latin1 = text.all { it.code < 0x100 }
        val font = if (latin1) null else UNICODE_FONTS.map(::File).firstOrNull { it.exists() }?.readBytes()
        val r = Native.addText(requireDoc(), page, text.lines().toTypedArray(), origin.x.toDouble(), origin.y.toDouble(), fontSize, argb, font, text)
            ?: throw PdfEngineException("text failed")
        RectF(r[0], r[1], r[2], r[3])
    }

    /** Image stamp (saved signatures). `rect` in page points, top > bottom. */
    suspend fun addImage(page: Int, bitmap: Bitmap, rect: RectF) = pdfium {
        val b = if (bitmap.config == Bitmap.Config.ARGB_8888) bitmap else bitmap.copy(Bitmap.Config.ARGB_8888, false)
        if (!Native.addImage(requireDoc(), page, b, rect.left.toDouble(), minOf(rect.top, rect.bottom).toDouble(),
                rect.right.toDouble(), maxOf(rect.top, rect.bottom).toDouble())) throw PdfEngineException("image failed")
    }

    // ---------------------------------------------------------------- coordinates

    /** Device pixel (origin top-left of a page laid out at w x h) -> page points. */
    suspend fun pagePoint(page: Int, w: Int, h: Int, device: PointF): PointF? = pdfium {
        Native.deviceToPage(requireDoc(), page, w, h, device.x.toInt(), device.y.toInt())?.let { PointF(it[0].toFloat(), it[1].toFloat()) }
    }

    /** Page rect (l, b, r, t points) -> device rect (top-left origin). */
    suspend fun deviceRect(page: Int, w: Int, h: Int, rect: RectF): RectF? = pdfium {
        val d = requireDoc()
        val a = Native.pageToDevice(d, page, w, h, rect.left.toDouble(), rect.top.toDouble()) ?: return@pdfium null
        val b = Native.pageToDevice(d, page, w, h, rect.right.toDouble(), rect.bottom.toDouble()) ?: return@pdfium null
        RectF(minOf(a[0], b[0]).toFloat(), minOf(a[1], b[1]).toFloat(), maxOf(a[0], b[0]).toFloat(), maxOf(a[1], b[1]).toFloat())
    }

    companion object {
        /** TrueType fonts with wide coverage for non-Latin-1 stamps. */
        val UNICODE_FONTS = listOf("/system/fonts/Roboto-Regular.ttf", "/system/fonts/DroidSans.ttf")
    }
}
