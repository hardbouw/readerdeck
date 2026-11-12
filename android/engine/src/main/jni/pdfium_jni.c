// ReaderDeck Android: thin JNI bridge over PDFium.
//
// Mirrors macos/ReaderDeckEngine (PdfEngine.swift) so both platforms behave
// the same: same form setup (JS platform present, FPDF_LoadXFA when the
// build has XFA), field values set through PDFium's interactive form layer,
// saves via FPDF_SaveAsCopy. Policy (pruning incremental saves, the raw
// /Encrypt parser, error mapping) lives in Kotlin.
//
// Threading: NOT thread-safe. Kotlin calls everything from one thread
// (PdfiumDispatcher), exactly like the Swift PDFiumActor.

#include <android/bitmap.h>
#include <dlfcn.h>
#include <jni.h>
#include <stdint.h>
#include <stdlib.h>
#include <string.h>

#include "fpdf_annot.h"
#include "fpdf_doc.h"
#include "fpdf_edit.h"
#include "fpdf_formfill.h"
#include "fpdf_ppo.h"
#include "fpdf_save.h"
#include "fpdf_signature.h"
#include "fpdf_text.h"
#include "fpdfview.h"

#define JNI_FN(name) Java_local_readerdeck_engine_Native_##name

typedef struct {
  FPDF_DOCUMENT doc;
  FPDF_FORMHANDLE form;
  FPDF_FORMFILLINFO* info;
  IPDF_JSPLATFORM* js;
  uint8_t* buf;        // backing store for FPDF_LoadMemDocument64
  int npages;          // capacity of pages/text arrays
  FPDF_PAGE* pages;    // kept-loaded pages (form interaction)
  FPDF_TEXTPAGE* text;
  uint8_t* touched;    // pages ever parsed (for save pruning)
  int xfa_loaded;
} Doc;

static int g_initialized = 0;
typedef FPDF_BOOL (*LoadXFAFn)(FPDF_DOCUMENT);

// ------------------------------------------------------------------ helpers

static void ensure_capacity(Doc* d) {
  int n = FPDF_GetPageCount(d->doc);
  if (n <= d->npages) return;
  d->pages = realloc(d->pages, sizeof(FPDF_PAGE) * n);
  d->text = realloc(d->text, sizeof(FPDF_TEXTPAGE) * n);
  d->touched = realloc(d->touched, n);
  for (int i = d->npages; i < n; i++) { d->pages[i] = NULL; d->text[i] = NULL; d->touched[i] = 0; }
  d->npages = n;
}

static void close_page_handle(Doc* d, FPDF_PAGE p) {
  if (d->form) {
    FORM_DoPageAAction(p, d->form, FPDFPAGE_AACTION_CLOSE);
    FORM_OnBeforeClosePage(p, d->form);
  }
  FPDF_ClosePage(p);
}

static void close_all_pages(Doc* d) {
  for (int i = 0; i < d->npages; i++) {
    if (d->text[i]) { FPDFText_ClosePage(d->text[i]); d->text[i] = NULL; }
    if (d->pages[i]) { close_page_handle(d, d->pages[i]); d->pages[i] = NULL; }
  }
}

static FPDF_PAGE load_page(Doc* d, int index, int keep, int* temporary) {
  *temporary = 0;
  if (index < 0 || index >= FPDF_GetPageCount(d->doc)) return NULL;
  ensure_capacity(d);
  if (d->pages[index]) return d->pages[index];
  FPDF_PAGE p = FPDF_LoadPage(d->doc, index);
  if (!p) return NULL;
  d->touched[index] = 1;
  if (d->form) {
    FORM_OnAfterLoadPage(p, d->form);
    FORM_DoPageAAction(p, d->form, FPDFPAGE_AACTION_OPEN);
  }
  if (keep) d->pages[index] = p; else *temporary = 1;
  return p;
}

static FPDF_PAGE kept_page(Doc* d, int index) {
  int tmp;
  return load_page(d, index, 1, &tmp);
}

static FPDF_TEXTPAGE text_page(Doc* d, int index) {
  FPDF_PAGE p = kept_page(d, index);
  if (!p) return NULL;
  if (!d->text[index]) d->text[index] = FPDFText_LoadPage(p);
  return d->text[index];
}

// String builder for compact results: fields separated by \x01, records by \x1e.
typedef struct { char* p; size_t len, cap; } SB;
static void sb_add(SB* sb, const char* s, size_t n) {
  if (sb->len + n + 1 > sb->cap) {
    sb->cap = (sb->len + n + 1) * 2 + 256;
    sb->p = realloc(sb->p, sb->cap);
  }
  memcpy(sb->p + sb->len, s, n);
  sb->len += n;
  sb->p[sb->len] = 0;
}
static void sb_str(SB* sb, const char* s) { sb_add(sb, s, strlen(s)); }
static void sb_int(SB* sb, long v) { char t[32]; snprintf(t, sizeof t, "%ld", v); sb_str(sb, t); }
static void sb_float(SB* sb, double v) { char t[48]; snprintf(t, sizeof t, "%.4f", v); sb_str(sb, t); }
static void sb_sep(SB* sb) { sb_add(sb, "\x01", 1); }
static void sb_rec(SB* sb) { sb_add(sb, "\x1e", 1); }

// UTF-16LE -> UTF-8 into the builder (BMP + surrogate pairs).
static void sb_wide(SB* sb, const FPDF_WCHAR* w, unsigned long bytes) {
  unsigned long n = bytes / 2;
  for (unsigned long i = 0; i < n; i++) {
    uint32_t c = w[i];
    if (c == 0) break;
    if (c >= 0xD800 && c < 0xDC00 && i + 1 < n) { c = 0x10000 + ((c - 0xD800) << 10) + (w[i + 1] - 0xDC00); i++; }
    char t[4]; int k = 0;
    if (c < 0x80) t[k++] = (char)c;
    else if (c < 0x800) { t[k++] = 0xC0 | (c >> 6); t[k++] = 0x80 | (c & 0x3F); }
    else if (c < 0x10000) { t[k++] = 0xE0 | (c >> 12); t[k++] = 0x80 | ((c >> 6) & 0x3F); t[k++] = 0x80 | (c & 0x3F); }
    else { t[k++] = 0xF0 | (c >> 18); t[k++] = 0x80 | ((c >> 12) & 0x3F); t[k++] = 0x80 | ((c >> 6) & 0x3F); t[k++] = 0x80 | (c & 0x3F); }
    // never emit our separators
    if (k == 1 && (t[0] == '\x01' || t[0] == '\x1e' || t[0] == '\x02')) t[0] = ' ';
    sb_add(sb, t, k);
  }
}

static jstring sb_finish(JNIEnv* env, SB* sb) {
  jstring r = (*env)->NewStringUTF(env, sb->p ? sb->p : "");
  free(sb->p);
  return r;
}

