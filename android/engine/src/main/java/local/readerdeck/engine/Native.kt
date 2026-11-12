package local.readerdeck.engine

import android.graphics.Bitmap

/** Raw JNI surface (pdfium_jni.c). Call only on [PdfiumDispatcher]. */
internal object Native {
    init {
        System.loadLibrary("pdfium")
        System.loadLibrary("readerdeck_jni")
    }

    @JvmStatic external fun init()
    @JvmStatic external fun isV8(): Boolean
    @JvmStatic external fun lastError(): Long

    @JvmStatic external fun open(data: ByteArray, password: String?): Long
    @JvmStatic external fun close(doc: Long)
    @JvmStatic external fun pageCount(doc: Long): Int
    @JvmStatic external fun pageSize(doc: Long, index: Int): FloatArray?
    @JvmStatic external fun formType(doc: Long): Int
    @JvmStatic external fun xfaLoaded(doc: Long): Boolean
    @JvmStatic external fun securityRevision(doc: Long): Int
    @JvmStatic external fun permissions(doc: Long): Long
    @JvmStatic external fun signatureCount(doc: Long): Int
    @JvmStatic external fun metaText(doc: Long, key: String): String
    @JvmStatic external fun touchedPages(doc: Long): IntArray
    @JvmStatic external fun hasTextPage(doc: Long, index: Int): Boolean
    @JvmStatic external fun loadPage(doc: Long, index: Int, withText: Boolean)

    @JvmStatic external fun render(doc: Long, index: Int, bitmap: Bitmap, pageW: Int, pageH: Int, tileX: Int, tileY: Int, printing: Boolean): Boolean

    @JvmStatic external fun listFields(doc: Long, page: Int): String
    @JvmStatic external fun setFieldValue(doc: Long, name: String, kind: Int, value: String): Int
    @JvmStatic external fun fieldAt(doc: Long, page: Int, x: Double, y: Double): Int
    @JvmStatic external fun formMouse(doc: Long, page: Int, kind: Int, x: Double, y: Double): Boolean
    @JvmStatic external fun focusedPage(doc: Long): Int
    @JvmStatic external fun formKey(doc: Long, page: Int, key: Int): Boolean
    @JvmStatic external fun typeText(doc: Long, page: Int, text: String): Boolean
    @JvmStatic external fun killFocus(doc: Long)
    @JvmStatic external fun setFieldHighlight(doc: Long, rgb: Int, alpha: Int)

    @JvmStatic external fun saveRaw(doc: Long, incremental: Boolean): ByteArray?

    @JvmStatic external fun text(doc: Long, page: Int, start: Int, count: Int): String
    @JvmStatic external fun charIndexAt(doc: Long, page: Int, x: Double, y: Double, tolerance: Double): Int
    @JvmStatic external fun textRects(doc: Long, page: Int, start: Int, count: Int): FloatArray
    @JvmStatic external fun search(doc: Long, page: Int, query: String, flags: Int): IntArray
    @JvmStatic external fun outline(doc: Long): String

    @JvmStatic external fun rotation(doc: Long, page: Int): Int
    @JvmStatic external fun rotate(doc: Long, page: Int, quarterTurns: Int)
    @JvmStatic external fun deletePage(doc: Long, page: Int)
    @JvmStatic external fun movePages(doc: Long, pages: IntArray, dest: Int): Boolean
    @JvmStatic external fun insertBlankPage(doc: Long, at: Int, w: Double, h: Double)
    @JvmStatic external fun importPages(doc: Long, src: Long, pages: IntArray, at: Int): Boolean
    @JvmStatic external fun extractPages(doc: Long, pages: IntArray): ByteArray?

    @JvmStatic external fun annotations(doc: Long, page: Int): String
    @JvmStatic external fun removeAnnotation(doc: Long, page: Int, index: Int): Boolean
    @JvmStatic external fun addMarkup(doc: Long, page: Int, subtype: Int, rects: FloatArray, argb: Int): Boolean
    @JvmStatic external fun addInk(doc: Long, page: Int, points: FloatArray, counts: IntArray, argb: Int, width: Float): Boolean
    @JvmStatic external fun addNote(doc: Long, page: Int, x: Double, y: Double, text: String, argb: Int): Boolean
    @JvmStatic external fun addText(doc: Long, page: Int, lines: Array<String>, x: Double, y: Double, size: Double, argb: Int, fontData: ByteArray?, contents: String): FloatArray?
    @JvmStatic external fun addImage(doc: Long, page: Int, bitmap: Bitmap, l: Double, b: Double, r: Double, t: Double): Boolean

    @JvmStatic external fun deviceToPage(doc: Long, page: Int, w: Int, h: Int, dx: Int, dy: Int): DoubleArray?
    @JvmStatic external fun pageToDevice(doc: Long, page: Int, w: Int, h: Int, x: Double, y: Double): IntArray?
}
