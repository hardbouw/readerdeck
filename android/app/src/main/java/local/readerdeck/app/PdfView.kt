package local.readerdeck.app

import android.content.Context
import android.graphics.Bitmap
import android.graphics.Canvas
import android.graphics.Color
import android.graphics.Paint
import android.graphics.Path
import android.graphics.PointF
import android.graphics.Rect
import android.graphics.RectF
import android.util.AttributeSet
import android.util.LruCache
import android.view.GestureDetector
import android.view.MotionEvent
import android.view.ScaleGestureDetector
import android.view.View
import android.widget.OverScroller
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Job
import kotlinx.coroutines.launch
import local.readerdeck.engine.PdfEngine
import kotlin.math.max
import kotlin.math.min
import kotlin.math.roundToInt

enum class Tool { SELECT, HIGHLIGHT, UNDERLINE, STRIKE_OUT, INK, NOTE, TEXT, SIGNATURE }

/** A point on a page in normalized display coordinates (0..1, top-left origin, rotation applied). */
data class PagePoint(val page: Int, val nx: Float, val ny: Float)

/**
 * Continuous vertical page view on top of PdfEngine: scroll, fling, pinch
 * zoom, double-tap zoom. Pages are rendered whole at a bounded resolution
 * (LRU-cached); when zoomed beyond that, the visible part of the page is
 * rendered as a high-resolution tile. Overlays (search hits, selection,
 * in-progress ink) are drawn in normalized page coordinates.
 */
class PdfView @JvmOverloads constructor(context: Context, attrs: AttributeSet? = null) : View(context, attrs) {
    interface Listener {
        fun onTap(p: PagePoint)
        fun onDragSelect(start: PagePoint, end: PagePoint, finished: Boolean)
        fun onInkStroke(page: Int, points: List<PointF>)
        fun onLongPress(p: PagePoint)
        fun onPageChanged(page: Int)
        /** A tap outside the pending signature: fix it into the PDF. */
        fun onCommitPending()
    }

    /** Signature being positioned: normalized page rect (0..1, top-left origin). */
    class PendingSignature(val page: Int, var rect: RectF, val bitmap: Bitmap)

    var pendingSignature: PendingSignature? = null
        set(v) { field = v; invalidate() }

    var listener: Listener? = null
    var tool = Tool.SELECT
    lateinit var scope: CoroutineScope
    private var engine: PdfEngine? = null
    private var sizes: List<PointF> = emptyList()  // page sizes in points
    var zoom = 1f
        private set
    private var scrollPos = PointF(0f, 0f)
    private val margin = 24f
    private val gap = 18f

    // overlays in normalized page coords
    var hitRects: Map<Int, List<RectF>> = emptyMap()
    var currentHitRects: Pair<Int, List<RectF>>? = null
    var selectionRects: Pair<Int, List<RectF>>? = null
    private var inkPage = -1
    private val inkPoints = ArrayList<PointF>()  // view coords

    private val maxRenderWidth = 2400
    private val cache = object : LruCache<String, Bitmap>(64 * 1024 * 1024) {
        override fun sizeOf(key: String, value: Bitmap) = value.byteCount
    }
    private val pending = HashMap<String, Job>()
    private var tile: Triple<String, Bitmap, RectF>? = null  // key, bitmap, dest rect in page px
    private var generation = 0

    private val scroller = OverScroller(context)
    private val pagePaint = Paint().apply { color = Color.WHITE }
    private val shadowPaint = Paint().apply { color = 0x33000000 }
    private val hitPaint = Paint().apply { color = 0x55FFD600 }
    private val currentPaint = Paint().apply { color = 0x88FF8C00.toInt() }
    private val selPaint = Paint().apply { color = 0x553A7BFF }
    private val inkPaint = Paint().apply { color = 0xFF143CC8.toInt(); style = Paint.Style.STROKE; strokeWidth = 4f; isAntiAlias = true }
    private val bmpPaint = Paint(Paint.FILTER_BITMAP_FLAG)
    private val pendingBorder = Paint().apply {
        color = 0xFF3A7BFF.toInt(); style = Paint.Style.STROKE; strokeWidth = 3f
        pathEffect = android.graphics.DashPathEffect(floatArrayOf(14f, 8f), 0f)
    }
    private val handlePaint = Paint(Paint.ANTI_ALIAS_FLAG).apply { color = 0xFF3A7BFF.toInt() }
    private val handleRadius = 22f

