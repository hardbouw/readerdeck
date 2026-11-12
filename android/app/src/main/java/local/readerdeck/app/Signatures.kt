package local.readerdeck.app

import android.app.Activity
import android.app.AlertDialog
import android.content.Context
import android.content.Intent
import android.graphics.Bitmap
import android.graphics.BitmapFactory
import android.graphics.Canvas
import android.graphics.Color
import android.graphics.Paint
import android.graphics.Path
import android.graphics.Rect
import android.graphics.Typeface
import android.net.Uri
import android.os.Bundle
import android.view.Gravity
import android.view.MotionEvent
import android.view.View
import android.view.ViewGroup
import android.widget.Button
import android.widget.EditText
import android.widget.HorizontalScrollView
import android.widget.ImageView
import android.widget.LinearLayout
import android.widget.TextView
import java.io.File

/** Saved signatures: transparent PNGs in filesDir/signatures. */
class SignatureStore(context: Context) {
    private val dir = File(context.filesDir, "signatures").apply { mkdirs() }
    private val prefs = context.getSharedPreferences("signatures", Context.MODE_PRIVATE)

    fun all(): List<File> = dir.listFiles { f -> f.extension == "png" }?.sortedBy { it.name } ?: emptyList()
    var selected: File?
        get() = prefs.getString("selected", null)?.let { File(dir, it) }?.takeIf { it.exists() } ?: all().firstOrNull()
        set(v) { prefs.edit().putString("selected", v?.name).apply() }

    fun add(bmp: Bitmap): File {
        val f = File(dir, "${System.currentTimeMillis()}.png")
        f.outputStream().use { trim(bmp).compress(Bitmap.CompressFormat.PNG, 100, it) }
        selected = f
        return f
    }

    fun delete(f: File) { f.delete(); if (selected == f) selected = null }

    companion object {
        /** Crop to non-transparent pixels plus a small margin. */
        fun trim(b: Bitmap): Bitmap {
            var minX = b.width; var minY = b.height; var maxX = -1; var maxY = -1
            val px = IntArray(b.width * b.height); b.getPixels(px, 0, b.width, 0, 0, b.width, b.height)
            for (y in 0 until b.height) for (x in 0 until b.width) if ((px[y * b.width + x] ushr 24) > 8) {
                if (x < minX) minX = x; if (x > maxX) maxX = x; if (y < minY) minY = y; if (y > maxY) maxY = y
            }
            if (maxX < minX) return b
            val m = 6
            val l = (minX - m).coerceAtLeast(0); val t = (minY - m).coerceAtLeast(0)
            return Bitmap.createBitmap(b, l, t, (maxX + m + 1).coerceAtMost(b.width) - l, (maxY + m + 1).coerceAtMost(b.height) - t)
        }

        fun typed(text: String, typeface: Typeface): Bitmap {
            val p = Paint(Paint.ANTI_ALIAS_FLAG).apply { this.typeface = typeface; textSize = 160f; color = Color.BLACK }
            val r = Rect(); p.getTextBounds(text, 0, text.length, r)
            val b = Bitmap.createBitmap(r.width() + 60, r.height() + 60, Bitmap.Config.ARGB_8888)
            Canvas(b).drawText(text, 30f - r.left, 30f - r.top, p)
            return b
        }

        /** Near-white pixels of a photographed/scanned signature become transparent. */
        fun fromImage(src: Bitmap): Bitmap {
            val b = src.copy(Bitmap.Config.ARGB_8888, true)
            val px = IntArray(b.width * b.height); b.getPixels(px, 0, b.width, 0, 0, b.width, b.height)
            for (i in px.indices) {
                val c = px[i]
                if (Color.red(c) > 235 && Color.green(c) > 235 && Color.blue(c) > 235) px[i] = Color.TRANSPARENT
            }
            b.setPixels(px, 0, b.width, 0, 0, b.width, b.height)
            return b
        }
    }
}

/** Finger drawing pad. */
class SignaturePad(context: Context) : View(context) {
    private val strokes = ArrayList<Path>()
    private val paint = Paint(Paint.ANTI_ALIAS_FLAG).apply { color = Color.BLACK; style = Paint.Style.STROKE; strokeWidth = 8f; strokeCap = Paint.Cap.ROUND; strokeJoin = Paint.Join.ROUND }
    val isEmpty get() = strokes.isEmpty()
    fun clear() { strokes.clear(); invalidate() }