// Reads a UTF-16 string from FPDF "fill buffer" style calls.
#define READ_WIDE(sb, CALL)                                              \
  do {                                                                   \
    unsigned long _n = (CALL(NULL, 0));                                  \
    if (_n >= 2) {                                                       \
      FPDF_WCHAR* _b = malloc(_n);                                       \
      CALL(_b, _n);                                                      \
      sb_wide(sb, _b, _n);                                               \
      free(_b);                                                          \
    }                                                                    \
  } while (0)

static FPDF_WCHAR* jstring_to_wide(JNIEnv* env, jstring s) {
  jsize n = (*env)->GetStringLength(env, s);
  FPDF_WCHAR* w = malloc(sizeof(FPDF_WCHAR) * (n + 1));
  (*env)->GetStringRegion(env, s, 0, n, (jchar*)w);
  w[n] = 0;
  return w;
}

// ------------------------------------------------------------------ library

JNIEXPORT void JNICALL JNI_FN(init)(JNIEnv* env, jclass cls) {
  if (g_initialized) return;
  FPDF_LIBRARY_CONFIG config;
  memset(&config, 0, sizeof config);
  config.version = 2;
  FPDF_InitLibraryWithConfig(&config);
  g_initialized = 1;
}

JNIEXPORT jboolean JNICALL JNI_FN(isV8)(JNIEnv* env, jclass cls) {
  return dlsym(RTLD_DEFAULT, "FPDF_GetRecommendedV8Flags") != NULL;
}

JNIEXPORT jlong JNICALL JNI_FN(lastError)(JNIEnv* env, jclass cls) { return (jlong)FPDF_GetLastError(); }

// ------------------------------------------------------------------ open/close

static void setup_forms(Doc* d) {
  d->js = calloc(1, sizeof(IPDF_JSPLATFORM));
  d->js->version = 3;  // all callbacks NULL; a non-NULL platform enables JS
  d->info = calloc(1, sizeof(FPDF_FORMFILLINFO));
  d->info->version = 2;
  d->info->m_pJsPlatform = d->js;
  d->form = FPDFDOC_InitFormFillEnvironment(d->doc, d->info);
  if (!d->form) return;
  if (dlsym(RTLD_DEFAULT, "FPDF_BStr_Init")) {  // XFA build (plain exports a stub LoadXFA)
    LoadXFAFn fn = (LoadXFAFn)dlsym(RTLD_DEFAULT, "FPDF_LoadXFA");
    if (fn) d->xfa_loaded = fn(d->doc) ? 1 : 0;
  }
  FORM_DoDocumentJSAction(d->form);
  FORM_DoDocumentOpenAction(d->form);
}

JNIEXPORT jlong JNICALL JNI_FN(open)(JNIEnv* env, jclass cls, jbyteArray data, jstring password) {
  jsize n = (*env)->GetArrayLength(env, data);
  uint8_t* buf = malloc(n > 0 ? n : 1);
  (*env)->GetByteArrayRegion(env, data, 0, n, (jbyte*)buf);
  const char* pw = password ? (*env)->GetStringUTFChars(env, password, NULL) : NULL;
  FPDF_DOCUMENT doc = FPDF_LoadMemDocument64(buf, (size_t)n, pw);
  if (pw) (*env)->ReleaseStringUTFChars(env, password, pw);
  if (!doc) { free(buf); return 0; }
  Doc* d = calloc(1, sizeof(Doc));
  d->doc = doc;
  d->buf = buf;
  ensure_capacity(d);
  setup_forms(d);
  return (jlong)(intptr_t)d;
}

JNIEXPORT void JNICALL JNI_FN(close)(JNIEnv* env, jclass cls, jlong h) {
  Doc* d = (Doc*)(intptr_t)h;
  if (!d) return;
  close_all_pages(d);
  if (d->form) {
    FORM_DoDocumentAAction(d->form, FPDFDOC_AACTION_WC);
    FPDFDOC_ExitFormFillEnvironment(d->form);
  }
  FPDF_CloseDocument(d->doc);
  free(d->info); free(d->js); free(d->buf);
  free(d->pages); free(d->text); free(d->touched);
  free(d);
}

// ------------------------------------------------------------------ info

#define DOC(h) ((Doc*)(intptr_t)(h))

JNIEXPORT jint JNICALL JNI_FN(pageCount)(JNIEnv* env, jclass cls, jlong h) { return FPDF_GetPageCount(DOC(h)->doc); }

JNIEXPORT jfloatArray JNICALL JNI_FN(pageSize)(JNIEnv* env, jclass cls, jlong h, jint i) {
  FS_SIZEF s;
  if (!FPDF_GetPageSizeByIndexF(DOC(h)->doc, i, &s)) return NULL;
  jfloatArray r = (*env)->NewFloatArray(env, 2);
  float v[2] = {s.width, s.height};
  (*env)->SetFloatArrayRegion(env, r, 0, 2, v);
  return r;
}

JNIEXPORT jint JNICALL JNI_FN(formType)(JNIEnv* env, jclass cls, jlong h) { return FPDF_GetFormType(DOC(h)->doc); }
JNIEXPORT jboolean JNICALL JNI_FN(xfaLoaded)(JNIEnv* env, jclass cls, jlong h) { return DOC(h)->xfa_loaded; }
JNIEXPORT jint JNICALL JNI_FN(securityRevision)(JNIEnv* env, jclass cls, jlong h) { return FPDF_GetSecurityHandlerRevision(DOC(h)->doc); }
JNIEXPORT jlong JNICALL JNI_FN(permissions)(JNIEnv* env, jclass cls, jlong h) { return (jlong)FPDF_GetDocPermissions(DOC(h)->doc); }
JNIEXPORT jint JNICALL JNI_FN(signatureCount)(JNIEnv* env, jclass cls, jlong h) { return FPDF_GetSignatureCount(DOC(h)->doc); }

JNIEXPORT jstring JNICALL JNI_FN(metaText)(JNIEnv* env, jclass cls, jlong h, jstring key) {
  const char* k = (*env)->GetStringUTFChars(env, key, NULL);
  SB sb = {0};
#define META(b, n) FPDF_GetMetaText(DOC(h)->doc, k, b, n)
  READ_WIDE(&sb, META);
#undef META
  (*env)->ReleaseStringUTFChars(env, key, k);
  return sb_finish(env, &sb);
}

JNIEXPORT jintArray JNICALL JNI_FN(touchedPages)(JNIEnv* env, jclass cls, jlong h) {
  Doc* d = DOC(h);
  int count = 0;
  for (int i = 0; i < d->npages; i++) count += d->touched[i] ? 1 : 0;
  jintArray r = (*env)->NewIntArray(env, count);
  int k = 0;
  for (int i = 0; i < d->npages; i++) if (d->touched[i]) { jint v = i; (*env)->SetIntArrayRegion(env, r, k++, 1, &v); }
  return r;
}

