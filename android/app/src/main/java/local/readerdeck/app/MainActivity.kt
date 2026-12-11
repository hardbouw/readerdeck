package local.readerdeck.app

import android.app.Activity
import android.content.Context
import android.content.Intent
import android.net.Uri
import android.os.Bundle
import android.provider.OpenableColumns
import android.view.Gravity
import android.widget.Button
import android.widget.LinearLayout
import android.widget.ListView
import android.widget.ArrayAdapter
import android.widget.TextView
import local.readerdeck.engine.PdfiumDispatcher

/** Home: open a PDF (Storage Access Framework) or reopen a recent one. */
class MainActivity : Activity() {
    private lateinit var recents: ListView

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        val root = LinearLayout(this).apply { orientation = LinearLayout.VERTICAL; setPadding(48, 64, 48, 32) }
        root.addView(TextView(this).apply { text = "ReaderDeck"; textSize = 32f; gravity = Gravity.CENTER_HORIZONTAL })
        root.addView(TextView(this).apply {
            text = "PDFium ${if (PdfiumDispatcher.isV8) "with JavaScript (V8)" else "(no JavaScript)"}"
            gravity = Gravity.CENTER_HORIZONTAL; setPadding(0, 8, 0, 32)
        })
        root.addView(Button(this).apply {
            text = "Open PDF…"
            setOnClickListener {
                startActivityForResult(Intent(Intent.ACTION_OPEN_DOCUMENT).addCategory(Intent.CATEGORY_OPENABLE).setType("application/pdf")
                    .addFlags(Intent.FLAG_GRANT_READ_URI_PERMISSION or Intent.FLAG_GRANT_WRITE_URI_PERMISSION or Intent.FLAG_GRANT_PERSISTABLE_URI_PERMISSION), 1)
            }
        })
        root.addView(Button(this).apply { text = "Signatures…"; setOnClickListener { startActivity(Intent(this@MainActivity, SignatureActivity::class.java)) } })
        root.addView(Button(this).apply { text = "About ReaderDeck"; setOnClickListener { startActivity(Intent(this@MainActivity, AboutActivity::class.java)) } })
        root.addView(TextView(this).apply { text = "Recent"; textSize = 18f; setPadding(0, 32, 0, 8) })
        recents = ListView(this)
        root.addView(recents, LinearLayout.LayoutParams(-1, 0, 1f))
        setContentView(root)
    }

    override fun onResume() {
        super.onResume()
        val list = Recents.all(this)
        recents.adapter = ArrayAdapter(this, android.R.layout.simple_list_item_1, list.map { Recents.displayName(this, it) })
        recents.setOnItemClickListener { _, _, i, _ -> openDoc(list[i]) }
    }

    @Deprecated("framework API")
    override fun onActivityResult(requestCode: Int, resultCode: Int, data: Intent?) {
        val uri = data?.data ?: return
        try {
            contentResolver.takePersistableUriPermission(uri, Intent.FLAG_GRANT_READ_URI_PERMISSION or Intent.FLAG_GRANT_WRITE_URI_PERMISSION)
        } catch (_: SecurityException) {
            try { contentResolver.takePersistableUriPermission(uri, Intent.FLAG_GRANT_READ_URI_PERMISSION) } catch (_: SecurityException) {}
        }
        openDoc(uri)
    }

    // No URI grant flags: the viewer is this app, which holds whatever access it
    // has. Granting a URI the app has lost access to (a recent file first opened
    // from another app, whose grant was temporary) threw SecurityException; now
    // the viewer says it cannot read the file.
    private fun openDoc(uri: Uri) = startActivity(Intent(this, ViewerActivity::class.java).setData(uri))
}

/** Recent documents and remembered page/zoom, in SharedPreferences. */
object Recents {
    private fun prefs(c: Context) = c.getSharedPreferences("recents", Context.MODE_PRIVATE)

    fun all(c: Context): List<Uri> = prefs(c).getString("list", "")!!.split('\n').filter { it.isNotEmpty() }.map(Uri::parse)

    fun add(c: Context, u: Uri) {
        val l = (listOf(u) + all(c).filter { it != u }).take(15)
        prefs(c).edit().putString("list", l.joinToString("\n")).apply()
    }

    fun rememberPosition(c: Context, u: Uri?, page: Int, zoom: Float) {
        if (u == null) return
        prefs(c).edit().putString("pos:$u", "$page;$zoom").apply()
    }

    fun position(c: Context, u: Uri?): Pair<Int, Float>? {
        val s = prefs(c).getString("pos:$u", null) ?: return null
        val (p, z) = s.split(';')
        return p.toInt() to z.toFloat()
    }

    fun displayName(c: Context, u: Uri): String = try {
        c.contentResolver.query(u, arrayOf(OpenableColumns.DISPLAY_NAME), null, null, null)?.use { if (it.moveToFirst()) it.getString(0) else null }
    } catch (_: Exception) { null } ?: (u.lastPathSegment ?: "document.pdf")
}
