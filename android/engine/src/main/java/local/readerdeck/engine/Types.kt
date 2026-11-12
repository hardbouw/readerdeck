package local.readerdeck.engine

import android.graphics.RectF

/** Same outcomes as the macOS engine (OpenResult in Types.swift). */
sealed class OpenResult {
    data object Ok : OpenResult()
    data object PasswordRequired : OpenResult()
    data object WrongPassword : OpenResult()
    data class UnsupportedSecurity(val filter: String?) : OpenResult()
    data object Corrupt : OpenResult()
    data class Other(val code: Long) : OpenResult()

    val label: String
        get() = when (this) {
            Ok -> "ok"
            PasswordRequired -> "passwordRequired"
            WrongPassword -> "wrongPassword"
            is UnsupportedSecurity -> "unsupportedSecurity(${filter ?: "?"})"
            Corrupt -> "corrupt"
            is Other -> "other($code)"
        }
}

enum class FormType { NONE, ACRO_FORM, XFA_FULL, XFA_FOREGROUND }

enum class FieldType {
    UNKNOWN, PUSH_BUTTON, CHECK_BOX, RADIO_BUTTON, COMBO_BOX, LIST_BOX, TEXT, SIGNATURE, XFA;

    companion object {
        fun of(pdfium: Int) = when (pdfium) {
            1 -> PUSH_BUTTON; 2 -> CHECK_BOX; 3 -> RADIO_BUTTON; 4 -> COMBO_BOX
            5 -> LIST_BOX; 6 -> TEXT; 7 -> SIGNATURE; in 8..15 -> XFA; else -> UNKNOWN
        }
    }
}

/** One widget of a form field. Bounds in PDF page points (origin bottom-left). */
data class FormField(
    val name: String,
    val type: FieldType,
    val page: Int,
    val bounds: RectF,
    val value: String,
    val isChecked: Boolean?,
    val exportValue: String?,
    val options: List<String>,
    val isReadOnly: Boolean,
)

sealed class FieldValue {
    data class Text(val text: String) : FieldValue()
    data class Checked(val on: Boolean) : FieldValue()
    /** Radio export value, or combo/list option label. */
    data class Select(val option: String) : FieldValue()
}

enum class SecurityFilter(val pdfName: String) {
    NONE("none"), STANDARD("Standard"), ADOBE_APS("Adobe.APS"), ADOBE_PUBSEC("Adobe.PubSec"), OTHER("other")
}

data class SecurityInfo(
    val filter: SecurityFilter,
    val filterName: String,
    val subFilter: String? = null,
    val v: Int? = null,
    val r: Int? = null,
    val keyLengthBits: Int? = null,
    val cryptFilterMethod: String? = null,
    val permissions: Int? = null,
    val pdfiumRevision: Int? = null,
) {
    val cipherDescription: String
        get() = when {
            filter == SecurityFilter.NONE -> "none"
            v == 1 -> "RC4-40"
            v == 2 || v == 3 -> "RC4-${keyLengthBits ?: 40}"
            v == 4 && cryptFilterMethod == "AESV2" -> "AES-128"
            v == 4 && cryptFilterMethod == "V2" -> "RC4-128"
            v == 5 -> "AES-256"
            else -> "$filterName V${v ?: "?"}"
        }

    companion object {
        val NONE = SecurityInfo(SecurityFilter.NONE, "none")
    }
}

data class SearchHit(val page: Int, val charIndex: Int, val charCount: Int, val rects: List<RectF>, val context: String)

data class OutlineItem(val depth: Int, val title: String, val pageIndex: Int?)

data class AnnotationInfo(val index: Int, val subtype: Int, val rect: RectF, val contents: String) {
    val isMarkup: Boolean get() = subtype != SUBTYPE_WIDGET && subtype != SUBTYPE_LINK && subtype != SUBTYPE_POPUP

    companion object {
        const val SUBTYPE_TEXT = 1
        const val SUBTYPE_LINK = 2
        const val SUBTYPE_HIGHLIGHT = 9
        const val SUBTYPE_UNDERLINE = 10
        const val SUBTYPE_STRIKEOUT = 12
        const val SUBTYPE_STAMP = 13
        const val SUBTYPE_INK = 15
        const val SUBTYPE_POPUP = 16
        const val SUBTYPE_WIDGET = 20
    }
}

enum class MarkupKind(val subtype: Int) { HIGHLIGHT(9), UNDERLINE(10), STRIKE_OUT(12) }

enum class FormKey(val code: Int) { BACKSPACE(0x08), TAB(0x09), ENTER(0x0D), DELETE(0x2E), LEFT(0x25), RIGHT(0x27) }

class PdfEngineException(message: String) : Exception(message)