JNIEXPORT jboolean JNICALL JNI_FN(hasTextPage)(JNIEnv* env, jclass cls, jlong h, jint i) {
  Doc* d = DOC(h);
  return i >= 0 && i < d->npages && d->text[i] != NULL;
}

JNIEXPORT void JNICALL JNI_FN(loadPage)(JNIEnv* env, jclass cls, jlong h, jint i, jboolean withText) {
  Doc* d = DOC(h);
  if (withText) text_page(d, i); else kept_page(d, i);
}

// ------------------------------------------------------------------ render

// True when the page has annotations other than widgets, links and popups.
static int has_markup(FPDF_PAGE p) {
  int n = FPDFPage_GetAnnotCount(p);
  for (int i = 0; i < n; i++) {
    FPDF_ANNOTATION a = FPDFPage_GetAnnot(p, i);
    if (!a) continue;
    int t = FPDFAnnot_GetSubtype(a);
    FPDFPage_CloseAnnot(a);
    if (t != FPDF_ANNOT_WIDGET && t != FPDF_ANNOT_LINK && t != FPDF_ANNOT_POPUP) return 1;
  }
  return 0;
}

// Renders the tile (tileX, tileY, bitmap size) of a page laid out at
// pageW x pageH into an ARGB_8888 Android bitmap. FPDF_REVERSE_BYTE_ORDER
// makes PDFium write RGBA, which is Android's in-memory order.
JNIEXPORT jboolean JNICALL JNI_FN(render)(JNIEnv* env, jclass cls, jlong h, jint index, jobject bitmap,
                                          jint pageW, jint pageH, jint tileX, jint tileY, jboolean printing) {
  Doc* d = DOC(h);
  AndroidBitmapInfo info;
  void* pixels;
  if (AndroidBitmap_getInfo(env, bitmap, &info) < 0 || info.format != ANDROID_BITMAP_FORMAT_RGBA_8888) return JNI_FALSE;
  int tmp;
  FPDF_PAGE p = load_page(d, index, 0, &tmp);
  if (!p) return JNI_FALSE;
  if (AndroidBitmap_lockPixels(env, bitmap, &pixels) < 0) { if (tmp) close_page_handle(d, p); return JNI_FALSE; }
  FPDF_BITMAP bmp = FPDFBitmap_CreateEx(info.width, info.height, FPDFBitmap_BGRA, pixels, info.stride);
  FPDFBitmap_FillRect(bmp, 0, 0, info.width, info.height, 0xFFFFFFFF);
  int base = FPDF_REVERSE_BYTE_ORDER | (printing ? FPDF_PRINTING : 0);
  if (!d->form || !has_markup(p)) {
    FPDF_RenderPageBitmap(bmp, p, -tileX, -tileY, pageW, pageH, 0, base | FPDF_ANNOT);
    if (d->form) FPDF_FFLDraw(d->form, bmp, p, -tileX, -tileY, pageW, pageH, 0, base | FPDF_ANNOT);
  } else {
    // FPDF_FFLDraw paints form fields AFTER all other annotations, which
    // would put signatures/markup underneath fields. Render without and with
    // annotations, draw the fields, then copy every pixel the annotations
    // changed back on top (same as the macOS engine).
    size_t n = (size_t)info.stride * info.height;
    FPDF_RenderPageBitmap(bmp, p, -tileX, -tileY, pageW, pageH, 0, base);
    uint8_t* content = malloc(n);
    uint8_t* annots = malloc(n);
    memcpy(content, pixels, n);
    memset(annots, 0xFF, n);
    FPDF_BITMAP b2 = FPDFBitmap_CreateEx(info.width, info.height, FPDFBitmap_BGRA, annots, info.stride);
    FPDF_RenderPageBitmap(b2, p, -tileX, -tileY, pageW, pageH, 0, base | FPDF_ANNOT);
    FPDFBitmap_Destroy(b2);
    FPDF_FFLDraw(d->form, bmp, p, -tileX, -tileY, pageW, pageH, 0, base | FPDF_ANNOT);
    uint32_t* dst = (uint32_t*)pixels;
    const uint32_t* c = (const uint32_t*)content;
    const uint32_t* a = (const uint32_t*)annots;
    for (size_t i = 0; i < n / 4; i++) if (c[i] != a[i]) dst[i] = a[i];
    free(content);
    free(annots);
  }
  FPDFBitmap_Destroy(bmp);
  AndroidBitmap_unlockPixels(env, bitmap);
  if (tmp) close_page_handle(d, p);
  return JNI_TRUE;
}

// ------------------------------------------------------------------ forms

// Returns records: name, type, page, left, bottom, right, top, value,
// checked(-1/0/1), export, options(\x02-joined), readonly.
JNIEXPORT jstring JNICALL JNI_FN(listFields)(JNIEnv* env, jclass cls, jlong h, jint index) {
  Doc* d = DOC(h);
  SB sb = {0};
  FPDF_PAGE p = kept_page(d, index);
  if (!p || !d->form) return sb_finish(env, &sb);
  FPDF_FORMHANDLE f = d->form;
  int n = FPDFPage_GetAnnotCount(p);
  for (int i = 0; i < n; i++) {
    FPDF_ANNOTATION a = FPDFPage_GetAnnot(p, i);
    if (!a) continue;
    if (FPDFAnnot_GetSubtype(a) == FPDF_ANNOT_WIDGET) {
      int type = FPDFAnnot_GetFormFieldType(f, a);
      FS_RECTF r; FPDFAnnot_GetRect(a, &r);
#define NAME(b, l) FPDFAnnot_GetFormFieldName(f, a, b, l)
#define VALUE(b, l) FPDFAnnot_GetFormFieldValue(f, a, b, l)
#define EXPORT(b, l) FPDFAnnot_GetFormFieldExportValue(f, a, b, l)
      READ_WIDE(&sb, NAME); sb_sep(&sb);
      sb_int(&sb, type); sb_sep(&sb);
      sb_int(&sb, index); sb_sep(&sb);
      sb_float(&sb, r.left < r.right ? r.left : r.right); sb_sep(&sb);
      sb_float(&sb, r.bottom < r.top ? r.bottom : r.top); sb_sep(&sb);
      sb_float(&sb, r.left < r.right ? r.right : r.left); sb_sep(&sb);
      sb_float(&sb, r.bottom < r.top ? r.top : r.bottom); sb_sep(&sb);
      READ_WIDE(&sb, VALUE); sb_sep(&sb);
      int button = type == FPDF_FORMFIELD_CHECKBOX || type == FPDF_FORMFIELD_RADIOBUTTON;
      sb_int(&sb, button ? (FPDFAnnot_IsChecked(f, a) ? 1 : 0) : -1); sb_sep(&sb);
      if (button) READ_WIDE(&sb, EXPORT);
      sb_sep(&sb);
      if (type == FPDF_FORMFIELD_COMBOBOX || type == FPDF_FORMFIELD_LISTBOX) {
        int oc = FPDFAnnot_GetOptionCount(f, a);
        for (int k = 0; k < oc; k++) {
          if (k) sb_add(&sb, "\x02", 1);
#define OPT(b, l) FPDFAnnot_GetOptionLabel(f, a, k, b, l)
          READ_WIDE(&sb, OPT);
#undef OPT
        }
      }
      sb_sep(&sb);
      sb_int(&sb, (FPDFAnnot_GetFormFieldFlags(f, a) & FPDF_FORMFLAG_READONLY) ? 1 : 0);
      sb_rec(&sb);
#undef NAME
#undef VALUE
#undef EXPORT
    }
    FPDFPage_CloseAnnot(a);
  }
  return sb_finish(env, &sb);
}