    fun setDocument(e: PdfEngine, pageSizes: List<PointF>) {
        engine = e
        sizes = pageSizes
        invalidateAll()
        clampScroll()
        invalidate()
    }

    fun invalidateAll() { generation++; cache.evictAll(); tile = null; pending.values.forEach { it.cancel() }; pending.clear(); invalidate() }

    fun invalidatePages(pages: Collection<Int>) {
        generation++
        for (k in cache.snapshot().keys) if (pages.any { k.startsWith("$it@") }) cache.remove(k)
        tile = null
        invalidate()
    }

    fun setZoom(z: Float, focusX: Float = width / 2f, focusY: Float = height / 2f) {
        val nz = z.coerceIn(0.5f, 8f)
        val f = nz / zoom
        scrollPos.x = (scrollPos.x + focusX) * f - focusX
        scrollPos.y = (scrollPos.y + focusY) * f - focusY
        zoom = nz
        tile = null
        clampScroll()
        invalidate()
    }

    // ---------------------------------------------------------------- layout

    private fun baseScale(): Float {
        val maxW = sizes.maxOfOrNull { it.x } ?: 1f
        return (width - 2 * margin) / maxW
    }

    private fun pageRect(i: Int): RectF {
        val s = baseScale() * zoom
        var y = margin
        for (k in 0 until i) y += sizes[k].y * s + gap
        val w = sizes[i].x * s
        val contentW = contentWidth()
        val x = (contentW - w) / 2
        return RectF(x, y, x + w, y + sizes[i].y * s)
    }

    private fun contentWidth() = max(width.toFloat(), (sizes.maxOfOrNull { it.x } ?: 0f) * baseScale() * zoom + 2 * margin)
    private fun contentHeight(): Float {
        val s = baseScale() * zoom
        return sizes.sumOf { (it.y * s + gap).toDouble() }.toFloat() + 2 * margin
    }

    private fun clampScroll() {
        if (width == 0) return
        scrollPos.x = scrollPos.x.coerceIn(0f, max(0f, contentWidth() - width))
        scrollPos.y = scrollPos.y.coerceIn(0f, max(0f, contentHeight() - height))
    }

    fun currentPage(): Int {
        val probe = scrollPos.y + height * 0.3f
        for (i in sizes.indices) if (pageRect(i).bottom >= probe) return i
        return max(0, sizes.size - 1)
    }

    fun scrollToPage(page: Int, normRect: RectF? = null) {
        if (page !in sizes.indices || width == 0) { post { if (width > 0) scrollToPage(page, normRect) }; return }
        val r = pageRect(page)
        if (normRect != null) {
            scrollPos.y = r.top + normRect.top * r.height() - height / 3f
            scrollPos.x = r.left + normRect.left * r.width() - width / 4f
        } else {
            scrollPos.y = r.top - margin
        }
        clampScroll()
        invalidate()
    }

    override fun onSizeChanged(w: Int, h: Int, oldw: Int, oldh: Int) { tile = null; clampScroll() }

    // ---------------------------------------------------------------- drawing