    override fun onTouchEvent(e: MotionEvent): Boolean {
        when (e.actionMasked) {
            MotionEvent.ACTION_DOWN -> strokes.add(Path().apply { moveTo(e.x, e.y) })
            MotionEvent.ACTION_MOVE -> strokes.lastOrNull()?.lineTo(e.x, e.y)
        }
        invalidate(); return true
    }

    override fun onDraw(c: Canvas) { c.drawColor(Color.WHITE); strokes.forEach { c.drawPath(it, paint) } }

    fun export(): Bitmap {
        val b = Bitmap.createBitmap(width, height, Bitmap.Config.ARGB_8888)
        val c = Canvas(b)
        strokes.forEach { c.drawPath(it, paint) }
        return b
    }
}

/** Manage saved signatures: list, choose, delete; create by drawing, typing or image. */
class SignatureActivity : Activity() {
    private lateinit var store: SignatureStore
    private lateinit var list: LinearLayout

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        title = "Signatures"
        store = SignatureStore(this)
        val root = LinearLayout(this).apply { orientation = LinearLayout.VERTICAL; setPadding(32, 32, 32, 32) }
        root.addView(TextView(this).apply { text = "Saved (tap to use, long-press to delete)"; textSize = 16f })
        list = LinearLayout(this).apply { orientation = LinearLayout.HORIZONTAL }
        root.addView(HorizontalScrollView(this).apply { addView(list) }, LinearLayout.LayoutParams(-1, 260))
        root.addView(TextView(this).apply { text = "Draw a new signature"; textSize = 16f; setPadding(0, 24, 0, 8) })
        val pad = SignaturePad(this)
        root.addView(pad, LinearLayout.LayoutParams(-1, 420))
        val row = LinearLayout(this).apply { orientation = LinearLayout.HORIZONTAL; gravity = Gravity.END }
        row.addView(Button(this).apply { text = "Clear"; setOnClickListener { pad.clear() } })
        row.addView(Button(this).apply { text = "Save drawing"; setOnClickListener { if (!pad.isEmpty) { store.add(pad.export()); pad.clear(); refresh() } } })
        root.addView(row)
        val typedRow = LinearLayout(this).apply { orientation = LinearLayout.HORIZONTAL }
        val name = EditText(this).apply { hint = "Type your name" }
        typedRow.addView(name, LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WRAP_CONTENT, 1f))
        typedRow.addView(Button(this).apply {
            text = "Save typed"
            setOnClickListener {
                val t = name.text.toString().trim()
                if (t.isNotEmpty()) { store.add(SignatureStore.typed(t, Typeface.create("cursive", Typeface.ITALIC))); name.setText(""); refresh() }
            }
        })
        root.addView(typedRow)
        root.addView(Button(this).apply {
            text = "Use an image…"
            setOnClickListener { startActivityForResult(Intent(Intent.ACTION_OPEN_DOCUMENT).setType("image/*").addCategory(Intent.CATEGORY_OPENABLE), 1) }
        })
        root.addView(Button(this).apply { text = "Done"; setOnClickListener { setResult(RESULT_OK); finish() } })
        setContentView(root)
        refresh()
    }

    @Deprecated("framework API")
    override fun onActivityResult(requestCode: Int, resultCode: Int, data: Intent?) {
        val uri: Uri = data?.data ?: return
        contentResolver.openInputStream(uri)?.use { BitmapFactory.decodeStream(it) }?.let { store.add(SignatureStore.fromImage(it)); refresh() }
    }

    private fun refresh() {
        list.removeAllViews()
        val sel = store.selected
        for (f in store.all()) {
            val iv = ImageView(this).apply {
                setImageBitmap(BitmapFactory.decodeFile(f.path))
                setPadding(12, 12, 12, 12)
                setBackgroundColor(if (f == sel) 0x553A7BFF else 0x11000000)
                setOnClickListener { store.selected = f; refresh() }
                setOnLongClickListener {
                    AlertDialog.Builder(this@SignatureActivity).setMessage("Delete this signature?")
                        .setPositiveButton("Delete") { _, _ -> store.delete(f); refresh() }.setNegativeButton("Cancel", null).show()
                    true
                }
            }
            list.addView(iv, LinearLayout.LayoutParams(360, 240).apply { marginEnd = 16 })
        }
    }
}
