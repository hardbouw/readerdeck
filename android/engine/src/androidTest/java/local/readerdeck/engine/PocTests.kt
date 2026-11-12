package local.readerdeck.engine

import android.graphics.Bitmap
import android.graphics.PointF
import android.graphics.RectF
import android.util.Log
import androidx.test.ext.junit.runners.AndroidJUnit4
import androidx.test.platform.app.InstrumentationRegistry
import java.io.File
import kotlinx.coroutines.runBlocking
import org.json.JSONObject
import org.junit.Assert.assertArrayEquals
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNotNull
import org.junit.Assert.assertTrue
import org.junit.BeforeClass
import org.junit.Test
import org.junit.runner.RunWith

/**
 * Phase 0 (Q1-Q4, open table, V8 probe) and Phase 1 engine checks on
 * Android. The corpus (testpdfs/generated) is packaged as test assets.
 * Files that need host tools (qpdf, poppler, pyHanko) are written to
 * <external files>/poc and verified by android/scripts/run-poc.sh.
 * Greppable report lines go to logcat tag "ReaderDeckPoc" and report.txt.
 */
@RunWith(AndroidJUnit4::class)
class PocTests {
    companion object {
        lateinit var out: File
        private val report = StringBuilder()

        @BeforeClass @JvmStatic fun setUp() {
            val ctx = InstrumentationRegistry.getInstrumentation().targetContext
            out = File(ctx.getExternalFilesDir(null), "poc").apply { deleteRecursively(); mkdirs() }
        }

        fun log(line: String) {
            Log.i("ReaderDeckPoc", line)
            synchronized(report) {
                report.append(line).append('\n')
                File(out, "report.txt").writeText(report.toString())
            }
        }
    }

    private fun asset(name: String): ByteArray =
        InstrumentationRegistry.getInstrumentation().context.assets.open(name).use { it.readBytes() }

    private fun assetExists(name: String) =
        InstrumentationRegistry.getInstrumentation().context.assets.list("")!!.contains(name)

    private val passwords: JSONObject by lazy { JSONObject(String(asset("passwords.json"))) }
    private fun userPw(name: String) = passwords.optJSONObject(name)?.optString("user")?.takeIf { it.isNotEmpty() && it != "null" }

    private suspend fun open(name: String, pw: String? = null): PdfEngine {
        val e = PdfEngine()
        assertEquals(name, OpenResult.Ok, e.open(asset(name), pw))
        return e
    }

    private val variant = if (PdfiumDispatcher.isV8) "v8" else "plain"

    // ---------------------------------------------------------------- open table

    @Test fun openTable() = runBlocking {
        val files = InstrumentationRegistry.getInstrumentation().context.assets.list("")!!.filter { it.endsWith(".pdf") }.sorted()
        log("OPEN variant=$variant buildConfig=${BuildConfig.PDFIUM_VARIANT}")
        for (f in files) {
            val e = PdfEngine()
            val r0 = e.open(asset(f))
            val r1 = if (r0 != OpenResult.Ok) userPw(f)?.let { e.open(asset(f), it) } else null
            val opened = r0 == OpenResult.Ok || r1 == OpenResult.Ok
            val sec = if (opened) e.securityInfo() else EncryptDictionary.parse(asset(f))
            val form = if (opened) e.formType().name else "-"
            log("OPEN file=$f nopw=${r0.label} pw=${r1?.label ?: "-"} pages=${e.pageCount()} form=$form security=[${sec?.let { "${it.filterName} ${it.cipherDescription} R=${it.r} pdfiumR=${it.pdfiumRevision}" } ?: "?"}]")
            e.close()
        }
        // the same expectations as the macOS OpenTests
        val e = PdfEngine()
        assertEquals(OpenResult.PasswordRequired, e.open(asset("enc_rc4_40.pdf")))
        assertEquals(OpenResult.WrongPassword, e.open(asset("enc_rc4_40.pdf"), "nope"))
        assertEquals(OpenResult.Ok, e.open(asset("enc_aes_256_r6.pdf"), "owner-pw-456"))
        assertEquals(OpenResult.Ok, e.open(asset("enc_owner_only.pdf")))
        assertEquals(OpenResult.UnsupportedSecurity("Adobe.PubSec"), e.open(asset("enc_pubsec.pdf")))
        assertEquals(OpenResult.UnsupportedSecurity("Adobe.APS"), e.open(asset("synthetic_adobe_aps.pdf"), "user-pw-123"))
        assertEquals(OpenResult.Corrupt, e.open(asset("truncated.pdf")))
        assertEquals(OpenResult.Corrupt, e.open(asset("garbage.pdf")))
        e.close()
    }