    override fun onDraw(canvas: Canvas) {
        canvas.drawColor(0xFFE4E4E8.toInt())
        if (sizes.isEmpty() || width == 0) return
        canvas.save()
        canvas.translate(-scrollPos.x, -scrollPos.y)
        val viewport = RectF(scrollPos.x, scrollPos.y, scrollPos.x + width, scrollPos.y + height)
        var first = -1
        for (i in sizes.indices) {
            val r = pageRect(i)
            if (r.top > viewport.bottom) break
            if (r.bottom < viewport.top) continue
            if (first < 0) first = i
            canvas.drawRect(r.left + 3, r.top + 3, r.right + 3, r.bottom + 3, shadowPaint)
            canvas.drawRect(r, pagePaint)
            drawPage(canvas, i, r, viewport)
            drawOverlays(canvas, i, r)
        }
        if (inkPoints.size > 1 && inkPage >= 0) {
            val path = Path()
            path.moveTo(inkPoints[0].x + scrollPos.x, inkPoints[0].y + scrollPos.y)
            for (p in inkPoints.drop(1)) path.lineTo(p.x + scrollPos.x, p.y + scrollPos.y)
            canvas.drawPath(path, inkPaint)
        }
        canvas.restore()
        if (first >= 0) listener?.onPageChanged(currentPage())
    }

    private fun drawPage(canvas: Canvas, i: Int, r: RectF, viewport: RectF) {
        val e = engine ?: return
        val wantW = min(r.width().roundToInt(), maxRenderWidth)
        // quantize to reuse renders across small zoom changes
        val bucket = (Math.pow(1.25, Math.ceil(Math.log(wantW.toDouble()) / Math.log(1.25)))).toInt().coerceAtMost(maxRenderWidth)
        val key = "$i@$bucket#$generation"
        val bmp = cache.get(key) ?: cache.snapshot().entries.filter { it.key.startsWith("$i@") }.maxByOrNull { it.value.width }?.value
        if (bmp != null) canvas.drawBitmap(bmp, null, r, bmpPaint)
        if (cache.get(key) == null && !pending.containsKey(key)) {
            val h = (bucket * sizes[i].y / sizes[i].x).roundToInt().coerceAtLeast(1)
            val gen = generation
            pending[key] = scope.launch {
                try {
                    val b = Bitmap.createBitmap(bucket, h, Bitmap.Config.ARGB_8888)
                    e.render(i, b, bucket, h)
                    if (gen == generation) { cache.put(key, b); invalidate() }
                } catch (_: Exception) {
                } finally { pending.remove(key) }
            }
        }
        // zoomed beyond the whole-page render: sharp tile of the visible part
        if (r.width() > maxRenderWidth + 1) {
            val vis = RectF(r).apply { if (!intersect(viewport)) return }
            val tKey = "$i:${r.width().roundToInt()}:${vis.left.roundToInt()},${vis.top.roundToInt()}#$generation"
            val t = tile
            if (t != null && t.first.startsWith("$i:${r.width().roundToInt()}:") && t.first.endsWith("#$generation")) {
                canvas.drawBitmap(t.second, null, RectF(t.third).apply { offset(r.left, r.top) }, bmpPaint)
            }
            if ((t == null || t.first != tKey) && !pending.containsKey(tKey)) {
                val gen = generation
                pending[tKey] = scope.launch {
                    try {
                        val tw = vis.width().roundToInt().coerceAtLeast(1); val th = vis.height().roundToInt().coerceAtLeast(1)
                        val b = Bitmap.createBitmap(tw, th, Bitmap.Config.ARGB_8888)
                        e.render(i, b, r.width().roundToInt(), r.height().roundToInt(), (vis.left - r.left).roundToInt(), (vis.top - r.top).roundToInt())
                        if (gen == generation) { tile = Triple(tKey, b, RectF(vis.left - r.left, vis.top - r.top, vis.left - r.left + tw, vis.top - r.top + th)); invalidate() }
                    } catch (_: Exception) {
                    } finally { pending.remove(tKey) }
                }
            }
        }
    }

    private fun drawOverlays(canvas: Canvas, i: Int, r: RectF) {
        fun map(n: RectF) = RectF(r.left + n.left * r.width(), r.top + n.top * r.height(), r.left + n.right * r.width(), r.top + n.bottom * r.height())
        hitRects[i]?.forEach { canvas.drawRect(map(it), hitPaint) }
        currentHitRects?.takeIf { it.first == i }?.second?.forEach { canvas.drawRect(map(it), currentPaint) }
        selectionRects?.takeIf { it.first == i }?.second?.forEach { canvas.drawRect(map(it), selPaint) }
        pendingSignature?.takeIf { it.page == i }?.let { ps ->
            val r = map(ps.rect)
            canvas.drawBitmap(ps.bitmap, null, r, bmpPaint)
            canvas.drawRect(r.left - 4, r.top - 4, r.right + 4, r.bottom + 4, pendingBorder)
            canvas.drawCircle(r.right, r.bottom, handleRadius, handlePaint)
        }
    }