static int wide_equals(FPDF_FORMHANDLE f, FPDF_ANNOTATION a, const FPDF_WCHAR* want, int which, int optIndex) {
  unsigned long n = which == 0 ? FPDFAnnot_GetFormFieldName(f, a, NULL, 0)
                  : which == 1 ? FPDFAnnot_GetFormFieldExportValue(f, a, NULL, 0)
                               : FPDFAnnot_GetOptionLabel(f, a, optIndex, NULL, 0);
  if (n < 2) return want[0] == 0;
  FPDF_WCHAR* b = malloc(n);
  if (which == 0) FPDFAnnot_GetFormFieldName(f, a, b, n);
  else if (which == 1) FPDFAnnot_GetFormFieldExportValue(f, a, b, n);
  else FPDFAnnot_GetOptionLabel(f, a, optIndex, b, n);
  int eq = 1;
  unsigned long len = n / 2 - 1, i = 0;
  for (; i < len && want[i]; i++) if (b[i] != want[i]) { eq = 0; break; }
  if (eq && (i != len || want[i] != 0)) eq = 0;
  free(b);
  return eq;
}

static void click_annot(FPDF_FORMHANDLE f, FPDF_PAGE p, FPDF_ANNOTATION a) {
  FS_RECTF r; FPDFAnnot_GetRect(a, &r);
  double x = (r.left + r.right) / 2, y = (r.top + r.bottom) / 2;
  FORM_OnMouseMove(f, p, 0, x, y);
  FORM_OnLButtonDown(f, p, 0, x, y);
  FORM_OnLButtonUp(f, p, 0, x, y);
  FORM_ForceToKillFocus(f);
}

// kind: 0 = text, 1 = checked ("1"/"0"), 2 = select (radio export / option label)
// Returns 0 ok, 1 field not found, 2 value not supported.
JNIEXPORT jint JNICALL JNI_FN(setFieldValue)(JNIEnv* env, jclass cls, jlong h, jstring jname, jint kind, jstring jvalue) {
  Doc* d = DOC(h);
  if (!d->form) return 1;
  FPDF_FORMHANDLE f = d->form;
  FPDF_WCHAR* name = jstring_to_wide(env, jname);
  FPDF_WCHAR* value = jstring_to_wide(env, jvalue);
  int result = 1;
  int pc = FPDF_GetPageCount(d->doc);
  for (int pi = 0; pi < pc && result == 1; pi++) {
    FPDF_PAGE p = kept_page(d, pi);
    if (!p) continue;
    int n = FPDFPage_GetAnnotCount(p);
    for (int i = 0; i < n && (result == 1 || result == 3); i++) {
      FPDF_ANNOTATION a = FPDFPage_GetAnnot(p, i);
      if (!a) continue;
      if (FPDFAnnot_GetSubtype(a) == FPDF_ANNOT_WIDGET && wide_equals(f, a, name, 0, 0)) {
        int type = FPDFAnnot_GetFormFieldType(f, a);
        if (kind == 0 && (type == FPDF_FORMFIELD_TEXTFIELD || type == FPDF_FORMFIELD_COMBOBOX)) {
          if (FORM_SetFocusedAnnot(f, a)) {
            FORM_SelectAllText(f, p);
            FORM_ReplaceSelection(f, p, value);
            FORM_ForceToKillFocus(f);
            result = 0;
          }
        } else if (kind == 1 && type == FPDF_FORMFIELD_CHECKBOX) {
          int want = value[0] == '1';
          if ((FPDFAnnot_IsChecked(f, a) ? 1 : 0) != want) click_annot(f, p, a);
          result = 0;
        } else if (kind == 2 && type == FPDF_FORMFIELD_RADIOBUTTON) {
          if (wide_equals(f, a, value, 1, 0)) {
            if (!FPDFAnnot_IsChecked(f, a)) click_annot(f, p, a);
            result = 0;
          } else {
            result = 3;  // field exists, keep looking for the widget
          }
        } else if (kind == 2 && (type == FPDF_FORMFIELD_COMBOBOX || type == FPDF_FORMFIELD_LISTBOX)) {
          int oc = FPDFAnnot_GetOptionCount(f, a), idx = -1;
          for (int k = 0; k < oc; k++) if (wide_equals(f, a, value, 2, k)) { idx = k; break; }
          if (idx >= 0 && FORM_SetFocusedAnnot(f, a)) {
            FORM_SetIndexSelected(f, p, idx, 1);
            FORM_ForceToKillFocus(f);
            result = 0;
          } else {
            result = 2;
          }
        } else {
          result = 2;
        }
      }
      FPDFPage_CloseAnnot(a);
    }
  }
  free(name); free(value);
  return result == 3 ? 2 : result;
}

// Live form input (touch / keyboard), page coordinates.
JNIEXPORT jint JNICALL JNI_FN(fieldAt)(JNIEnv* env, jclass cls, jlong h, jint page, jdouble x, jdouble y) {
  Doc* d = DOC(h);
  FPDF_PAGE p = kept_page(d, page);
  return (p && d->form) ? FPDFPage_HasFormFieldAtPoint(d->form, p, x, y) : -1;
}

JNIEXPORT jboolean JNICALL JNI_FN(formMouse)(JNIEnv* env, jclass cls, jlong h, jint page, jint kind, jdouble x, jdouble y) {
  Doc* d = DOC(h);
  FPDF_PAGE p = kept_page(d, page);
  if (!p || !d->form) return JNI_FALSE;
  switch (kind) {
    case 0: return FORM_OnMouseMove(d->form, p, 0, x, y);
    case 1: return FORM_OnLButtonDown(d->form, p, 0, x, y);
    case 2: return FORM_OnLButtonUp(d->form, p, 0, x, y);
    default: return FORM_OnLButtonDoubleClick(d->form, p, 0, x, y);
  }
}