    // ---------------------------------------------------------------- Q1

    @Test fun q1Render() = runBlocking {
        val dir = File(out, "q1").apply { mkdirs() }
        val files = InstrumentationRegistry.getInstrumentation().context.assets.list("")!!
            .filter { it.endsWith(".pdf") && it != "large_500p.pdf" }.sorted()
        var rendered = 0
        for (f in files) {
            val e = PdfEngine()
            var r = e.open(asset(f))
            if (r == OpenResult.PasswordRequired) r = e.open(asset(f), userPw(f))
            if (r != OpenResult.Ok) { log("Q1 file=$f open=${r.label} render=n/a"); continue }
            val n = e.pageCount()
            for (i in setOf(0, n / 2).sorted()) {
                val s = e.pageSize(i)
                val w = Math.round(s.x * 100 / 72f); val h = Math.round(s.y * 100 / 72f)
                val bmp = e.renderPage(i, w, h)
                File(dir, "$f-p${i + 1}.pdfium.png").outputStream().use { bmp.compress(Bitmap.CompressFormat.PNG, 100, it) }
                assertTrue("$f blank", hasInk(bmp))
                rendered++
            }
            e.close()
        }
        log("Q1 rendered=$rendered (PNG in poc/q1; compared on host)")
        // performance on the 500-page file
        val large = asset("large_500p.pdf")
        suspend fun ttfp(scale: Float = 1f): Pair<Double, Double> {
            val e = PdfEngine()
            val t0 = System.nanoTime()
            e.open(large)
            val t1 = System.nanoTime()
            val s = e.pageSize(0)
            e.renderPage(0, (s.x * 100 / 72 * scale).toInt(), (s.y * 100 / 72 * scale).toInt())
            val t2 = System.nanoTime()
            e.close()
            return (t1 - t0) / 1e6 to (t2 - t1) / 1e6
        }
        val cold = ttfp()
        log("Q1 large cold(first in process) open_ms=%.1f render_ms=%.1f".format(cold.first, cold.second))
        val warm = (0 until 5).map { ttfp().let { it.first + it.second } }.sorted()
        log("Q1 large warm total_ms median=%.1f min=%.1f max=%.1f".format(warm[2], warm[0], warm[4]))
        log("Q1 large page1 render_ms 1x=%.1f 2x=%.1f".format(ttfp(1f).second, ttfp(2f).second))
        val e = PdfEngine(); e.open(large)
        val t0 = System.nanoTime()
        val thumb = Bitmap.createBitmap(52, 74, Bitmap.Config.ARGB_8888)
        for (i in 0 until e.pageCount()) e.render(i, thumb, 52, 74)
        log("Q1 large all 500 pages thumbnails total_ms=%.0f".format((System.nanoTime() - t0) / 1e6))
        e.close()
        val rt = Runtime.getRuntime()
        log("Q1 java_heap_used_mib=%.1f native_heap_mib=%.1f".format((rt.totalMemory() - rt.freeMemory()) / 1048576.0,
            android.os.Debug.getNativeHeapAllocatedSize() / 1048576.0))
    }

    private fun hasInk(b: Bitmap): Boolean {
        val px = IntArray(b.width * b.height); b.getPixels(px, 0, b.width, 0, 0, b.width, b.height)
        return px.any { (it and 0xFF) < 128 }
    }

    // ---------------------------------------------------------------- Q2

