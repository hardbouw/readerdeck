package local.readerdeck.app

import android.app.Activity
import android.app.ActivityManager
import android.app.AlertDialog
import android.content.Context
import android.content.Intent
import android.graphics.BitmapFactory
import android.graphics.PointF
import android.graphics.RectF
import android.net.Uri
import android.os.Build
import android.os.Bundle
import android.os.CancellationSignal
import android.os.ParcelFileDescriptor
import android.print.PageRange
import android.print.PrintAttributes
import android.print.PrintDocumentAdapter
import android.print.PrintDocumentInfo
import android.print.PrintManager
import android.text.InputType
import android.view.Menu
import android.view.MenuItem
import android.view.View
import android.widget.BaseAdapter
import android.widget.EditText
import android.widget.GridView
import android.widget.ImageView
import android.widget.LinearLayout
import android.widget.SearchView
import android.widget.TextView
import android.widget.Toast
import java.io.FileOutputStream
import java.lang.ref.WeakReference
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.MainScope
import kotlinx.coroutines.cancel
import kotlinx.coroutines.launch
import kotlinx.coroutines.withContext
import local.readerdeck.engine.FieldType
import local.readerdeck.engine.FieldValue
import local.readerdeck.engine.MarkupKind
import local.readerdeck.engine.OpenResult
import local.readerdeck.engine.PdfEngine
import local.readerdeck.engine.SearchHit