JNIEXPORT jint JNICALL JNI_FN(focusedPage)(JNIEnv* env, jclass cls, jlong h) {
  Doc* d = DOC(h);
  if (!d->form) return -1;
  int page = -1;
  FPDF_ANNOTATION a = NULL;
  if (!FORM_GetFocusedAnnot(d->form, &page, &a) || !a) return -1;
  FPDFPage_CloseAnnot(a);
  return page;
}

JNIEXPORT jboolean JNICALL JNI_FN(formKey)(JNIEnv* env, jclass cls, jlong h, jint page, jint key) {
  Doc* d = DOC(h);
  FPDF_PAGE p = kept_page(d, page);
  if (!p || !d->form) return JNI_FALSE;
  int handled = FORM_OnKeyDown(d->form, p, key, 0);
  if (!handled && (key == 0x08 || key == 0x0D)) handled = FORM_OnChar(d->form, p, key, 0);  // see Swift engine
  FORM_OnKeyUp(d->form, p, key, 0);
  return handled;
}

JNIEXPORT jboolean JNICALL JNI_FN(typeText)(JNIEnv* env, jclass cls, jlong h, jint page, jstring text) {
  Doc* d = DOC(h);
  FPDF_PAGE p = kept_page(d, page);
  if (!p || !d->form) return JNI_FALSE;
  jsize n = (*env)->GetStringLength(env, text);
  const jchar* c = (*env)->GetStringChars(env, text, NULL);
  int handled = 0;
  for (jsize i = 0; i < n; i++) handled |= FORM_OnChar(d->form, p, c[i], 0);
  (*env)->ReleaseStringChars(env, text, c);
  return handled;
}

// Acrobat-style tint on fillable fields (alpha 0 = off). Off by default so
// renders match other engines; the viewer app turns it on.
JNIEXPORT void JNICALL JNI_FN(setFieldHighlight)(JNIEnv* env, jclass cls, jlong h, jint rgb, jint alpha) {
  Doc* d = DOC(h);
  if (!d->form) return;
  FPDF_SetFormFieldHighlightColor(d->form, 0, (unsigned long)(rgb & 0xFFFFFF));
  FPDF_SetFormFieldHighlightAlpha(d->form, (unsigned char)alpha);
}

JNIEXPORT void JNICALL JNI_FN(killFocus)(JNIEnv* env, jclass cls, jlong h) {
  if (DOC(h)->form) FORM_ForceToKillFocus(DOC(h)->form);
}

// ------------------------------------------------------------------ save

typedef struct { FPDF_FILEWRITE fw; uint8_t* p; size_t len, cap; } Sink;
static int sink_write(FPDF_FILEWRITE* self, const void* data, unsigned long size) {
  Sink* s = (Sink*)self;  // fw is the first member
  if (s->len + size > s->cap) { s->cap = (s->len + size) * 2 + 4096; s->p = realloc(s->p, s->cap); }
  memcpy(s->p + s->len, data, size);
  s->len += size;
  return 1;
}

static jbyteArray save_doc(JNIEnv* env, FPDF_DOCUMENT doc, FPDF_DWORD flags) {
  Sink s; memset(&s, 0, sizeof s);
  s.fw.version = 1;
  s.fw.WriteBlock = sink_write;
  jbyteArray r = NULL;
  if (FPDF_SaveAsCopy(doc, &s.fw, flags)) {
    r = (*env)->NewByteArray(env, (jsize)s.len);
    (*env)->SetByteArrayRegion(env, r, 0, (jsize)s.len, (const jbyte*)s.p);
  }
  free(s.p);
  return r;
}

JNIEXPORT jbyteArray JNICALL JNI_FN(saveRaw)(JNIEnv* env, jclass cls, jlong h, jboolean incremental) {
  Doc* d = DOC(h);
  if (d->form) FORM_ForceToKillFocus(d->form);
  return save_doc(env, d->doc, incremental ? FPDF_INCREMENTAL : FPDF_NO_INCREMENTAL);
}

// ------------------------------------------------------------------ text & search

JNIEXPORT jstring JNICALL JNI_FN(text)(JNIEnv* env, jclass cls, jlong h, jint page, jint start, jint count) {
  FPDF_TEXTPAGE t = text_page(DOC(h), page);
  if (!t) return (*env)->NewStringUTF(env, "");
  int total = FPDFText_CountChars(t);
  if (start < 0) start = 0;
  if (count < 0 || start + count > total) count = total - start;
  if (count <= 0) return (*env)->NewStringUTF(env, "");
  unsigned short* buf = malloc(sizeof(unsigned short) * (count + 1));
  int n = FPDFText_GetText(t, start, count, buf);
  jstring r = (*env)->NewString(env, buf, n > 0 ? n - 1 : 0);
  free(buf);
  return r;
}

JNIEXPORT jint JNICALL JNI_FN(charIndexAt)(JNIEnv* env, jclass cls, jlong h, jint page, jdouble x, jdouble y, jdouble tol) {
  FPDF_TEXTPAGE t = text_page(DOC(h), page);
  return t ? FPDFText_GetCharIndexAtPos(t, x, y, tol, tol) : -1;
}

// rects as [l, b, r, t] * n in page points
JNIEXPORT jfloatArray JNICALL JNI_FN(textRects)(JNIEnv* env, jclass cls, jlong h, jint page, jint start, jint count) {
  FPDF_TEXTPAGE t = text_page(DOC(h), page);
  int n = t ? FPDFText_CountRects(t, start, count) : 0;
  if (n < 0) n = 0;
  jfloatArray r = (*env)->NewFloatArray(env, n * 4);
  for (int i = 0; i < n; i++) {
    double l, top, rt, b;
    if (!FPDFText_GetRect(t, i, &l, &top, &rt, &b)) continue;
    float v[4] = {(float)l, (float)b, (float)rt, (float)top};
    (*env)->SetFloatArrayRegion(env, r, i * 4, 4, v);
  }
  return r;
}

// returns [start, count] pairs on one page
JNIEXPORT jintArray JNICALL JNI_FN(search)(JNIEnv* env, jclass cls, jlong h, jint page, jstring query, jint flags) {
  FPDF_TEXTPAGE t = text_page(DOC(h), page);
  if (!t) return (*env)->NewIntArray(env, 0);
  FPDF_WCHAR* q = jstring_to_wide(env, query);
  int cap = 64, n = 0;
  jint* res = malloc(sizeof(jint) * cap);
  FPDF_SCHHANDLE s = FPDFText_FindStart(t, q, (unsigned long)flags, 0);
  while (s && FPDFText_FindNext(s) && n < 20000) {
    if (n + 2 > cap) { cap *= 2; res = realloc(res, sizeof(jint) * cap); }
    res[n++] = FPDFText_GetSchResultIndex(s);
    res[n++] = FPDFText_GetSchCount(s);
  }
  if (s) FPDFText_FindClose(s);
  jintArray r = (*env)->NewIntArray(env, n);
  (*env)->SetIntArrayRegion(env, r, 0, n, res);
  free(res); free(q);
  return r;
}