    @Test fun q2Forms() = runBlocking {
        val e = open("form_all_types.pdf")
        e.setFieldValue("name", FieldValue.Text("Jane Doe"))
        e.setFieldValue("notes", FieldValue.Text("Line one\rLine two"))
        e.setFieldValue("agree", FieldValue.Checked(true))
        e.setFieldValue("size", FieldValue.Select("medium"))
        e.setFieldValue("country", FieldValue.Select("Japan"))
        e.setFieldValue("colours", FieldValue.Select("Blue"))
        e.setFieldValue("date", FieldValue.Text("2026-11-12"))
        val full = e.saveData(incremental = false)
        val inc = e.saveData(incremental = true)
        e.close()
        File(out, "q2_filled_full.pdf").writeBytes(full)
        File(out, "q2_filled_incremental.pdf").writeBytes(inc)
        for ((label, data) in listOf("full" to full, "incremental" to inc)) {
            val f = PdfEngine(); assertEquals(OpenResult.Ok, f.open(data))
            val fields = f.listAllFormFields(); f.close()
            fun v(n: String) = fields.first { it.name == n }.value
            assertEquals("Jane Doe", v("name"))
            assertTrue(v("notes").contains("Line two"))
            assertEquals(true, fields.first { it.name == "agree" }.isChecked)
            assertEquals("medium", v("size"))
            assertEquals("Japan", v("country"))
            assertEquals("Blue", v("colours"))
            assertEquals("2026-11-12", v("date"))
            log("Q2 $label readback 7/7 OK")
        }
    }

    // ---------------------------------------------------------------- Q3

    @Test fun q3Signature() = runBlocking {
        val original = asset("signed.pdf")
        val e = open("signed.pdf")
        assertTrue(e.isSigned())
        e.setFieldValue("note", FieldValue.Text("Edited after signing"))
        val pruned = e.saveData(incremental = true)
        val raw = e.saveData(incremental = true, pruneUnchanged = false)
        val full = e.saveData(incremental = false)
        e.close()
        File(out, "q3_incremental.pdf").writeBytes(pruned)
        File(out, "q3_incremental_unpruned.pdf").writeBytes(raw)
        File(out, "q3_full_rewrite.pdf").writeBytes(full)
        assertArrayEquals(original, pruned.copyOf(original.size))
        assertTrue(pruned.size < raw.size)
        log("Q3 incremental: ${original.size} -> pruned ${pruned.size} (unpruned ${raw.size}), original_is_exact_prefix=true")
        val untouched = open("signed.pdf").saveData(incremental = true)
        assertArrayEquals("no edit -> original bytes", original, untouched)
    }

    // ---------------------------------------------------------------- Q4

    @Test fun q4Encryption() = runBlocking {
        val files = listOf("enc_rc4_40.pdf", "enc_rc4_128.pdf", "enc_aes_128.pdf", "enc_aes_256_r5.pdf", "enc_aes_256_r6.pdf", "enc_owner_only.pdf")
        for (name in files) {
            val pw = userPw(name)
            for (incremental in listOf(false, true)) {
                val mode = if (incremental) "incremental" else "full"
                val e = open(name, pw)
                val before = e.securityInfo()
                e.setFieldValue("note", FieldValue.Text("Q4 edited ($mode)"))
                val data = e.saveData(incremental)
                e.close()
                File(out, "q4_${mode}_$name").writeBytes(data)
                val after = EncryptDictionary.parse(data)
                val f = PdfEngine()
                val noPw = f.open(data)
                val withPw = f.open(data, pw)
                val back = f.listAllFormFields().first { it.name == "note" }.value
                val afterR = f.securityInfo().pdfiumRevision
                f.close()
                val ok = after?.filterName == before.filterName && after.v == before.v && after.r == before.r &&
                    afterR == before.pdfiumRevision && noPw == (if (pw == null) OpenResult.Ok else OpenResult.PasswordRequired) &&
                    withPw == OpenResult.Ok && back == "Q4 edited ($mode)"
                log("Q4 file=$name save=$mode before=[${before.cipherDescription} R=${before.r}] after=[${after?.cipherDescription} R=${after?.r}] open_nopw=${noPw.label} open_pw=${withPw.label} => ${if (ok) "OK" else "FAIL"}")
                assertTrue("$name $mode", ok)
            }
        }
    }