    /** Screen rect (content coordinates) of the pending signature. */
    private fun pendingContentRect(ps: PendingSignature): RectF {
        val r = pageRect(ps.page)
        return RectF(r.left + ps.rect.left * r.width(), r.top + ps.rect.top * r.height(),
            r.left + ps.rect.right * r.width(), r.top + ps.rect.bottom * r.height())
    }

    private enum class SigDrag { MOVE, RESIZE }
    private var sigDrag: SigDrag? = null
    private var sigGrab = PointF()
    private var sigDownHandled = false
    /** The tap that committed a pending signature does nothing else. */
    private var swallowTap = false

    /** Move (drag inside), resize (drag the corner handle), or commit (tap outside). */
    private fun handlePendingTouch(e: MotionEvent, ps: PendingSignature): Boolean {
        val x = e.x + scrollPos.x; val y = e.y + scrollPos.y
        val cr = pendingContentRect(ps)
        val page = pageRect(ps.page)
        when (e.actionMasked) {
            MotionEvent.ACTION_DOWN -> {
                sigDownHandled = true
                val nearHandle = Math.hypot((x - cr.right).toDouble(), (y - cr.bottom).toDouble()) < handleRadius * 2
                sigDrag = when {
                    nearHandle -> SigDrag.RESIZE
                    cr.contains(x, y) -> SigDrag.MOVE
                    else -> null
                }
                sigGrab.set(x - cr.left, y - cr.top)
                if (sigDrag == null) { sigDownHandled = false; swallowTap = true; listener?.onCommitPending() }
                return sigDownHandled
            }
            MotionEvent.ACTION_MOVE -> {
                val nw = ps.rect.width(); val nh = ps.rect.height()
                when (sigDrag) {
                    SigDrag.MOVE -> {
                        val left = ((x - sigGrab.x - page.left) / page.width()).coerceIn(0f, 1f - nw)
                        val top = ((y - sigGrab.y - page.top) / page.height()).coerceIn(0f, 1f - nh)
                        ps.rect = RectF(left, top, left + nw, top + nh)
                    }
                    SigDrag.RESIZE -> {
                        val aspect = nh / nw
                        val w = ((x - page.left) / page.width() - ps.rect.left).coerceIn(0.05f, 1f - ps.rect.left)
                        val h = (w * aspect).coerceAtMost(1f - ps.rect.top)
                        ps.rect = RectF(ps.rect.left, ps.rect.top, ps.rect.left + h / aspect, ps.rect.top + h)
                    }
                    null -> return false
                }
                invalidate()
                return true
            }
            MotionEvent.ACTION_UP, MotionEvent.ACTION_CANCEL -> {
                val handled = sigDrag != null
                sigDrag = null
                return handled
            }
        }
        return false
    }

    // ---------------------------------------------------------------- input

    private fun hit(viewX: Float, viewY: Float): PagePoint? {
        val x = viewX + scrollPos.x; val y = viewY + scrollPos.y
        for (i in sizes.indices) {
            val r = pageRect(i)
            if (y < r.top) return null
            if (r.contains(x, y)) return PagePoint(i, (x - r.left) / r.width(), (y - r.top) / r.height())
        }
        return null
    }

    private var dragStart: PagePoint? = null