// ------------------------------------------------------------------ outline

static void outline_walk(Doc* d, FPDF_BOOKMARK parent, int depth, SB* sb, int* budget) {
  if (depth > 32) return;
  FPDF_BOOKMARK bm = FPDFBookmark_GetFirstChild(d->doc, parent);
  while (bm && (*budget)-- > 0) {
    FPDF_DEST dest = FPDFBookmark_GetDest(d->doc, bm);
    if (!dest) { FPDF_ACTION act = FPDFBookmark_GetAction(bm); if (act) dest = FPDFAction_GetDest(d->doc, act); }
    int page = dest ? FPDFDest_GetDestPageIndex(d->doc, dest) : -1;
    sb_int(sb, depth); sb_sep(sb);
#define TITLE(b, l) FPDFBookmark_GetTitle(bm, b, l)
    READ_WIDE(sb, TITLE);
#undef TITLE
    sb_sep(sb); sb_int(sb, page); sb_rec(sb);
    outline_walk(d, bm, depth + 1, sb, budget);
    bm = FPDFBookmark_GetNextSibling(d->doc, bm);
  }
}

JNIEXPORT jstring JNICALL JNI_FN(outline)(JNIEnv* env, jclass cls, jlong h) {
  SB sb = {0};
  int budget = 10000;
  outline_walk(DOC(h), NULL, 0, &sb, &budget);
  return sb_finish(env, &sb);
}

// ------------------------------------------------------------------ page tools

JNIEXPORT jint JNICALL JNI_FN(rotation)(JNIEnv* env, jclass cls, jlong h, jint page) {
  FPDF_PAGE p = kept_page(DOC(h), page);
  return p ? FPDFPage_GetRotation(p) * 90 : 0;
}

JNIEXPORT void JNICALL JNI_FN(rotate)(JNIEnv* env, jclass cls, jlong h, jint page, jint quarterTurns) {
  FPDF_PAGE p = kept_page(DOC(h), page);
  if (p) FPDFPage_SetRotation(p, ((FPDFPage_GetRotation(p) + quarterTurns) % 4 + 4) % 4);
}

JNIEXPORT void JNICALL JNI_FN(deletePage)(JNIEnv* env, jclass cls, jlong h, jint page) {
  Doc* d = DOC(h);
  close_all_pages(d);
  FPDFPage_Delete(d->doc, page);
  memset(d->touched, 0, d->npages);
}

JNIEXPORT jboolean JNICALL JNI_FN(movePages)(JNIEnv* env, jclass cls, jlong h, jintArray pages, jint dest) {
  Doc* d = DOC(h);
  close_all_pages(d);
  jsize n = (*env)->GetArrayLength(env, pages);
  jint* idx = (*env)->GetIntArrayElements(env, pages, NULL);
  FPDF_BOOL ok = FPDF_MovePages(d->doc, (const int*)idx, (unsigned long)n, dest);
  (*env)->ReleaseIntArrayElements(env, pages, idx, JNI_ABORT);
  memset(d->touched, 0, d->npages);
  return ok;
}

JNIEXPORT void JNICALL JNI_FN(insertBlankPage)(JNIEnv* env, jclass cls, jlong h, jint at, jdouble w, jdouble hh) {
  Doc* d = DOC(h);
  close_all_pages(d);
  FPDF_PAGE p = FPDFPage_New(d->doc, at, w, hh);
  if (p) FPDF_ClosePage(p);
  ensure_capacity(d);
}

JNIEXPORT jboolean JNICALL JNI_FN(importPages)(JNIEnv* env, jclass cls, jlong h, jlong src, jintArray pages, jint at) {
  Doc* d = DOC(h);
  close_all_pages(d);
  jsize n = (*env)->GetArrayLength(env, pages);
  jint* idx = (*env)->GetIntArrayElements(env, pages, NULL);
  FPDF_BOOL ok = FPDF_ImportPagesByIndex(d->doc, DOC(src)->doc, (const int*)idx, (unsigned long)n, at);
  (*env)->ReleaseIntArrayElements(env, pages, idx, JNI_ABORT);
  ensure_capacity(d);
  return ok;
}

JNIEXPORT jbyteArray JNICALL JNI_FN(extractPages)(JNIEnv* env, jclass cls, jlong h, jintArray pages) {
  Doc* d = DOC(h);
  if (d->form) FORM_ForceToKillFocus(d->form);
  FPDF_DOCUMENT nd = FPDF_CreateNewDocument();
  jsize n = (*env)->GetArrayLength(env, pages);
  jint* idx = (*env)->GetIntArrayElements(env, pages, NULL);
  FPDF_BOOL ok = FPDF_ImportPagesByIndex(nd, d->doc, (const int*)idx, (unsigned long)n, 0);
  (*env)->ReleaseIntArrayElements(env, pages, idx, JNI_ABORT);
  jbyteArray r = ok ? save_doc(env, nd, FPDF_NO_INCREMENTAL) : NULL;
  FPDF_CloseDocument(nd);
  return r;
}

// ------------------------------------------------------------------ annotations

static FS_RECTF fsrect(double l, double b, double r, double t) { FS_RECTF x = {(float)l, (float)t, (float)r, (float)b}; return x; }

// records: index, subtype, l, b, r, t, contents
JNIEXPORT jstring JNICALL JNI_FN(annotations)(JNIEnv* env, jclass cls, jlong h, jint page) {
  SB sb = {0};
  FPDF_PAGE p = kept_page(DOC(h), page);
  if (!p) return sb_finish(env, &sb);
  int n = FPDFPage_GetAnnotCount(p);
  for (int i = 0; i < n; i++) {
    FPDF_ANNOTATION a = FPDFPage_GetAnnot(p, i);
    if (!a) continue;
    FS_RECTF r; FPDFAnnot_GetRect(a, &r);
    sb_int(&sb, i); sb_sep(&sb);
    sb_int(&sb, FPDFAnnot_GetSubtype(a)); sb_sep(&sb);
    sb_float(&sb, r.left < r.right ? r.left : r.right); sb_sep(&sb);
    sb_float(&sb, r.bottom < r.top ? r.bottom : r.top); sb_sep(&sb);
    sb_float(&sb, r.left < r.right ? r.right : r.left); sb_sep(&sb);
    sb_float(&sb, r.bottom < r.top ? r.top : r.bottom); sb_sep(&sb);
#define CONTENTS(b, l) FPDFAnnot_GetStringValue(a, "Contents", b, l)
    READ_WIDE(&sb, CONTENTS);
#undef CONTENTS
    sb_rec(&sb);
    FPDFPage_CloseAnnot(a);
  }
  return sb_finish(env, &sb);
}

