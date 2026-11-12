package local.readerdeck.app

import android.content.Context
import android.graphics.BitmapFactory
import android.graphics.Color
import android.graphics.Typeface
import android.view.Gravity
import android.view.View
import android.widget.ImageView
import android.widget.LinearLayout
import android.widget.ScrollView
import android.widget.TextView
import java.io.File

/**
 * Left rail with the common functions (same layout as the macOS app):
 * tools, saved signatures (tap one to place it once), page and file actions.
 */
class ToolRail(context: Context, private val actions: Actions) : ScrollView(context) {
    interface Actions {
        fun tool(t: Tool)
        fun signature(f: File)
        fun manageSignatures()
        fun rotate()
        fun fitWidth()
        fun print()
        fun save()
    }

    private val column = LinearLayout(context).apply { orientation = LinearLayout.VERTICAL; setPadding(4, 8, 4, 8) }
    private val dp = context.resources.displayMetrics.density

    init {
        setBackgroundColor(0xFFF2F2F5.toInt())
        addView(column)
        isVerticalScrollBarEnabled = false
    }

    private val tools = listOf(
        Tool.SELECT to ("↖" to "Select"), Tool.HIGHLIGHT to ("▌" to "Highlight"), Tool.UNDERLINE to ("U̲" to "Underline"),
        Tool.STRIKE_OUT to ("S̶" to "Strike"), Tool.INK to ("✎" to "Draw"), Tool.NOTE to ("🗒" to "Note"), Tool.TEXT to ("T" to "Text"),
    )

    fun refresh(current: Tool, armed: File?, store: SignatureStore) {
        column.removeAllViews()
        section("TOOLS")
        for ((t, l) in tools) column.addView(button(l.first, l.second, selected = current == t && armed == null) { actions.tool(t) })
        section("SIGN")
        for (f in store.all()) {
            val iv = ImageView(context).apply {
                setImageBitmap(BitmapFactory.decodeFile(f.path))
                scaleType = ImageView.ScaleType.FIT_CENTER
                setPadding((4 * dp).toInt(), (4 * dp).toInt(), (4 * dp).toInt(), (4 * dp).toInt())
                setBackgroundColor(if (armed == f) 0xFF3A7BFF.toInt() else Color.WHITE)
                contentDescription = "Place signature"
                setOnClickListener { actions.signature(f) }
            }
            column.addView(iv, LinearLayout.LayoutParams((60 * dp).toInt(), (30 * dp).toInt()).apply { setMargins(0, (3 * dp).toInt(), 0, (3 * dp).toInt()) })
        }
        column.addView(button("+", if (store.all().isEmpty()) "New" else "Manage", false) { actions.manageSignatures() })
        section("PAGE")
        column.addView(button("⟳", "Rotate", false) { actions.rotate() })
        column.addView(button("↔", "Fit", false) { actions.fitWidth() })
        section("FILE")
        column.addView(button("⎙", "Print", false) { actions.print() })
        column.addView(button("⤓", "Save", false) { actions.save() })
    }

    private fun section(title: String) {
        column.addView(TextView(context).apply {
            text = title; textSize = 9f; setTextColor(Color.GRAY); typeface = Typeface.DEFAULT_BOLD
            gravity = Gravity.CENTER; setPadding(0, (10 * dp).toInt(), 0, (2 * dp).toInt())
        }, LinearLayout.LayoutParams((60 * dp).toInt(), -2))
    }

    private fun button(glyph: String, label: String, selected: Boolean, onClick: () -> Unit): View =
        LinearLayout(context).apply {
            orientation = LinearLayout.VERTICAL
            gravity = Gravity.CENTER
            setPadding(0, (5 * dp).toInt(), 0, (5 * dp).toInt())
            setBackgroundColor(if (selected) 0x553A7BFF else Color.TRANSPARENT)
            addView(TextView(context).apply { text = glyph; textSize = 18f; gravity = Gravity.CENTER; setTextColor(Color.BLACK) })
            addView(TextView(context).apply { text = label; textSize = 10f; gravity = Gravity.CENTER; setTextColor(Color.DKGRAY) })
            contentDescription = label
            setOnClickListener { onClick() }
            layoutParams = LinearLayout.LayoutParams((60 * dp).toInt(), -2)
        }
}