class ViewerActivity : Activity(), PdfView.Listener {
    private val scope: CoroutineScope = MainScope()
    private val engine = PdfEngine()
    private lateinit var view: PdfView
    private lateinit var status: TextView
    private var uri: Uri? = null
    private var bytes: ByteArray? = null
    private var sizes: List<PointF> = emptyList()
    private var signed = false
    private var dirty = false
        set(v) { field = v; invalidateOptionsMenu() }
    private var hits: List<SearchHit> = emptyList()
    private var hitIndex = -1
    private var selection: Triple<Int, Int, Int>? = null  // page, start, count
    private lateinit var signatures: SignatureStore

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        signatures = SignatureStore(this)
        view = PdfView(this).apply { scope = this@ViewerActivity.scope; listener = this@ViewerActivity }
        status = TextView(this).apply { setPadding(24, 8, 24, 8); textSize = 13f }
        hintBar = buildHintBar()
        rail = ToolRail(this, object : ToolRail.Actions {
            override fun tool(t: Tool) = setTool(t)
            override fun signature(f: java.io.File) = arm(f)
            override fun manageSignatures() = startActivity(Intent(this@ViewerActivity, SignatureActivity::class.java))
            override fun rotate() = structural { engine.rotatePage(view.currentPage(), 1) }
            override fun fitWidth() = view.setZoom(1f)
            override fun print() = this@ViewerActivity.print()
            override fun save() = this@ViewerActivity.save()
        })
        // The hint bar floats over the page so showing/hiding it never shifts
        // the page under the user's finger.
        val pageArea = android.widget.FrameLayout(this).apply {
            addView(view, android.widget.FrameLayout.LayoutParams(-1, -1))
            addView(hintBar, android.widget.FrameLayout.LayoutParams(-1, -2, android.view.Gravity.TOP))
        }
        setContentView(LinearLayout(this).apply {
            orientation = LinearLayout.VERTICAL
            addView(LinearLayout(this@ViewerActivity).apply {
                orientation = LinearLayout.HORIZONTAL
                addView(rail, LinearLayout.LayoutParams(-2, -1))
                addView(pageArea, LinearLayout.LayoutParams(0, -1, 1f))
            }, LinearLayout.LayoutParams(-1, 0, 1f))
            addView(status, LinearLayout.LayoutParams(-1, -2))
        })
        updateHint()
        val u = intent.data ?: run { finish(); return }
        // A document that is already open is not opened twice: its viewer comes to the front.
        viewers.mapNotNull { it.get() }.firstOrNull { it.uri == u && !it.isFinishing }?.let { other ->
            getSystemService(ActivityManager::class.java).moveTaskToFront(other.taskId, 0)
            finish()
            return
        }
        uri = u
        viewers += WeakReference(this)
        showName(Recents.displayName(this, u))
        scope.launch { load(u, null) }
    }

    override fun onResume() {
        super.onResume()
        rail.refresh(view.tool, armed, signatures)  // signatures may have changed
    }

    override fun onDestroy() {
        super.onDestroy()
        viewers.removeAll { it.get().let { a -> a == null || a === this } }
        Recents.rememberPosition(this, uri, view.currentPage(), view.zoom)
        val e = engine
        scope.launch { e.close() }.invokeOnCompletion { scope.cancel() }
    }

    // ---------------------------------------------------------------- open

    private suspend fun load(u: Uri, password: String?) {
        val data = bytes ?: try {
            withContext(Dispatchers.IO) { contentResolver.openInputStream(u)?.use { it.readBytes() } }
        } catch (e: Exception) { null }
        if (data == null) { fail("Cannot read the file (no permission or it was moved)."); return }
        bytes = data
        when (val r = engine.open(data, password)) {
            OpenResult.Ok -> ready()
            OpenResult.PasswordRequired -> askPassword(u, false)
            OpenResult.WrongPassword -> askPassword(u, true)
            is OpenResult.UnsupportedSecurity -> unsupported(r.filter ?: "unknown")
            OpenResult.Corrupt -> fail("The file is damaged or is not a PDF.")
            is OpenResult.Other -> fail("Could not open the file (PDFium error ${r.code}).")
        }
    }

    private suspend fun ready() {
        val n = engine.pageCount()
        sizes = (0 until n).map { engine.pageSize(it) }
        signed = engine.isSigned()
        engine.setFieldHighlight(0xCCD7FF)
        view.setDocument(engine, sizes)
        Recents.add(this, uri!!)
        Recents.position(this, uri)?.let { (page, zoom) -> view.setZoom(zoom); view.scrollToPage(page) }
        val sec = engine.securityInfo()
        val notes = buildList {
            add("$n pages")
            if (sec.filterName != "none") add("🔒 ${sec.filterName} ${sec.cipherDescription}")
            if (signed) add("Signed: saves are incremental")
            when (engine.formType()) {
                local.readerdeck.engine.FormType.XFA_FULL, local.readerdeck.engine.FormType.XFA_FOREGROUND -> add("XFA form: open in Adobe for full XFA")
                local.readerdeck.engine.FormType.ACRO_FORM -> add("Tap fields to fill")
                else -> {}
            }
        }
        setStatus(notes.joinToString(" · "))
    }

    private fun askPassword(u: Uri, wrong: Boolean) {
        val input = EditText(this).apply { inputType = InputType.TYPE_CLASS_TEXT or InputType.TYPE_TEXT_VARIATION_PASSWORD }
        AlertDialog.Builder(this).setTitle(if (wrong) "Wrong password, try again" else "Password required").setView(input)
            .setPositiveButton("Open") { _, _ -> scope.launch { load(u, input.text.toString()) } }
            .setNegativeButton("Cancel") { _, _ -> finish() }.setCancelable(false).show()
    }

    private fun unsupported(filter: String) {
        val what = when (filter) { "Adobe.APS" -> "Adobe rights management"; "Adobe.PubSec" -> "certificate encryption"; else -> "\"$filter\" security" }
        val b = AlertDialog.Builder(this).setTitle("Cannot open").setMessage("This document uses $what, which ReaderDeck (PDFium) cannot open.")
            .setNegativeButton("Close") { _, _ -> finish() }.setCancelable(false)
        if (adobeInstalled()) b.setPositiveButton("Open in Adobe Acrobat") { _, _ -> openInAdobe(); finish() }
        b.show()
    }

    private fun adobeInstalled() = try { packageManager.getPackageInfo(ADOBE, 0); true } catch (_: Exception) { false }
    private fun openInAdobe() {
        startActivity(Intent(Intent.ACTION_VIEW).setDataAndType(uri, "application/pdf").setPackage(ADOBE).addFlags(Intent.FLAG_GRANT_READ_URI_PERMISSION))
    }

    private fun fail(msg: String) {
        AlertDialog.Builder(this).setTitle("Cannot open").setMessage(msg).setPositiveButton("OK") { _, _ -> finish() }.setCancelable(false).show()
    }

    private fun setStatus(s: String) { status.text = s }

    // ---------------------------------------------------------------- coordinates

    private suspend fun pagePoint(p: PagePoint): PointF? {
        val s = sizes[p.page]
        val w = (s.x * 8).toInt(); val h = (s.y * 8).toInt()
        return engine.pagePoint(p.page, w, h, PointF(p.nx * w, p.ny * h))
    }

    private suspend fun normRects(page: Int, rects: List<RectF>): List<RectF> {
        val s = sizes[page]
        val w = (s.x * 8).toInt(); val h = (s.y * 8).toInt()
        return rects.mapNotNull { engine.deviceRect(page, w, h, it)?.let { d -> RectF(d.left / w, d.top / h, d.right / w, d.bottom / h) } }
    }

    private fun changed(pages: Collection<Int>) { dirty = true; view.invalidatePages(pages) }

    // ---------------------------------------------------------------- PdfView.Listener

    override fun onPageChanged(page: Int) {}

    override fun onTap(p: PagePoint) {
        scope.launch {
            val pt = pagePoint(p) ?: return@launch
            when (view.tool) {
                Tool.SELECT -> {
                    clearSelection()
                    when (engine.fieldAt(p.page, pt)) {
                        null -> {}
                        FieldType.CHECK_BOX, FieldType.RADIO_BUTTON, FieldType.PUSH_BUTTON -> {
                            engine.formMouse(p.page, 1, pt); engine.formMouse(p.page, 2, pt); engine.killFormFocus()
                            changed(listOf(p.page))
                        }
                        else -> editField(p.page, pt)
                    }
                }
                Tool.NOTE -> prompt("Add note", "", multiline = true) { t -> scope.launch { engine.addNote(p.page, pt, t); changed(listOf(p.page)) } }
                Tool.TEXT -> prompt("Add text", "", multiline = true) { t ->
                    scope.launch {
                        val base = pagePoint(p.copy(ny = p.ny + 11f * 0.8f / sizes[p.page].y)) ?: pt
                        engine.addText(p.page, t, base, 11.0); changed(listOf(p.page))
                    }
                }
                Tool.SIGNATURE -> placeArmed(p)
                else -> {}
            }
        }
    }

    /** Text/choice fields get a native dialog; the value goes through PDFium's form layer (JS runs). */
    private suspend fun editField(page: Int, pt: PointF) {
        val f = engine.listFormFields(page).lastOrNull { RectF(it.bounds.left, it.bounds.top, it.bounds.right, it.bounds.bottom).let { b -> pt.x in b.left..b.right && pt.y in b.top..b.bottom } } ?: return
        if (f.isReadOnly) { toast("${f.name} is read-only"); return }
        when (f.type) {
            FieldType.COMBO_BOX, FieldType.LIST_BOX -> AlertDialog.Builder(this).setTitle(f.name)
                .setItems(f.options.toTypedArray()) { _, i -> scope.launch { engine.setFieldValue(f.name, FieldValue.Select(f.options[i])); changed(listOf(page)) } }.show()
            // tall text fields are multi-line (the PDF flag is not exposed; height is a good proxy)
            FieldType.TEXT -> prompt(f.name, f.value, multiline = (f.bounds.bottom - f.bounds.top) > 30f) { t -> scope.launch {
                try { engine.setFieldValue(f.name, FieldValue.Text(t)) } catch (e: Exception) { toast(e.message ?: "error") }
                view.invalidateAll(); dirty = true
            } }
            else -> {}
        }
    }

    // ---------------------------------------------------------------- signature placement
    //
    // Tapping a signature in the rail arms ONE placement. The next tap on a
    // page drops it as a movable/resizable overlay (not yet in the PDF);
    // further taps do not place more, only tapping the signature again does.
    // "Place" (or a tap outside it, a tool change, save, print) writes it into
    // the PDF; "Remove" discards it.

    private lateinit var rail: ToolRail
    private lateinit var hintBar: LinearLayout
    private lateinit var hintText: TextView
    private lateinit var hintPlace: android.widget.Button
    private lateinit var hintRemove: android.widget.Button
    private var armed: java.io.File? = null

    private fun setTool(t: Tool) {
        scope.launch { commitPending() }
        armed = null
        view.tool = t
        clearSelection()
        rail.refresh(view.tool, armed, signatures)
        updateHint()
        toast(when (t) {
            Tool.SELECT -> "Tap fields to fill; drag to scroll"
            Tool.HIGHLIGHT, Tool.UNDERLINE, Tool.STRIKE_OUT -> "Drag over text"
            Tool.INK -> "Draw with one finger; pinch to zoom"
            Tool.NOTE, Tool.TEXT -> "Tap where it should go"
            Tool.SIGNATURE -> "Tap a signature in the sidebar"
        })
    }

    private fun arm(f: java.io.File) {
        scope.launch {
            commitPending()
            armed = f
            signatures.selected = f
            view.tool = Tool.SIGNATURE
            clearSelection()
            rail.refresh(view.tool, armed, signatures)
            updateHint()
        }
    }

    private fun placeArmed(p: PagePoint) {
        val file = armed ?: run { toast("Tap a signature in the sidebar first"); return }
        val bmp = BitmapFactory.decodeFile(file.path) ?: return
        val s = sizes[p.page]
        val nw = (160f / s.x).coerceAtMost(0.9f)
        val nh = nw * bmp.height / bmp.width * s.x / s.y
        val left = (p.nx - nw / 2).coerceIn(0f, 1f - nw)
        val top = (p.ny - nh / 2).coerceIn(0f, (1f - nh).coerceAtLeast(0f))
        view.pendingSignature = PdfView.PendingSignature(p.page, RectF(left, top, left + nw, top + nh), bmp)
        armed = null
        view.tool = Tool.SELECT  // further taps do not place another one
        rail.refresh(view.tool, armed, signatures)
        updateHint()
    }

    /** Writes the pending signature into the PDF (image stamp). */
    private suspend fun commitPending() {
        val ps = view.pendingSignature ?: return
        view.pendingSignature = null
        updateHint()
        val a = pagePoint(PagePoint(ps.page, ps.rect.left, ps.rect.top)) ?: return
        val b = pagePoint(PagePoint(ps.page, ps.rect.right, ps.rect.bottom)) ?: return
        engine.addImage(ps.page, ps.bitmap, RectF(minOf(a.x, b.x), maxOf(a.y, b.y), maxOf(a.x, b.x), minOf(a.y, b.y)))
        changed(listOf(ps.page))
    }

    override fun onCommitPending() { scope.launch { commitPending() } }

    private fun buildHintBar(): LinearLayout {
        hintText = TextView(this).apply { textSize = 13f }
        hintPlace = android.widget.Button(this).apply { text = "Place"; setOnClickListener { scope.launch { commitPending() } } }
        hintRemove = android.widget.Button(this).apply {
            text = "Remove"
            setOnClickListener {
                if (view.pendingSignature != null) { view.pendingSignature = null } else { armed = null; view.tool = Tool.SELECT; rail.refresh(view.tool, armed, signatures) }
                updateHint()
            }
        }
        return LinearLayout(this).apply {
            orientation = LinearLayout.HORIZONTAL
            gravity = android.view.Gravity.CENTER_VERTICAL
            setPadding(24, 4, 8, 4)
            setBackgroundColor(0xF0DCE6FF.toInt())
            elevation = 6f
            addView(hintText, LinearLayout.LayoutParams(0, -2, 1f))
            addView(hintPlace)
            addView(hintRemove)
        }
    }

    private fun updateHint() {
        when {
            view.pendingSignature != null -> {
                hintBar.visibility = View.VISIBLE
                hintText.text = "Drag to move, drag the dot to resize. Place it, or tap outside."
                hintPlace.visibility = View.VISIBLE; hintRemove.text = "Remove"
            }
            armed != null -> {
                hintBar.visibility = View.VISIBLE
                hintText.text = "Tap on the page where the signature should go."
                hintPlace.visibility = View.GONE; hintRemove.text = "Cancel"
            }
            else -> hintBar.visibility = View.GONE
        }
    }

    override fun onDragSelect(start: PagePoint, end: PagePoint, finished: Boolean) {
        scope.launch {
            val a = pagePoint(start)?.let { engine.charIndexAt(start.page, it, 20.0) } ?: return@launch
            val b = pagePoint(end)?.let { engine.charIndexAt(end.page, it, 20.0) } ?: return@launch
            val s = minOf(a, b); val n = maxOf(a, b) - s + 1
            val rects = engine.textRects(start.page, s, n)
            selection = Triple(start.page, s, n)
            view.selectionRects = start.page to normRects(start.page, rects)
            view.invalidate()
            if (finished) {
                val kind = when (view.tool) { Tool.HIGHLIGHT -> MarkupKind.HIGHLIGHT; Tool.UNDERLINE -> MarkupKind.UNDERLINE; Tool.STRIKE_OUT -> MarkupKind.STRIKE_OUT; else -> null }
                if (kind != null) { engine.addMarkup(kind, start.page, rects); clearSelection(); changed(listOf(start.page)) }
            }
        }
    }

    override fun onInkStroke(page: Int, points: List<PointF>) {
        scope.launch {
            val pts = points.mapNotNull { pagePoint(PagePoint(page, it.x, it.y)) }
            engine.addInk(page, listOf(pts)); changed(listOf(page))
        }
    }

    override fun onLongPress(p: PagePoint) {
        scope.launch {
            val pt = pagePoint(p) ?: return@launch
            val ann = engine.annotations(p.page).lastOrNull { it.isMarkup && pt.x in (it.rect.left - 4)..(it.rect.right + 4) && pt.y in (it.rect.top - 4)..(it.rect.bottom + 4) }
            val items = buildList {
                if (ann != null) add("Delete annotation")
                if (selection != null) add("Copy text")
                add("Rotate page")
            }
            AlertDialog.Builder(this@ViewerActivity).setItems(items.toTypedArray()) { _, i ->
                scope.launch {
                    when (items[i]) {
                        "Delete annotation" -> { engine.removeAnnotation(p.page, ann!!.index); changed(listOf(p.page)) }
                        "Copy text" -> copySelection()
                        "Rotate page" -> structural { engine.rotatePage(p.page, 1) }
                    }
                }
            }.show()
        }
    }

    private suspend fun copySelection() {
        val (page, s, n) = selection ?: return
        val t = engine.text(page, s, n)
        (getSystemService(Context.CLIPBOARD_SERVICE) as android.content.ClipboardManager).setPrimaryClip(android.content.ClipData.newPlainText("text", t))
        toast("Copied")
    }

    private fun clearSelection() { selection = null; view.selectionRects = null; view.invalidate() }

    // ---------------------------------------------------------------- search

    private fun search(q: String) {
        scope.launch {
            hits = engine.search(q)
            val byPage = HashMap<Int, MutableList<RectF>>()
            for (h in hits) byPage.getOrPut(h.page) { mutableListOf() }.addAll(normRects(h.page, h.rects))
            view.hitRects = byPage
            setStatus(if (hits.isEmpty()) "No results for \"$q\"" else "${hits.size} results")
            hitIndex = -1
            showHit(1)
        }
    }

    private fun showHit(delta: Int) {
        if (hits.isEmpty()) return
        hitIndex = ((hitIndex + delta) % hits.size + hits.size) % hits.size
        val h = hits[hitIndex]
        scope.launch {
            val r = normRects(h.page, h.rects)
            view.currentHitRects = h.page to r
            view.scrollToPage(h.page, r.firstOrNull())
            setStatus("Result ${hitIndex + 1} of ${hits.size} · page ${h.page + 1}: …${h.context.trim()}…")
        }
    }

    // ---------------------------------------------------------------- pages, bookmarks

    private fun showPages() {
        val grid = GridView(this).apply { numColumns = 3; verticalSpacing = 16; horizontalSpacing = 16; setPadding(16, 16, 16, 16) }
        val dialog = AlertDialog.Builder(this).setTitle("Pages").setView(grid).setNegativeButton("Close", null).create()
        grid.adapter = object : BaseAdapter() {
            override fun getCount() = sizes.size
            override fun getItem(i: Int) = i
            override fun getItemId(i: Int) = i.toLong()
            override fun getView(i: Int, convert: View?, parent: android.view.ViewGroup?): View {
                val iv = (convert as? ImageView) ?: ImageView(this@ViewerActivity).apply { adjustViewBounds = true; setBackgroundColor(0xFFFFFFFF.toInt()) }
                iv.tag = i
                iv.setImageBitmap(null)
                scope.launch {
                    val s = sizes[i]
                    val b = engine.renderPage(i, 220, (220 * s.y / s.x).toInt())
                    if (iv.tag == i) iv.setImageBitmap(b)
                }
                return iv
            }
        }
        grid.setOnItemClickListener { _, _, i, _ -> dialog.dismiss(); view.scrollToPage(i) }
        grid.setOnItemLongClickListener { _, _, i, _ -> dialog.dismiss(); pageTools(i); true }
        grid.setSelection(view.currentPage())  // open scrolled to the page being read
        dialog.show()
    }

    private fun pageTools(i: Int) {
        val items = arrayOf("Rotate right", "Rotate left", "Move up", "Move down", "Insert blank page after", "Insert pages from file after…", "Extract this page…", "Delete page")
        AlertDialog.Builder(this).setTitle("Page ${i + 1}").setItems(items) { _, k ->
            when (k) {
                0 -> structural { engine.rotatePage(i, 1) }
                1 -> structural { engine.rotatePage(i, -1) }
                2 -> if (i > 0) structural { engine.movePages(intArrayOf(i), i - 1) }
                3 -> if (i < sizes.size - 1) structural { engine.movePages(intArrayOf(i), i + 1) }
                4 -> structural { engine.insertBlankPage(i + 1, sizes[i].x.toDouble(), sizes[i].y.toDouble()) }
                5 -> { pendingInsertAt = i + 1; startActivityForResult(Intent(Intent.ACTION_OPEN_DOCUMENT).setType("application/pdf").addCategory(Intent.CATEGORY_OPENABLE), REQ_INSERT) }
                6 -> { pendingExtract = i; startActivityForResult(Intent(Intent.ACTION_CREATE_DOCUMENT).setType("application/pdf").putExtra(Intent.EXTRA_TITLE, "Page ${i + 1}.pdf").addCategory(Intent.CATEGORY_OPENABLE), REQ_EXTRACT) }
                7 -> if (sizes.size > 1) AlertDialog.Builder(this).setMessage("Delete page ${i + 1}?")
                    .setPositiveButton("Delete") { _, _ -> structural { engine.deletePage(i) } }.setNegativeButton("Cancel", null).show()
            }
        }.show()
    }

    private var pendingInsertAt = 0
    private var pendingExtract = 0

    private fun structural(op: suspend () -> Unit) {
        scope.launch {
            try { op() } catch (e: Exception) { toast(e.message ?: "failed"); return@launch }
            sizes = (0 until engine.pageCount()).map { engine.pageSize(it) }
            hits = emptyList(); view.hitRects = emptyMap(); view.currentHitRects = null; clearSelection()
            view.setDocument(engine, sizes)
            dirty = true
            if (signed) toast("Page changes invalidate existing signatures")
        }
    }

    private fun showBookmarks() {
        scope.launch {
            val items = engine.outline()
            if (items.isEmpty()) { toast("No bookmarks"); return@launch }
            val labels = items.map { "  ".repeat(it.depth) + it.title + (it.pageIndex?.let { p -> "  (${p + 1})" } ?: "") }
            AlertDialog.Builder(this@ViewerActivity).setTitle("Bookmarks").setItems(labels.toTypedArray()) { _, i ->
                items[i].pageIndex?.let { view.scrollToPage(it) }
            }.show()
        }
    }

    // ---------------------------------------------------------------- save, print

    /** Signed documents are saved incrementally (pruned) to keep signatures valid. */
    private fun save(target: Uri? = null, then: (() -> Unit)? = null) {
        val dest = target ?: uri ?: return
        scope.launch {
            commitPending()
            try {
                val data = engine.saveData(incremental = signed)
                withContext(Dispatchers.IO) {
                    contentResolver.openFileDescriptor(dest, "rwt")?.use { pfd -> FileOutputStream(pfd.fileDescriptor).use { it.write(data) } }
                        ?: throw IllegalStateException("cannot write")
                }
                dirty = false
                toast(if (signed) "Saved incrementally (signatures preserved)" else "Saved")
                then?.invoke()
            } catch (e: Exception) {
                toast("Cannot save here (${e.message}). Use Save as…")
            }
        }
    }

    private fun print() {
        scope.launch {
            commitPending()
            val data = engine.saveData(false)
            val name = title.toString()
            (getSystemService(Context.PRINT_SERVICE) as PrintManager).print(name, object : PrintDocumentAdapter() {
                override fun onLayout(old: PrintAttributes?, new: PrintAttributes?, cancel: CancellationSignal?, cb: LayoutResultCallback, extras: Bundle?) {
                    cb.onLayoutFinished(PrintDocumentInfo.Builder(name).setContentType(PrintDocumentInfo.CONTENT_TYPE_DOCUMENT).setPageCount(sizes.size).build(), true)
                }
                override fun onWrite(pages: Array<out PageRange>?, dest: ParcelFileDescriptor, cancel: CancellationSignal?, cb: WriteResultCallback) {
                    FileOutputStream(dest.fileDescriptor).use { it.write(data) }
                    cb.onWriteFinished(arrayOf(PageRange.ALL_PAGES))
                }
            }, null)
        }
    }

    // ---------------------------------------------------------------- menu

    override fun onCreateOptionsMenu(menu: Menu): Boolean {
        val sv = SearchView(this).apply {
            queryHint = "Search"
            setOnQueryTextListener(object : SearchView.OnQueryTextListener {
                override fun onQueryTextSubmit(q: String): Boolean { search(q); clearFocus(); return true }
                override fun onQueryTextChange(q: String) = false
            })
        }
        menu.add("Search").setActionView(sv).setShowAsAction(MenuItem.SHOW_AS_ACTION_ALWAYS or MenuItem.SHOW_AS_ACTION_COLLAPSE_ACTION_VIEW)
        menu.add(0, 1, 0, "Next result")
        menu.add(0, 2, 0, "Previous result")
        menu.add(0, 3, 0, "Pages").setShowAsAction(MenuItem.SHOW_AS_ACTION_IF_ROOM)
        menu.add(0, 4, 0, "Bookmarks")
        menu.add(0, 5, 0, "Signatures…")
        menu.add(0, 6, 0, if (dirty) "Save •" else "Save").setShowAsAction(MenuItem.SHOW_AS_ACTION_IF_ROOM)
        menu.add(0, 7, 0, "Save as…")
        menu.add(0, 8, 0, "Print")
        menu.add(0, 9, 0, "Zoom: fit width")
        menu.add(0, 10, 0, "About ReaderDeck")
        return true
    }

    override fun onOptionsItemSelected(item: MenuItem): Boolean {
        when (item.itemId) {
            1 -> showHit(1)
            2 -> showHit(-1)
            3 -> showPages()
            4 -> showBookmarks()
            5 -> startActivity(Intent(this, SignatureActivity::class.java))
            6 -> save()
            7 -> startActivityForResult(Intent(Intent.ACTION_CREATE_DOCUMENT).setType("application/pdf").putExtra(Intent.EXTRA_TITLE, title.toString()).addCategory(Intent.CATEGORY_OPENABLE), REQ_SAVE_AS)
            8 -> print()
            9 -> view.setZoom(1f)
            10 -> startActivity(Intent(this, AboutActivity::class.java))
            else -> return super.onOptionsItemSelected(item)
        }
        return true
    }

    @Deprecated("framework API")
    override fun onActivityResult(requestCode: Int, resultCode: Int, data: Intent?) {
        val u = data?.data ?: return
        if (resultCode != RESULT_OK) return
        when (requestCode) {
            REQ_SAVE_AS -> save(u) { uri = u; showName(Recents.displayName(this, u)); Recents.add(this, u) }
            REQ_INSERT -> structural {
                val src = withContext(Dispatchers.IO) { contentResolver.openInputStream(u)!!.use { it.readBytes() } }
                engine.importPages(src, at = pendingInsertAt)
            }
            REQ_EXTRACT -> scope.launch {
                val out = engine.extractPages(intArrayOf(pendingExtract))
                withContext(Dispatchers.IO) { contentResolver.openOutputStream(u, "wt")!!.use { it.write(out) } }
                toast("Page extracted")
            }
        }
    }

    @Deprecated("framework API")
    override fun onBackPressed() {
        if (!dirty && view.pendingSignature == null) { @Suppress("DEPRECATION") super.onBackPressed(); return }
        AlertDialog.Builder(this).setTitle("Save changes?")
            .setPositiveButton("Save") { _, _ -> save { finish() } }
            .setNegativeButton("Discard") { _, _ -> finish() }
            .setNeutralButton("Cancel", null).show()
    }

    // ---------------------------------------------------------------- helpers

    private fun prompt(title: String, initial: String, multiline: Boolean = false, done: (String) -> Unit) {
        val input = EditText(this).apply {
            inputType = InputType.TYPE_CLASS_TEXT or (if (multiline) InputType.TYPE_TEXT_FLAG_MULTI_LINE else 0)
            setText(initial); setSelection(initial.length)
            if (multiline) { minLines = 2; maxLines = 6 } else isSingleLine = true
        }
        val dialog = AlertDialog.Builder(this).setTitle(title).setView(input)
            .setPositiveButton("OK") { _, _ -> done(input.text.toString().trimEnd('\n', '\r').replace("\n", "\r")) }
            .setNegativeButton("Cancel", null).create()
        if (!multiline) input.setOnEditorActionListener { _, _, _ -> dialog.getButton(AlertDialog.BUTTON_POSITIVE).performClick(); true }
        dialog.show()
    }

    private fun toast(s: String) = Toast.makeText(this, s, Toast.LENGTH_SHORT).show()

    /** Title bar and the document's card in Recents (each document has its own task). */
    private fun showName(name: String) {
        title = name
        setTaskDescription(
            if (Build.VERSION.SDK_INT >= 33) ActivityManager.TaskDescription.Builder().setLabel(name).build()
            else @Suppress("DEPRECATION") ActivityManager.TaskDescription(name)
        )
    }

    companion object {
        /** Open viewers (main thread only), so a document is never open in two. */
        private val viewers = mutableListOf<WeakReference<ViewerActivity>>()
        const val ADOBE = "com.adobe.reader"
        const val REQ_SAVE_AS = 10
        const val REQ_INSERT = 11
        const val REQ_EXTRACT = 12
    }
}