JNIEXPORT jboolean JNICALL JNI_FN(removeAnnotation)(JNIEnv* env, jclass cls, jlong h, jint page, jint index) {
  FPDF_PAGE p = kept_page(DOC(h), page);
  return p ? FPDFPage_RemoveAnnot(p, index) : JNI_FALSE;
}

static void set_string(JNIEnv* env, FPDF_ANNOTATION a, const char* key, jstring value) {
  if (!value) return;
  FPDF_WCHAR* w = jstring_to_wide(env, value);
  FPDFAnnot_SetStringValue(a, key, w);
  free(w);
}

// rects: [l, b, r, t] * n ; color 0xAARRGGBB
JNIEXPORT jboolean JNICALL JNI_FN(addMarkup)(JNIEnv* env, jclass cls, jlong h, jint page, jint subtype, jfloatArray rects, jint argb) {
  FPDF_PAGE p = kept_page(DOC(h), page);
  jsize n = (*env)->GetArrayLength(env, rects) / 4;
  if (!p || n == 0) return JNI_FALSE;
  FPDF_ANNOTATION a = FPDFPage_CreateAnnot(p, subtype);
  if (!a) return JNI_FALSE;
  jfloat* v = (*env)->GetFloatArrayElements(env, rects, NULL);
  FPDFAnnot_SetColor(a, FPDFANNOT_COLORTYPE_Color, (argb >> 16) & 0xFF, (argb >> 8) & 0xFF, argb & 0xFF, (argb >> 24) & 0xFF);
  float l = v[0], b = v[1], r = v[2], t = v[3];
  for (int i = 0; i < n; i++) {
    float* q = v + i * 4;
    FS_QUADPOINTSF qp = {q[0], q[3], q[2], q[3], q[0], q[1], q[2], q[1]};
    FPDFAnnot_AppendAttachmentPoints(a, &qp);
    if (q[0] < l) l = q[0];
    if (q[1] < b) b = q[1];
    if (q[2] > r) r = q[2];
    if (q[3] > t) t = q[3];
  }
  (*env)->ReleaseFloatArrayElements(env, rects, v, JNI_ABORT);
  FS_RECTF br = fsrect(l, b, r, t);
  FPDFAnnot_SetRect(a, &br);
  FPDFAnnot_SetFlags(a, FPDF_ANNOT_FLAG_PRINT);
  FPDFPage_CloseAnnot(a);
  return JNI_TRUE;
}

// points: x,y pairs; counts: points per stroke
JNIEXPORT jboolean JNICALL JNI_FN(addInk)(JNIEnv* env, jclass cls, jlong h, jint page, jfloatArray points, jintArray counts, jint argb, jfloat width) {
  FPDF_PAGE p = kept_page(DOC(h), page);
  if (!p) return JNI_FALSE;
  FPDF_ANNOTATION a = FPDFPage_CreateAnnot(p, FPDF_ANNOT_INK);
  if (!a) return JNI_FALSE;
  FPDFAnnot_SetColor(a, FPDFANNOT_COLORTYPE_Color, (argb >> 16) & 0xFF, (argb >> 8) & 0xFF, argb & 0xFF, (argb >> 24) & 0xFF);
  FPDFAnnot_SetBorder(a, 0, 0, width);
  jsize ns = (*env)->GetArrayLength(env, counts);
  jint* c = (*env)->GetIntArrayElements(env, counts, NULL);
  jfloat* v = (*env)->GetFloatArrayElements(env, points, NULL);
  float l = 1e9f, b = 1e9f, r = -1e9f, t = -1e9f;
  int off = 0;
  for (int s = 0; s < ns; s++) {
    FS_POINTF* pts = malloc(sizeof(FS_POINTF) * c[s]);
    for (int k = 0; k < c[s]; k++) {
      pts[k].x = v[(off + k) * 2]; pts[k].y = v[(off + k) * 2 + 1];
      if (pts[k].x < l) l = pts[k].x;
      if (pts[k].x > r) r = pts[k].x;
      if (pts[k].y < b) b = pts[k].y;
      if (pts[k].y > t) t = pts[k].y;
    }
    if (c[s] > 1) FPDFAnnot_AddInkStroke(a, pts, c[s]);
    free(pts);
    off += c[s];
  }
  (*env)->ReleaseIntArrayElements(env, counts, c, JNI_ABORT);
  (*env)->ReleaseFloatArrayElements(env, points, v, JNI_ABORT);
  FS_RECTF br = fsrect(l - width, b - width, r + width, t + width);
  FPDFAnnot_SetRect(a, &br);
  FPDFAnnot_SetFlags(a, FPDF_ANNOT_FLAG_PRINT);
  FPDFPage_CloseAnnot(a);
  return JNI_TRUE;
}

JNIEXPORT jboolean JNICALL JNI_FN(addNote)(JNIEnv* env, jclass cls, jlong h, jint page, jdouble x, jdouble y, jstring text, jint argb) {
  FPDF_PAGE p = kept_page(DOC(h), page);
  if (!p) return JNI_FALSE;
  FPDF_ANNOTATION a = FPDFPage_CreateAnnot(p, FPDF_ANNOT_TEXT);
  if (!a) return JNI_FALSE;
  FS_RECTF r = fsrect(x, y - 20, x + 20, y);
  FPDFAnnot_SetRect(a, &r);
  FPDFAnnot_SetColor(a, FPDFANNOT_COLORTYPE_Color, (argb >> 16) & 0xFF, (argb >> 8) & 0xFF, argb & 0xFF, (argb >> 24) & 0xFF);
  set_string(env, a, "Contents", text);
  FPDFAnnot_SetFlags(a, FPDF_ANNOT_FLAG_PRINT);
  FPDFPage_CloseAnnot(a);
  return JNI_TRUE;
}