    private val gestures = GestureDetector(context, object : GestureDetector.SimpleOnGestureListener() {
        override fun onDown(e: MotionEvent): Boolean { scroller.forceFinished(true); return true }
        override fun onScroll(e1: MotionEvent?, e2: MotionEvent, dx: Float, dy: Float): Boolean {
            swallowTap = false
            scrollPos.x += dx; scrollPos.y += dy; clampScroll(); invalidate(); return true
        }
        override fun onFling(e1: MotionEvent?, e2: MotionEvent, vx: Float, vy: Float): Boolean {
            scroller.fling(scrollPos.x.toInt(), scrollPos.y.toInt(), -vx.toInt(), -vy.toInt(), 0,
                max(0f, contentWidth() - width).toInt(), 0, max(0f, contentHeight() - height).toInt())
            postInvalidateOnAnimation(); return true
        }
        override fun onSingleTapConfirmed(e: MotionEvent): Boolean {
            if (swallowTap) { swallowTap = false; return true }
            hit(e.x, e.y)?.let { listener?.onTap(it) }; return true
        }
        override fun onDoubleTap(e: MotionEvent): Boolean { setZoom(if (zoom < 1.5f) 2.5f else 1f, e.x, e.y); return true }
        override fun onLongPress(e: MotionEvent) { hit(e.x, e.y)?.let { listener?.onLongPress(it) } }
    })

    private val scaler = ScaleGestureDetector(context, object : ScaleGestureDetector.SimpleOnScaleGestureListener() {
        override fun onScale(d: ScaleGestureDetector): Boolean { setZoom(zoom * d.scaleFactor, d.focusX, d.focusY); return true }
    })

    override fun computeScroll() {
        if (scroller.computeScrollOffset()) {
            scrollPos.x = scroller.currX.toFloat(); scrollPos.y = scroller.currY.toFloat()
            postInvalidateOnAnimation()
        }
    }

    override fun onTouchEvent(e: MotionEvent): Boolean {
        val ps = pendingSignature
        if (ps != null && e.pointerCount == 1) {
            if (e.actionMasked == MotionEvent.ACTION_DOWN) {
                if (handlePendingTouch(e, ps)) return true
                // tap outside committed it; the rest of this gesture scrolls normally
            } else if (sigDrag != null) {
                return handlePendingTouch(e, ps)
            }
        }
        scaler.onTouchEvent(e)
        if (scaler.isInProgress || e.pointerCount > 1) { inkPoints.clear(); dragStart = null; return true }
        val drawing = tool == Tool.INK || tool == Tool.HIGHLIGHT || tool == Tool.UNDERLINE || tool == Tool.STRIKE_OUT
        if (!drawing) return gestures.onTouchEvent(e) || super.onTouchEvent(e)
        val p = hit(e.x, e.y)
        when (e.actionMasked) {
            MotionEvent.ACTION_DOWN -> {
                if (p == null) return gestures.onTouchEvent(e)
                if (tool == Tool.INK) { inkPage = p.page; inkPoints.clear(); inkPoints.add(PointF(e.x, e.y)) } else dragStart = p
            }
            MotionEvent.ACTION_MOVE -> {
                if (tool == Tool.INK && inkPage >= 0) { inkPoints.add(PointF(e.x, e.y)); invalidate() }
                else { val s = dragStart; if (s != null && p != null && p.page == s.page) listener?.onDragSelect(s, p, false) }
            }
            MotionEvent.ACTION_UP, MotionEvent.ACTION_CANCEL -> {
                if (tool == Tool.INK && inkPage >= 0) {
                    val r = pageRect(inkPage)
                    val norm = inkPoints.map { PointF((it.x + scrollPos.x - r.left) / r.width(), (it.y + scrollPos.y - r.top) / r.height()) }
                    listener?.onInkStroke(inkPage, norm)
                    inkPoints.clear(); inkPage = -1; invalidate()
                } else {
                    val s = dragStart
                    if (s != null && p != null && p.page == s.page) listener?.onDragSelect(s, p, true)
                    dragStart = null
                }
            }
        }
        return true
    }

    /** Bitmap rect for the screen-space rect of a page (used for placing stamps). */
    fun pageScreenRect(page: Int): Rect = pageRect(page).let { Rect((it.left - scrollPos.x).toInt(), (it.top - scrollPos.y).toInt(), (it.right - scrollPos.x).toInt(), (it.bottom - scrollPos.y).toInt()) }
}