    // ---------------------------------------------------------------- V8 probe

    @Test fun variantProbe() = runBlocking {
        val t0 = System.nanoTime()
        val e = open("form_js.pdf")
        val openMs = (System.nanoTime() - t0) / 1e6
        e.setFieldValue("a", FieldValue.Text("2"))
        e.setFieldValue("b", FieldValue.Text("3"))
        e.setFieldValue("amount", FieldValue.Text("1234.5"))
        val total = e.listAllFormFields().first { it.name == "total" }.value
        val saved = e.saveData(false)
        e.close()
        File(out, "variant_form_js.pdf").writeBytes(saved)
        log("VARIANT variant=$variant open_ms=%.1f js_calculation_total=\"$total\" runs=${if (total == "5") "YES" else "NO"}".format(openMs))
        if (variant == "v8") assertEquals("5", total) else assertEquals("", total)
        for (x in listOf("xfa_full_synthetic.pdf", "xfa_foreground_synthetic.pdf")) {
            val d = open(x)
            log("VARIANT formType file=$x formType=${d.formType()} xfaLoaded=${d.xfaLoaded()}")
            d.close()
        }
    }

    // ---------------------------------------------------------------- Phase 1 engine features

    @Test fun textSearchOutline() = runBlocking {
        val e = open("plain_v1.7.pdf")
        assertTrue(e.text(0).contains("The quick brown fox"))
        val hits = e.search("lazy dog")
        assertEquals(90, hits.size)
        assertTrue(e.search("LAZY DOG", matchCase = true).isEmpty())
        val h = hits[0]
        val idx = e.charIndexAt(0, PointF(h.rects[0].centerX(), (h.rects[0].top + h.rects[0].bottom) / 2))
        assertNotNull(idx)
        e.close()
        val o = open("outline.pdf").outline()
        assertEquals(listOf("Introduction", "Methods detail"), listOf(o[0].title, o[3].title))
        assertEquals(listOf(0, 2, 3), listOf(o[0].pageIndex, o[2].pageIndex, o[3].pageIndex))
        assertTrue(open("cjk_embedded.pdf").search("日本語").isNotEmpty())
        log("P1 text/search/outline OK")
    }

    @Test fun pageToolsMarkupStamps() = runBlocking {
        val e = open("outline.pdf")
        e.rotatePage(0, 1)
        assertEquals(90, e.rotation(0))
        e.movePages(intArrayOf(7), 0)
        assertTrue(e.text(0).startsWith("Discussion (2)"))
        e.deletePage(0)
        assertEquals(7, e.pageCount())
        assertEquals(2, e.importPages(asset("plain_v1.4.pdf"), pages = intArrayOf(0, 1), at = 0))
        assertEquals(9, e.pageCount())
        val extracted = e.extractPages(intArrayOf(2, 3))
        val hit = e.search("Plain multi-page").first()
        e.addMarkup(MarkupKind.HIGHLIGHT, hit.page, hit.rects)
        e.addMarkup(MarkupKind.UNDERLINE, hit.page, hit.rects)
        e.addInk(0, listOf(listOf(PointF(100f, 100f), PointF(200f, 150f))))
        e.addNote(0, PointF(500f, 800f), "Check this")
        val rect = e.addText(0, "Filled by ReaderDeck\nÜnïcödé Ωμέγα", PointF(72f, 300f), 14.0)
        assertTrue(rect.width() > 100)
        val sig = Bitmap.createBitmap(40, 20, Bitmap.Config.ARGB_8888).apply { for (x in 0 until 20) for (y in 0 until 20) setPixel(x, y, 0xFFFF0000.toInt()) }
        e.addImage(0, sig, RectF(300f, 460f, 420f, 400f))
        val saved = e.saveData(incremental = true)
        e.close()
        File(out, "p1_edited.pdf").writeBytes(saved)

        val r = PdfEngine(); assertEquals(OpenResult.Ok, r.open(saved))
        assertEquals(9, r.pageCount())
        val subtypes = r.annotations(0).map { it.subtype }.sorted()
        assertEquals(listOf(1, 9, 10, 13, 13, 15), subtypes)
        val s = r.pageSize(0)
        val bmp = r.renderPage(0, s.x.toInt(), s.y.toInt())
        val red = bmp.getPixel(330, s.y.toInt() - 430)
        val white = bmp.getPixel(400, s.y.toInt() - 430)
        assertTrue("image left half red: ${Integer.toHexString(red)}", (red shr 16 and 0xFF) > 200 && (red shr 8 and 0xFF) < 60)
        assertTrue("image right half transparent: ${Integer.toHexString(white)}", (white and 0xFFFFFF) == 0xFFFFFF)
        r.close()
        val x = PdfEngine(); assertEquals(OpenResult.Ok, x.open(extracted)); assertEquals(2, x.pageCount()); x.close()
        log("P1 page tools/markup/stamps OK")
    }