// Text stamp (see Swift addText): font = standard Helvetica when fontData is
// null, else an embedded TrueType font. The rect is set before appending,
// because PDFium builds the stamp appearance from it at append time.
JNIEXPORT jfloatArray JNICALL JNI_FN(addText)(JNIEnv* env, jclass cls, jlong h, jint page, jobjectArray lines,
                                              jdouble x, jdouble y, jdouble size, jint argb, jbyteArray fontData, jstring contents) {
  Doc* d = DOC(h);
  FPDF_PAGE p = kept_page(d, page);
  if (!p) return NULL;
  FPDF_FONT font;
  if (fontData) {
    jsize n = (*env)->GetArrayLength(env, fontData);
    jbyte* fb = (*env)->GetByteArrayElements(env, fontData, NULL);
    font = FPDFText_LoadFont(d->doc, (const uint8_t*)fb, (uint32_t)n, FPDF_FONT_TRUETYPE, 1);
    (*env)->ReleaseByteArrayElements(env, fontData, fb, JNI_ABORT);
  } else {
    font = FPDFText_LoadStandardFont(d->doc, "Helvetica");
  }
  if (!font) return NULL;
  FPDF_ANNOTATION a = FPDFPage_CreateAnnot(p, FPDF_ANNOT_STAMP);
  if (!a) { FPDFFont_Close(font); return NULL; }
  jsize nl = (*env)->GetArrayLength(env, lines);
  FPDF_PAGEOBJECT* objs = calloc(nl ? nl : 1, sizeof(FPDF_PAGEOBJECT));
  int no = 0;
  float L = 1e9f, B = 1e9f, R = -1e9f, T = -1e9f;
  for (jsize i = 0; i < nl; i++) {
    jstring line = (*env)->GetObjectArrayElement(env, lines, i);
    if ((*env)->GetStringLength(env, line) == 0) continue;
    FPDF_PAGEOBJECT o = FPDFPageObj_CreateTextObj(d->doc, font, (float)size);
    if (!o) continue;
    FPDF_WCHAR* w = jstring_to_wide(env, line);
    FPDFText_SetText(o, w);
    free(w);
    FPDFPageObj_SetFillColor(o, (argb >> 16) & 0xFF, (argb >> 8) & 0xFF, argb & 0xFF, (argb >> 24) & 0xFF);
    FPDFPageObj_Transform(o, 1, 0, 0, 1, x, y - i * size * 1.25);
    float l, b, r, t;
    if (FPDFPageObj_GetBounds(o, &l, &b, &r, &t)) {
      if (l < L) L = l;
      if (b < B) B = b;
      if (r > R) R = r;
      if (t > T) T = t;
    }
    objs[no++] = o;
  }
  if (no == 0) { L = x; B = y; R = x + 1; T = y + size; }
  FS_RECTF rect = fsrect(L - 1, B - 1, R + 1, T + 1);
  FPDFAnnot_SetRect(a, &rect);
  for (int i = 0; i < no; i++) if (!FPDFAnnot_AppendObject(a, objs[i])) FPDFPageObj_Destroy(objs[i]);
  free(objs);
  FPDFAnnot_SetFlags(a, FPDF_ANNOT_FLAG_PRINT);
  set_string(env, a, "Contents", contents);
  FPDFPage_CloseAnnot(a);
  FPDFFont_Close(font);
  jfloatArray r = (*env)->NewFloatArray(env, 4);
  float v[4] = {L, B, R, T};
  (*env)->SetFloatArrayRegion(env, r, 0, 4, v);
  return r;
}

// Image stamp from an Android ARGB_8888 bitmap (premultiplied RGBA in
// memory) -> PDFium BGRA with straight alpha.
JNIEXPORT jboolean JNICALL JNI_FN(addImage)(JNIEnv* env, jclass cls, jlong h, jint page, jobject bitmap,
                                            jdouble l, jdouble b, jdouble r, jdouble t) {
  Doc* d = DOC(h);
  FPDF_PAGE p = kept_page(d, page);
  AndroidBitmapInfo info;
  void* pixels;
  if (!p || AndroidBitmap_getInfo(env, bitmap, &info) < 0 || info.format != ANDROID_BITMAP_FORMAT_RGBA_8888) return JNI_FALSE;
  if (AndroidBitmap_lockPixels(env, bitmap, &pixels) < 0) return JNI_FALSE;
  uint8_t* bgra = malloc(info.width * info.height * 4);
  for (uint32_t y = 0; y < info.height; y++) {
    uint8_t* src = (uint8_t*)pixels + y * info.stride;
    uint8_t* dst = bgra + y * info.width * 4;
    for (uint32_t x = 0; x < info.width; x++) {
      uint8_t R = src[x * 4], G = src[x * 4 + 1], Bc = src[x * 4 + 2], A = src[x * 4 + 3];
      if (A > 0 && A < 255) { R = (uint8_t)((R * 255 + A / 2) / A); G = (uint8_t)((G * 255 + A / 2) / A); Bc = (uint8_t)((Bc * 255 + A / 2) / A); }
      dst[x * 4] = Bc; dst[x * 4 + 1] = G; dst[x * 4 + 2] = R; dst[x * 4 + 3] = A;
    }
  }
  AndroidBitmap_unlockPixels(env, bitmap);
  FPDF_ANNOTATION a = FPDFPage_CreateAnnot(p, FPDF_ANNOT_STAMP);
  FPDF_PAGEOBJECT o = FPDFPageObj_NewImageObj(d->doc);
  FPDF_BITMAP bmp = FPDFBitmap_CreateEx(info.width, info.height, FPDFBitmap_BGRA, bgra, info.width * 4);
  FPDF_PAGE pages[1] = {p};
  int ok = a && o && bmp && FPDFImageObj_SetBitmap(pages, 1, o, bmp);
  if (bmp) FPDFBitmap_Destroy(bmp);
  free(bgra);
  if (ok) {
    FPDFImageObj_SetMatrix(o, r - l, 0, 0, t - b, l, b);
    FS_RECTF rect = fsrect(l, b, r, t);
    FPDFAnnot_SetRect(a, &rect);
    ok = FPDFAnnot_AppendObject(a, o);
    FPDFAnnot_SetFlags(a, FPDF_ANNOT_FLAG_PRINT);
  }
  if (!ok && o) FPDFPageObj_Destroy(o);
  if (a) FPDFPage_CloseAnnot(a);
  return ok;
}

// ------------------------------------------------------------------ coordinates

JNIEXPORT jdoubleArray JNICALL JNI_FN(deviceToPage)(JNIEnv* env, jclass cls, jlong h, jint page, jint w, jint hh, jint dx, jint dy) {
  int tmp;
  Doc* d = DOC(h);
  FPDF_PAGE p = load_page(d, page, 0, &tmp);
  if (!p) return NULL;
  double x, y;
  FPDF_DeviceToPage(p, 0, 0, w, hh, 0, dx, dy, &x, &y);
  if (tmp) close_page_handle(d, p);
  jdoubleArray r = (*env)->NewDoubleArray(env, 2);
  double v[2] = {x, y};
  (*env)->SetDoubleArrayRegion(env, r, 0, 2, v);
  return r;
}

JNIEXPORT jintArray JNICALL JNI_FN(pageToDevice)(JNIEnv* env, jclass cls, jlong h, jint page, jint w, jint hh, jdouble x, jdouble y) {
  int tmp;
  Doc* d = DOC(h);
  FPDF_PAGE p = load_page(d, page, 0, &tmp);
  if (!p) return NULL;
  int dx, dy;
  FPDF_PageToDevice(p, 0, 0, w, hh, 0, x, y, &dx, &dy);
  if (tmp) close_page_handle(d, p);
  jintArray r = (*env)->NewIntArray(env, 2);
  jint v[2] = {dx, dy};
  (*env)->SetIntArrayRegion(env, r, 0, 2, v);
  return r;
}