    /** Signatures (image stamps) must render on top of form fields. */
    @Test fun stampAboveFormFields() = runBlocking {
        val e = open("form_all_types.pdf")
        e.setFieldHighlight(0xCCD7FF, 255)
        e.setFieldValue("name", FieldValue.Text("Jane Doe"))
        val f = e.listFormFields(0).first { it.name == "name" }.bounds  // l, b, r, t in left/top/right/bottom
        val red = Bitmap.createBitmap(8, 8, Bitmap.Config.ARGB_8888).apply { eraseColor(0xFFFF0000.toInt()) }
        e.addImage(0, red, RectF(f.left, f.bottom, f.right, f.top))
        val s = e.pageSize(0)
        val bmp = e.renderPage(0, s.x.toInt(), s.y.toInt())
        val px = bmp.getPixel(((f.left + f.right) / 2).toInt(), (s.y - (f.top + f.bottom) / 2).toInt())
        assertTrue("stamp under field: ${Integer.toHexString(px)}", (px shr 16 and 0xFF) > 200 && (px shr 8 and 0xFF) < 40)
        e.close()
        log("P1 stamp renders above form fields OK")
    }

    @Test fun liveFormTyping() = runBlocking {
        val e = open("form_js.pdf")
        val fields = e.listFormFields(0)
        fun c(n: String) = fields.first { it.name == n }.bounds.let { PointF(it.centerX(), (it.top + it.bottom) / 2) }
        assertEquals(FieldType.TEXT, e.fieldAt(0, c("a")))
        e.formMouse(0, 1, c("a")); e.formMouse(0, 2, c("a"))
        assertEquals(0, e.focusedPage())
        e.formType(0, "12"); e.formKey(0, FormKey.BACKSPACE); e.formType(0, "5")
        e.formKey(0, FormKey.TAB)
        e.formType(0, "30")
        e.killFormFocus()
        val after = e.listFormFields(0)
        assertEquals("15", after.first { it.name == "a" }.value)
        assertEquals("30", after.first { it.name == "b" }.value)
        assertEquals(if (variant == "v8") "45" else "", after.first { it.name == "total" }.value)
        e.close()
        log("P1 live typing OK (total=${after.first { it.name == "total" }.value})")
    }

    @Test fun prunerAndParserUnit() {
        val a = "%PDF-1.7\nhello\n".toByteArray()
        assertEquals(null, IncrementalPruner.prune(a, a + "garbage".toByteArray(), a))
        val info = EncryptDictionary.parse("trailer << /Encrypt << /Filter /Adobe.APS /V 2 >> >>".toByteArray())
        assertEquals("Adobe.APS", info?.filterName)
        assertFalse(EncryptDictionary.parse("%PDF /EncryptMetadata false".toByteArray()) != null)
    }

    @Test fun manualFilesSkipWhenAbsent() {
        for (f in listOf("adobe_aps.pdf", "xfa_dynamic.pdf", "pubsec_real.pdf", "scanned.pdf")) {
            if (!assetExists(f)) log("SKIP manual file $f not supplied (testpdfs/manual)")
        }
    }
}
