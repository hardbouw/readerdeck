//! One open PDFium document and every call on it. Port of the PDFium side of
//! android/engine/src/main/jni/pdfium_jni.c (itself a mirror of the Swift
//! engine), so the three platforms behave the same: same form setup (JS
//! platform present, FPDF_LoadXFA when the build has XFA), field values set
//! through PDFium's interactive form layer, saves via FPDF_SaveAsCopy.
//!
//! NOT thread-safe: a `Doc` lives and dies on the PDFium thread (worker.rs).

use std::ffi::{CString, c_char, c_int, c_ulong, c_void};
use std::ptr;

use crate::ffi::*;
use crate::types::*;

unsafe extern "C" {
    fn dlsym(handle: *mut c_void, symbol: *const c_char) -> *mut c_void;
}

/// RTLD_DEFAULT is NULL on glibc.
pub(crate) fn symbol(name: &str) -> *mut c_void {
    let c = CString::new(name).unwrap();
    unsafe { dlsym(ptr::null_mut(), c.as_ptr()) }
}

pub(crate) fn is_v8() -> bool {
    !symbol("FPDF_GetRecommendedV8Flags").is_null()
}

/// XFA builds (the V8 variant); the plain build exports a stub FPDF_LoadXFA,
/// so this keys on an XFA-only symbol.
pub(crate) fn is_xfa_build() -> bool {
    !symbol("FPDF_BStr_Init").is_null()
}

pub(crate) fn last_error() -> u64 {
    unsafe { FPDF_GetLastError() as u64 }
}

pub(crate) struct Doc {
    doc: FPDF_DOCUMENT,
    form: FPDF_FORMHANDLE,
    // Boxed so their addresses stay fixed while PDFium holds pointers to them.
    _info: Box<FPDF_FORMFILLINFO>,
    _js: Box<IPDF_JSPLATFORM>,
    /// Backing store for FPDF_LoadMemDocument64; must outlive `doc`.
    source: Box<[u8]>,
    pub password: Option<String>,
    /// Kept-loaded pages (form interaction needs them to stay alive).
    pages: Vec<FPDF_PAGE>,
    text: Vec<FPDF_TEXTPAGE>,
    /// Pages ever parsed (for save pruning).
    touched: Vec<bool>,
    pub xfa_loaded: bool,
    /// Field highlight as last set (reapplied when the engine reopens the document).
    pub highlight: Option<Rgba>,
}

/// A loaded page; closed on drop unless it is one of the kept pages.
struct PageRef<'a> {
    doc: &'a Doc,
    page: FPDF_PAGE,
    temporary: bool,
}

impl Drop for PageRef<'_> {
    fn drop(&mut self) {
        if self.temporary {
            self.doc.close_page_handle(self.page);
        }
    }
}

impl Doc {
    /// Opens `data`; on failure returns FPDF_GetLastError().
    pub fn open(data: Vec<u8>, password: Option<String>) -> std::result::Result<Doc, u64> {
        let source = data.into_boxed_slice();
        let pw = password.as_deref().map(|p| CString::new(p).unwrap_or_default());
        let doc = unsafe {
            FPDF_LoadMemDocument64(source.as_ptr() as *const c_void, source.len(), pw.as_ref().map_or(ptr::null(), |p| p.as_ptr()))
        };
        if doc.is_null() {
            return Err(last_error());
        }
        let mut js: Box<IPDF_JSPLATFORM> = Box::new(unsafe { std::mem::zeroed() });
        js.version = 3; // all callbacks NULL; a non-NULL platform enables JS
        let mut info: Box<FPDF_FORMFILLINFO> = Box::new(unsafe { std::mem::zeroed() });
        info.version = 2;
        info.m_pJsPlatform = &mut *js;
        let mut d = Doc {
            doc,
            form: ptr::null_mut(),
            _info: info,
            _js: js,
            source,
            password,
            pages: Vec::new(),
            text: Vec::new(),
            touched: Vec::new(),
            xfa_loaded: false,
            highlight: None,
        };
        d.ensure_capacity();
        d.setup_forms();
        Ok(d)
    }

    fn setup_forms(&mut self) {
        unsafe {
            self.form = FPDFDOC_InitFormFillEnvironment(self.doc, &mut *self._info);
            if self.form.is_null() {
                return;
            }
            if is_xfa_build() {
                let f = symbol("FPDF_LoadXFA");
                if !f.is_null() {
                    let load: unsafe extern "C" fn(FPDF_DOCUMENT) -> FPDF_BOOL = std::mem::transmute(f);
                    self.xfa_loaded = load(self.doc) != 0;
                }
            }
            FORM_DoDocumentJSAction(self.form);
            FORM_DoDocumentOpenAction(self.form);
        }
    }

    pub fn source(&self) -> &[u8] {
        &self.source
    }

    // ------------------------------------------------------------ pages

    fn ensure_capacity(&mut self) {
        let n = self.page_count();
        if n > self.pages.len() {
            self.pages.resize(n, ptr::null_mut());
            self.text.resize(n, ptr::null_mut());
            self.touched.resize(n, false);
        }
    }

    fn close_page_handle(&self, p: FPDF_PAGE) {
        unsafe {
            if !self.form.is_null() {
                FORM_DoPageAAction(p, self.form, FPDFPAGE_AACTION_CLOSE as c_int);
                FORM_OnBeforeClosePage(p, self.form);
            }
            FPDF_ClosePage(p);
        }
    }

    fn close_all_pages(&mut self) {
        for i in 0..self.pages.len() {
            if !self.text[i].is_null() {
                unsafe { FPDFText_ClosePage(self.text[i]) };
                self.text[i] = ptr::null_mut();
            }
            if !self.pages[i].is_null() {
                self.close_page_handle(self.pages[i]);
                self.pages[i] = ptr::null_mut();
            }
        }
    }

    fn load_page(&mut self, index: usize, keep: bool) -> Result<PageRef<'_>> {
        if index >= self.page_count() {
            return Err(EngineError::PageOutOfRange(index));
        }
        self.ensure_capacity();
        if !self.pages[index].is_null() {
            return Ok(PageRef { page: self.pages[index], temporary: false, doc: self });
        }
        let p = unsafe { FPDF_LoadPage(self.doc, index as c_int) };
        if p.is_null() {
            return Err(EngineError::PageLoadFailed(index));
        }
        self.touched[index] = true;
        unsafe {
            if !self.form.is_null() {
                FORM_OnAfterLoadPage(p, self.form);
                FORM_DoPageAAction(p, self.form, FPDFPAGE_AACTION_OPEN as c_int);
            }
        }
        if keep {
            self.pages[index] = p;
        }
        Ok(PageRef { page: p, temporary: !keep, doc: self })
    }

    fn kept_page(&mut self, index: usize) -> Result<FPDF_PAGE> {
        Ok(self.load_page(index, true)?.page)
    }

    fn text_page(&mut self, index: usize) -> Result<FPDF_TEXTPAGE> {
        let p = self.kept_page(index)?;
        if self.text[index].is_null() {
            self.text[index] = unsafe { FPDFText_LoadPage(p) };
        }
        if self.text[index].is_null() { Err(EngineError::PageLoadFailed(index)) } else { Ok(self.text[index]) }
    }

    pub fn touched_pages(&self) -> Vec<usize> {
        (0..self.touched.len()).filter(|&i| self.touched[i]).collect()
    }

    pub fn has_text_page(&self, i: usize) -> bool {
        i < self.text.len() && !self.text[i].is_null()
    }

    /// Parses page `i` the way the edited document did (for the pruning reference save).
    pub fn touch_page(&mut self, i: usize, with_text: bool) {
        let _ = if with_text { self.text_page(i).map(|_| ()) } else { self.kept_page(i).map(|_| ()) };
        let _ = self.render(i, 32, 32, 0, 0, 32, 32, false);
    }

    // ------------------------------------------------------------ info

    pub fn page_count(&self) -> usize {
        unsafe { FPDF_GetPageCount(self.doc).max(0) as usize }
    }

    /// Page size in points, rotation applied.
    pub fn page_size(&self, index: usize) -> Result<(f64, f64)> {
        let mut s = FS_SIZEF { width: 0.0, height: 0.0 };
        if index >= self.page_count() || unsafe { FPDF_GetPageSizeByIndexF(self.doc, index as c_int, &mut s) } == 0 {
            return Err(EngineError::PageOutOfRange(index));
        }
        Ok((s.width as f64, s.height as f64))
    }

    pub fn form_type(&self) -> FormType {
        match unsafe { FPDF_GetFormType(self.doc) } as u32 {
            FORMTYPE_ACRO_FORM => FormType::AcroForm,
            FORMTYPE_XFA_FULL => FormType::XfaFull,
            FORMTYPE_XFA_FOREGROUND => FormType::XfaForeground,
            _ => FormType::None,
        }
    }

    pub fn security_revision(&self) -> i32 {
        unsafe { FPDF_GetSecurityHandlerRevision(self.doc) }
    }

    pub fn signature_count(&self) -> i32 {
        unsafe { FPDF_GetSignatureCount(self.doc) }
    }

    pub fn meta_text(&self, key: &str) -> String {
        let k = CString::new(key).unwrap_or_default();
        read_wide(|b, n| unsafe { FPDF_GetMetaText(self.doc, k.as_ptr(), b as *mut c_void, n) })
    }

    // ------------------------------------------------------------ render

    /// True when the page has annotations other than widgets, links and popups.
    fn has_markup(p: FPDF_PAGE) -> bool {
        unsafe {
            for i in 0..FPDFPage_GetAnnotCount(p) {
                let a = FPDFPage_GetAnnot(p, i);
                if a.is_null() {
                    continue;
                }
                let t = FPDFAnnot_GetSubtype(a) as u32;
                FPDFPage_CloseAnnot(a);
                if t != FPDF_ANNOT_WIDGET && t != FPDF_ANNOT_LINK && t != FPDF_ANNOT_POPUP {
                    return true;
                }
            }
        }
        false
    }

    /// Renders the tile (tile_x, tile_y, width x height) of a page laid out at
    /// page_w x page_h pixels, as BGRA on white.
    #[allow(clippy::too_many_arguments)]
    pub fn render(
        &mut self,
        index: usize,
        page_w: i32,
        page_h: i32,
        tile_x: i32,
        tile_y: i32,
        width: usize,
        height: usize,
        printing: bool,
    ) -> Result<RenderedPage> {
        if width == 0 || height == 0 {
            return Err(EngineError::RenderFailed);
        }
        let form = self.form;
        let page = self.load_page(index, false)?;
        let p = page.page;
        let stride = width * 4;
        let mut pixels = vec![0u8; stride * height];
        unsafe {
            let bmp = FPDFBitmap_CreateEx(width as c_int, height as c_int, FPDFBitmap_BGRA as c_int, pixels.as_mut_ptr() as *mut c_void, stride as c_int);
            if bmp.is_null() {
                return Err(EngineError::RenderFailed);
            }
            FPDFBitmap_FillRect(bmp, 0, 0, width as c_int, height as c_int, 0xFFFF_FFFF);
            let base = if printing { FPDF_PRINTING as c_int } else { 0 };
            let annot = FPDF_ANNOT as c_int;
            if form.is_null() || !Self::has_markup(p) {
                FPDF_RenderPageBitmap(bmp, p, -tile_x, -tile_y, page_w, page_h, 0, base | annot);
                if !form.is_null() {
                    FPDF_FFLDraw(form, bmp, p, -tile_x, -tile_y, page_w, page_h, 0, base | annot);
                }
                FPDFBitmap_Destroy(bmp);
            } else {
                // FPDF_FFLDraw paints form fields AFTER all other annotations,
                // which would put signatures/markup underneath fields. Render
                // without and with annotations, draw the fields, then copy
                // every pixel the annotations changed back on top.
                FPDF_RenderPageBitmap(bmp, p, -tile_x, -tile_y, page_w, page_h, 0, base);
                let content = pixels.clone();
                let mut annots = vec![0xFFu8; stride * height];
                let b2 = FPDFBitmap_CreateEx(width as c_int, height as c_int, FPDFBitmap_BGRA as c_int, annots.as_mut_ptr() as *mut c_void, stride as c_int);
                FPDF_RenderPageBitmap(b2, p, -tile_x, -tile_y, page_w, page_h, 0, base | annot);
                FPDFBitmap_Destroy(b2);
                FPDF_FFLDraw(form, bmp, p, -tile_x, -tile_y, page_w, page_h, 0, base | annot);
                FPDFBitmap_Destroy(bmp);
                for ((dst, c), a) in pixels.as_chunks_mut::<4>().0.iter_mut().zip(content.as_chunks::<4>().0).zip(annots.as_chunks::<4>().0) {
                    if c != a {
                        *dst = *a;
                    }
                }
            }
        }
        Ok(RenderedPage { width, height, stride, bgra: pixels })
    }

    // ------------------------------------------------------------ forms

    pub fn list_fields(&mut self, index: usize) -> Result<Vec<FormField>> {
        let p = self.kept_page(index)?;
        let f = self.form;
        let mut out = Vec::new();
        if f.is_null() {
            return Ok(out);
        }
        unsafe {
            for i in 0..FPDFPage_GetAnnotCount(p) {
                let a = FPDFPage_GetAnnot(p, i);
                if a.is_null() {
                    continue;
                }
                if FPDFAnnot_GetSubtype(a) as u32 == FPDF_ANNOT_WIDGET {
                    let t = FPDFAnnot_GetFormFieldType(f, a);
                    let mut r = FS_RECTF { left: 0.0, top: 0.0, right: 0.0, bottom: 0.0 };
                    FPDFAnnot_GetRect(a, &mut r);
                    let button = t == FPDF_FORMFIELD_CHECKBOX as c_int || t == FPDF_FORMFIELD_RADIOBUTTON as c_int;
                    let options = if t == FPDF_FORMFIELD_COMBOBOX as c_int || t == FPDF_FORMFIELD_LISTBOX as c_int {
                        (0..FPDFAnnot_GetOptionCount(f, a)).map(|k| read_wide(|b, n| FPDFAnnot_GetOptionLabel(f, a, k, b, n))).collect()
                    } else {
                        Vec::new()
                    };
                    out.push(FormField {
                        name: read_wide(|b, n| FPDFAnnot_GetFormFieldName(f, a, b, n)),
                        field_type: FieldType::from_pdfium(t),
                        page: index,
                        bounds: PageRect::new(r.left as f64, r.bottom as f64, r.right as f64, r.top as f64),
                        value: read_wide(|b, n| FPDFAnnot_GetFormFieldValue(f, a, b, n)),
                        is_checked: button.then(|| FPDFAnnot_IsChecked(f, a) != 0),
                        export_value: if button {
                            Some(read_wide(|b, n| FPDFAnnot_GetFormFieldExportValue(f, a, b, n))).filter(|s| !s.is_empty())
                        } else {
                            None
                        },
                        options,
                        is_read_only: FPDFAnnot_GetFormFieldFlags(f, a) as u32 & FPDF_FORMFLAG_READONLY != 0,
                    });
                }
                FPDFPage_CloseAnnot(a);
            }
        }
        Ok(out)
    }

    fn click_annot(f: FPDF_FORMHANDLE, p: FPDF_PAGE, a: FPDF_ANNOTATION) {
        unsafe {
            let mut r = FS_RECTF { left: 0.0, top: 0.0, right: 0.0, bottom: 0.0 };
            FPDFAnnot_GetRect(a, &mut r);
            let (x, y) = (((r.left + r.right) / 2.0) as f64, ((r.top + r.bottom) / 2.0) as f64);
            FORM_OnMouseMove(f, p, 0, x, y);
            FORM_OnLButtonDown(f, p, 0, x, y);
            FORM_OnLButtonUp(f, p, 0, x, y);
            FORM_ForceToKillFocus(f);
        }
    }

    pub fn set_field_value(&mut self, name: &str, value: &FieldValue) -> Result<()> {
        let f = self.form;
        if f.is_null() {
            return Err(EngineError::FieldNotFound(name.into()));
        }
        // 0 ok, 1 not found, 2 not supported, 3 radio field seen but no widget with that export value yet
        let mut result = 1;
        for pi in 0..self.page_count() {
            if result != 1 && result != 3 {
                break;
            }
            let Ok(p) = self.kept_page(pi) else { continue };
            unsafe {
                for i in 0..FPDFPage_GetAnnotCount(p) {
                    if result != 1 && result != 3 {
                        break;
                    }
                    let a = FPDFPage_GetAnnot(p, i);
                    if a.is_null() {
                        continue;
                    }
                    if FPDFAnnot_GetSubtype(a) as u32 == FPDF_ANNOT_WIDGET && read_wide(|b, n| FPDFAnnot_GetFormFieldName(f, a, b, n)) == name {
                        let t = FPDFAnnot_GetFormFieldType(f, a) as u32;
                        result = match (value, t) {
                            (FieldValue::Text(s), FPDF_FORMFIELD_TEXTFIELD | FPDF_FORMFIELD_COMBOBOX) => {
                                if FORM_SetFocusedAnnot(f, a) != 0 {
                                    FORM_SelectAllText(f, p);
                                    let w = wide(s);
                                    FORM_ReplaceSelection(f, p, w.as_ptr());
                                    FORM_ForceToKillFocus(f);
                                    0
                                } else {
                                    result
                                }
                            }
                            (FieldValue::Checked(on), FPDF_FORMFIELD_CHECKBOX) => {
                                if (FPDFAnnot_IsChecked(f, a) != 0) != *on {
                                    Self::click_annot(f, p, a);
                                }
                                0
                            }
                            (FieldValue::Select(export), FPDF_FORMFIELD_RADIOBUTTON) => {
                                if read_wide(|b, n| FPDFAnnot_GetFormFieldExportValue(f, a, b, n)) == *export {
                                    if FPDFAnnot_IsChecked(f, a) == 0 {
                                        Self::click_annot(f, p, a);
                                    }
                                    0
                                } else {
                                    3
                                }
                            }
                            (FieldValue::Select(label), FPDF_FORMFIELD_COMBOBOX | FPDF_FORMFIELD_LISTBOX) => {
                                let idx = (0..FPDFAnnot_GetOptionCount(f, a))
                                    .find(|&k| read_wide(|b, n| FPDFAnnot_GetOptionLabel(f, a, k, b, n)) == *label);
                                match idx {
                                    Some(k) if FORM_SetFocusedAnnot(f, a) != 0 => {
                                        FORM_SetIndexSelected(f, p, k, 1);
                                        FORM_ForceToKillFocus(f);
                                        0
                                    }
                                    _ => 2,
                                }
                            }
                            _ => 2,
                        };
                    }
                    FPDFPage_CloseAnnot(a);
                }
            }
        }
        match result {
            0 => Ok(()),
            1 => Err(EngineError::FieldNotFound(name.into())),
            _ => Err(EngineError::ValueNotSupported(name.into())),
        }
    }

    pub fn field_at(&mut self, page: usize, x: f64, y: f64) -> Option<FieldType> {
        let p = self.kept_page(page).ok()?;
        if self.form.is_null() {
            return None;
        }
        let t = unsafe { FPDFPage_HasFormFieldAtPoint(self.form, p, x, y) };
        (t >= 0).then(|| FieldType::from_pdfium(t))
    }

    pub fn form_mouse(&mut self, page: usize, kind: MouseKind, x: f64, y: f64) -> bool {
        let Ok(p) = self.kept_page(page) else { return false };
        let f = self.form;
        if f.is_null() {
            return false;
        }
        unsafe {
            match kind {
                MouseKind::Move => FORM_OnMouseMove(f, p, 0, x, y) != 0,
                MouseKind::Down => FORM_OnLButtonDown(f, p, 0, x, y) != 0,
                MouseKind::Up => FORM_OnLButtonUp(f, p, 0, x, y) != 0,
                MouseKind::DoubleClick => FORM_OnLButtonDoubleClick(f, p, 0, x, y) != 0,
            }
        }
    }

    pub fn focused_page(&self) -> Option<usize> {
        if self.form.is_null() {
            return None;
        }
        let mut page: c_int = -1;
        let mut a: FPDF_ANNOTATION = ptr::null_mut();
        unsafe {
            if FORM_GetFocusedAnnot(self.form, &mut page, &mut a) == 0 || a.is_null() {
                return None;
            }
            FPDFPage_CloseAnnot(a);
        }
        usize::try_from(page).ok()
    }

    /// Backspace and Enter are characters for PDFium edit fields: they only
    /// work through FORM_OnChar; FORM_OnKeyDown ignores them.
    pub fn form_key(&mut self, page: usize, key: FormKey) -> bool {
        let Ok(p) = self.kept_page(page) else { return false };
        let f = self.form;
        if f.is_null() {
            return false;
        }
        let code = key.code();
        unsafe {
            let mut handled = FORM_OnKeyDown(f, p, code, 0) != 0;
            if !handled && matches!(key, FormKey::Backspace | FormKey::Enter) {
                handled = FORM_OnChar(f, p, code, 0) != 0;
            }
            FORM_OnKeyUp(f, p, code, 0);
            handled
        }
    }

    pub fn form_type_text(&mut self, page: usize, text: &str) -> bool {
        let Ok(p) = self.kept_page(page) else { return false };
        let f = self.form;
        if f.is_null() {
            return false;
        }
        let mut handled = false;
        for unit in text.encode_utf16() {
            handled |= unsafe { FORM_OnChar(f, p, unit as c_int, 0) } != 0;
        }
        handled
    }

    pub fn kill_focus(&self) {
        if !self.form.is_null() {
            unsafe { FORM_ForceToKillFocus(self.form) };
        }
    }

    /// Acrobat-style tint on fillable fields (alpha 0 = off). Off by default
    /// so renders match other engines; the viewer app turns it on.
    pub fn set_field_highlight(&mut self, color: Option<Rgba>) {
        self.highlight = color;
        if self.form.is_null() {
            return;
        }
        let (rgb, alpha) = match color {
            Some(c) => (((c.r as c_ulong) << 16) | ((c.g as c_ulong) << 8) | c.b as c_ulong, c.a),
            None => (0, 0),
        };
        unsafe {
            FPDF_SetFormFieldHighlightColor(self.form, 0, rgb);
            FPDF_SetFormFieldHighlightAlpha(self.form, alpha);
        }
    }

    // ------------------------------------------------------------ save

    pub fn save_raw(&self, incremental: bool) -> Result<Vec<u8>> {
        self.kill_focus();
        save_document(self.doc, if incremental { FPDF_INCREMENTAL } else { FPDF_NO_INCREMENTAL })
    }

    // ------------------------------------------------------------ text & search

    pub fn text(&mut self, page: usize, start: usize, count: Option<usize>) -> String {
        let Ok(t) = self.text_page(page) else { return String::new() };
        let total = unsafe { FPDFText_CountChars(t) }.max(0) as usize;
        if start >= total {
            return String::new();
        }
        let count = count.map_or(total - start, |c| c.min(total - start));
        if count == 0 {
            return String::new();
        }
        let mut buf = vec![0u16; count + 1];
        let n = unsafe { FPDFText_GetText(t, start as c_int, count as c_int, buf.as_mut_ptr()) };
        String::from_utf16_lossy(&buf[..(n.max(1) - 1) as usize])
    }

    pub fn char_index_at(&mut self, page: usize, x: f64, y: f64, tolerance: f64) -> Option<usize> {
        let t = self.text_page(page).ok()?;
        usize::try_from(unsafe { FPDFText_GetCharIndexAtPos(t, x, y, tolerance, tolerance) }).ok()
    }

    pub fn text_rects(&mut self, page: usize, start: usize, count: usize) -> Vec<PageRect> {
        let Ok(t) = self.text_page(page) else { return Vec::new() };
        let n = unsafe { FPDFText_CountRects(t, start as c_int, count as c_int) }.max(0);
        (0..n)
            .filter_map(|i| {
                let (mut l, mut top, mut r, mut b) = (0.0, 0.0, 0.0, 0.0);
                (unsafe { FPDFText_GetRect(t, i, &mut l, &mut top, &mut r, &mut b) } != 0).then(|| PageRect::new(l, b, r, top))
            })
            .collect()
    }

    /// (start, count) pairs on one page.
    pub fn search_page(&mut self, page: usize, query: &str, match_case: bool, whole_word: bool) -> Vec<(usize, usize)> {
        let Ok(t) = self.text_page(page) else { return Vec::new() };
        let q = wide(query);
        let flags = (if match_case { FPDF_MATCHCASE } else { 0 }) | (if whole_word { FPDF_MATCHWHOLEWORD } else { 0 });
        let mut res = Vec::new();
        unsafe {
            let s = FPDFText_FindStart(t, q.as_ptr(), flags as c_ulong, 0);
            if s.is_null() {
                return res;
            }
            while FPDFText_FindNext(s) != 0 && res.len() < 10_000 {
                res.push((FPDFText_GetSchResultIndex(s).max(0) as usize, FPDFText_GetSchCount(s).max(0) as usize));
            }
            FPDFText_FindClose(s);
        }
        res
    }

    // ------------------------------------------------------------ outline

    pub fn outline(&self) -> Vec<OutlineItem> {
        let mut budget = 10_000;
        self.outline_walk(ptr::null_mut(), 0, &mut budget)
    }

    fn outline_walk(&self, parent: FPDF_BOOKMARK, depth: usize, budget: &mut i32) -> Vec<OutlineItem> {
        let mut items = Vec::new();
        if depth > 32 {
            return items;
        }
        unsafe {
            let mut bm = FPDFBookmark_GetFirstChild(self.doc, parent);
            while !bm.is_null() && *budget > 0 {
                *budget -= 1;
                let mut dest = FPDFBookmark_GetDest(self.doc, bm);
                if dest.is_null() {
                    let act = FPDFBookmark_GetAction(bm);
                    if !act.is_null() {
                        dest = FPDFAction_GetDest(self.doc, act);
                    }
                }
                let page = if dest.is_null() { -1 } else { FPDFDest_GetDestPageIndex(self.doc, dest) };
                items.push(OutlineItem {
                    title: read_wide(|b, n| FPDFBookmark_GetTitle(bm, b as *mut c_void, n)),
                    page_index: usize::try_from(page).ok(),
                    children: self.outline_walk(bm, depth + 1, budget),
                });
                bm = FPDFBookmark_GetNextSibling(self.doc, bm);
            }
        }
        items
    }

    // ------------------------------------------------------------ page tools

    pub fn rotation(&mut self, page: usize) -> Result<i32> {
        let p = self.kept_page(page)?;
        Ok(unsafe { FPDFPage_GetRotation(p) } * 90)
    }

    pub fn rotate(&mut self, page: usize, quarter_turns: i32) -> Result<()> {
        let p = self.kept_page(page)?;
        unsafe { FPDFPage_SetRotation(p, ((FPDFPage_GetRotation(p) + quarter_turns) % 4 + 4) % 4) };
        Ok(())
    }

    fn reset_pages(&mut self) {
        self.close_all_pages();
        self.touched.iter_mut().for_each(|t| *t = false);
    }

    pub fn delete_page(&mut self, page: usize) -> Result<()> {
        let n = self.page_count();
        if n <= 1 || page >= n {
            return Err(EngineError::Failed(format!("cannot delete page {page}")));
        }
        self.reset_pages();
        unsafe { FPDFPage_Delete(self.doc, page as c_int) };
        Ok(())
    }

    pub fn move_pages(&mut self, pages: &[usize], to: usize) -> Result<()> {
        self.reset_pages();
        let idx: Vec<c_int> = pages.iter().map(|&p| p as c_int).collect();
        if unsafe { FPDF_MovePages(self.doc, idx.as_ptr(), idx.len() as c_ulong, to as c_int) } == 0 {
            return Err(EngineError::Failed("move failed".into()));
        }
        Ok(())
    }

    pub fn insert_blank_page(&mut self, at: usize, width: f64, height: f64) {
        self.close_all_pages();
        unsafe {
            let p = FPDFPage_New(self.doc, at as c_int, width, height);
            if !p.is_null() {
                FPDF_ClosePage(p);
            }
        }
        self.ensure_capacity();
    }

    pub fn import_pages(&mut self, src: &Doc, pages: &[usize], at: usize) -> Result<()> {
        self.close_all_pages();
        let idx: Vec<c_int> = pages.iter().map(|&p| p as c_int).collect();
        let ok = unsafe { FPDF_ImportPagesByIndex(self.doc, src.doc, idx.as_ptr(), idx.len() as c_ulong, at as c_int) } != 0;
        self.ensure_capacity();
        if ok { Ok(()) } else { Err(EngineError::Failed("import failed".into())) }
    }

    pub fn extract_pages(&self, pages: &[usize]) -> Result<Vec<u8>> {
        self.kill_focus();
        let idx: Vec<c_int> = pages.iter().map(|&p| p as c_int).collect();
        unsafe {
            let nd = FPDF_CreateNewDocument();
            let ok = FPDF_ImportPagesByIndex(nd, self.doc, idx.as_ptr(), idx.len() as c_ulong, 0) != 0;
            let r = if ok { save_document(nd, FPDF_NO_INCREMENTAL) } else { Err(EngineError::Failed("extract failed".into())) };
            FPDF_CloseDocument(nd);
            r
        }
    }

    // ------------------------------------------------------------ annotations

    pub fn annotations(&mut self, page: usize) -> Result<Vec<AnnotationInfo>> {
        let p = self.kept_page(page)?;
        let mut out = Vec::new();
        unsafe {
            for i in 0..FPDFPage_GetAnnotCount(p) {
                let a = FPDFPage_GetAnnot(p, i);
                if a.is_null() {
                    continue;
                }
                let mut r = FS_RECTF { left: 0.0, top: 0.0, right: 0.0, bottom: 0.0 };
                FPDFAnnot_GetRect(a, &mut r);
                let key = c"Contents";
                out.push(AnnotationInfo {
                    index: i as usize,
                    subtype: FPDFAnnot_GetSubtype(a),
                    rect: PageRect::new(r.left as f64, r.bottom as f64, r.right as f64, r.top as f64),
                    contents: read_wide(|b, n| FPDFAnnot_GetStringValue(a, key.as_ptr(), b, n)),
                });
                FPDFPage_CloseAnnot(a);
            }
        }
        Ok(out)
    }

    pub fn remove_annotation(&mut self, page: usize, index: usize) -> Result<()> {
        let p = self.kept_page(page)?;
        if unsafe { FPDFPage_RemoveAnnot(p, index as c_int) } == 0 {
            return Err(EngineError::Failed("remove failed".into()));
        }
        Ok(())
    }

    pub fn add_markup(&mut self, page: usize, kind: MarkupKind, rects: &[PageRect], color: Rgba) -> Result<()> {
        let p = self.kept_page(page)?;
        if rects.is_empty() {
            return Err(EngineError::Failed("markup needs rects".into()));
        }
        unsafe {
            let a = FPDFPage_CreateAnnot(p, kind.subtype());
            if a.is_null() {
                return Err(EngineError::Failed("markup failed".into()));
            }
            set_color(a, color);
            let mut bounds = rects[0];
            for q in rects {
                let qp = FS_QUADPOINTSF {
                    x1: q.left as f32,
                    y1: q.top as f32,
                    x2: q.right as f32,
                    y2: q.top as f32,
                    x3: q.left as f32,
                    y3: q.bottom as f32,
                    x4: q.right as f32,
                    y4: q.bottom as f32,
                };
                FPDFAnnot_AppendAttachmentPoints(a, &qp);
                bounds = PageRect::new(bounds.left.min(q.left), bounds.bottom.min(q.bottom), bounds.right.max(q.right), bounds.top.max(q.top));
            }
            let br = fs_rect(bounds);
            FPDFAnnot_SetRect(a, &br);
            FPDFAnnot_SetFlags(a, FPDF_ANNOT_FLAG_PRINT as c_int);
            FPDFPage_CloseAnnot(a);
        }
        Ok(())
    }

    pub fn add_ink(&mut self, page: usize, strokes: &[Vec<Point>], color: Rgba, width: f32) -> Result<()> {
        let p = self.kept_page(page)?;
        let strokes: Vec<&Vec<Point>> = strokes.iter().filter(|s| s.len() > 1).collect();
        if strokes.is_empty() {
            return Ok(());
        }
        unsafe {
            let a = FPDFPage_CreateAnnot(p, FPDF_ANNOT_INK as c_int);
            if a.is_null() {
                return Err(EngineError::Failed("ink failed".into()));
            }
            set_color(a, color);
            FPDFAnnot_SetBorder(a, 0.0, 0.0, width);
            let (mut l, mut b, mut r, mut t) = (f64::MAX, f64::MAX, f64::MIN, f64::MIN);
            for s in strokes {
                let pts: Vec<FS_POINTF> = s.iter().map(|q| FS_POINTF { x: q.x as f32, y: q.y as f32 }).collect();
                for q in s {
                    l = l.min(q.x);
                    r = r.max(q.x);
                    b = b.min(q.y);
                    t = t.max(q.y);
                }
                FPDFAnnot_AddInkStroke(a, pts.as_ptr(), pts.len());
            }
            let w = width as f64;
            let br = fs_rect(PageRect::new(l - w, b - w, r + w, t + w));
            FPDFAnnot_SetRect(a, &br);
            FPDFAnnot_SetFlags(a, FPDF_ANNOT_FLAG_PRINT as c_int);
            FPDFPage_CloseAnnot(a);
        }
        Ok(())
    }

    pub fn add_note(&mut self, page: usize, at: Point, text: &str, color: Rgba) -> Result<()> {
        let p = self.kept_page(page)?;
        unsafe {
            let a = FPDFPage_CreateAnnot(p, FPDF_ANNOT_TEXT as c_int);
            if a.is_null() {
                return Err(EngineError::Failed("note failed".into()));
            }
            let r = fs_rect(PageRect::new(at.x, at.y - 20.0, at.x + 20.0, at.y));
            FPDFAnnot_SetRect(a, &r);
            set_color(a, color);
            set_string(a, c"Contents", text);
            FPDFAnnot_SetFlags(a, FPDF_ANNOT_FLAG_PRINT as c_int);
            FPDFPage_CloseAnnot(a);
        }
        Ok(())
    }

    /// Text stamp (filling form-less PDFs). `origin` = first baseline. Font:
    /// standard Helvetica for Latin-1, else an embedded TrueType font with
    /// wider coverage. The rect is set before appending, because PDFium
    /// builds the stamp appearance from it at append time.
    pub fn add_text(&mut self, page: usize, text: &str, origin: Point, font_size: f64, color: Rgba) -> Result<PageRect> {
        let p = self.kept_page(page)?;
        let font_data = font_for(text);
        unsafe {
            let font = match &font_data {
                Some(data) => FPDFText_LoadFont(self.doc, data.as_ptr(), data.len() as u32, FPDF_FONT_TRUETYPE as c_int, 1),
                None => FPDFText_LoadStandardFont(self.doc, c"Helvetica".as_ptr()),
            };
            if font.is_null() {
                return Err(EngineError::ValueNotSupported("font".into()));
            }
            let a = FPDFPage_CreateAnnot(p, FPDF_ANNOT_STAMP as c_int);
            if a.is_null() {
                FPDFFont_Close(font);
                return Err(EngineError::Failed("text failed".into()));
            }
            let mut objs = Vec::new();
            let (mut l, mut b, mut r, mut t) = (f32::MAX, f32::MAX, f32::MIN, f32::MIN);
            for (i, line) in text.lines().enumerate() {
                if line.is_empty() {
                    continue;
                }
                let o = FPDFPageObj_CreateTextObj(self.doc, font, font_size as f32);
                if o.is_null() {
                    continue;
                }
                let w = wide(line);
                FPDFText_SetText(o, w.as_ptr());
                FPDFPageObj_SetFillColor(o, color.r.into(), color.g.into(), color.b.into(), color.a.into());
                FPDFPageObj_Transform(o, 1.0, 0.0, 0.0, 1.0, origin.x, origin.y - i as f64 * font_size * 1.25);
                let (mut ol, mut ob, mut or, mut ot) = (0f32, 0f32, 0f32, 0f32);
                if FPDFPageObj_GetBounds(o, &mut ol, &mut ob, &mut or, &mut ot) != 0 {
                    l = l.min(ol);
                    b = b.min(ob);
                    r = r.max(or);
                    t = t.max(ot);
                }
                objs.push(o);
            }
            let bounds = if objs.is_empty() {
                PageRect::new(origin.x, origin.y, origin.x + 1.0, origin.y + font_size)
            } else {
                PageRect::new(l as f64, b as f64, r as f64, t as f64)
            };
            let rect = fs_rect(PageRect::new(bounds.left - 1.0, bounds.bottom - 1.0, bounds.right + 1.0, bounds.top + 1.0));
            FPDFAnnot_SetRect(a, &rect);
            for o in objs {
                if FPDFAnnot_AppendObject(a, o) == 0 {
                    FPDFPageObj_Destroy(o);
                }
            }
            FPDFAnnot_SetFlags(a, FPDF_ANNOT_FLAG_PRINT as c_int);
            set_string(a, c"Contents", text);
            FPDFPage_CloseAnnot(a);
            FPDFFont_Close(font);
            Ok(bounds)
        }
    }

    /// Image stamp (saved signatures). `bgra` is straight (not premultiplied)
    /// alpha, `width * 4` bytes per row; `rect` in page points.
    pub fn add_image(&mut self, page: usize, bgra: &[u8], width: usize, height: usize, rect: PageRect) -> Result<()> {
        if width == 0 || height == 0 || bgra.len() < width * height * 4 {
            return Err(EngineError::ValueNotSupported("image".into()));
        }
        let p = self.kept_page(page)?;
        let mut pixels = bgra[..width * height * 4].to_vec();
        unsafe {
            let a = FPDFPage_CreateAnnot(p, FPDF_ANNOT_STAMP as c_int);
            let o = FPDFPageObj_NewImageObj(self.doc);
            let bmp = FPDFBitmap_CreateEx(width as c_int, height as c_int, FPDFBitmap_BGRA as c_int, pixels.as_mut_ptr() as *mut c_void, (width * 4) as c_int);
            let mut pages = [p];
            let mut ok = !a.is_null() && !o.is_null() && !bmp.is_null() && FPDFImageObj_SetBitmap(pages.as_mut_ptr(), 1, o, bmp) != 0;
            if !bmp.is_null() {
                FPDFBitmap_Destroy(bmp);
            }
            if ok {
                FPDFImageObj_SetMatrix(o, rect.width(), 0.0, 0.0, rect.height(), rect.left, rect.bottom);
                let r = fs_rect(rect);
                FPDFAnnot_SetRect(a, &r);
                ok = FPDFAnnot_AppendObject(a, o) != 0;
                FPDFAnnot_SetFlags(a, FPDF_ANNOT_FLAG_PRINT as c_int);
            }
            if !ok && !o.is_null() {
                FPDFPageObj_Destroy(o);
            }
            if !a.is_null() {
                FPDFPage_CloseAnnot(a);
            }
            if ok { Ok(()) } else { Err(EngineError::Failed("image failed".into())) }
        }
    }

    // ------------------------------------------------------------ coordinates

    /// Device pixel (top-left origin of a page laid out at w x h) -> page points.
    pub fn device_to_page(&mut self, page: usize, w: i32, h: i32, dx: i32, dy: i32) -> Option<Point> {
        let p = self.load_page(page, false).ok()?;
        let (mut x, mut y) = (0.0, 0.0);
        unsafe { FPDF_DeviceToPage(p.page, 0, 0, w, h, 0, dx, dy, &mut x, &mut y) };
        Some(Point { x, y })
    }

    pub fn page_to_device(&mut self, page: usize, w: i32, h: i32, x: f64, y: f64) -> Option<(i32, i32)> {
        let p = self.load_page(page, false).ok()?;
        let (mut dx, mut dy) = (0, 0);
        unsafe { FPDF_PageToDevice(p.page, 0, 0, w, h, 0, x, y, &mut dx, &mut dy) };
        Some((dx, dy))
    }
}

impl Drop for Doc {
    fn drop(&mut self) {
        self.close_all_pages();
        unsafe {
            if !self.form.is_null() {
                FORM_DoDocumentAAction(self.form, FPDFDOC_AACTION_WC as c_int);
                FPDFDOC_ExitFormFillEnvironment(self.form);
            }
            FPDF_CloseDocument(self.doc);
        }
    }
}

// ---------------------------------------------------------------- helpers

/// NUL-terminated UTF-16 for FPDF_WIDESTRING arguments.
pub(crate) fn wide(s: &str) -> Vec<u16> {
    s.encode_utf16().chain(std::iter::once(0)).collect()
}

/// Reads a UTF-16LE string from a PDFium "fill buffer" call (size in bytes,
/// terminating NUL included).
fn read_wide(call: impl Fn(*mut FPDF_WCHAR, c_ulong) -> c_ulong) -> String {
    let n = call(ptr::null_mut(), 0) as usize;
    if n < 2 {
        return String::new();
    }
    let mut buf = vec![0u16; n / 2];
    call(buf.as_mut_ptr(), (buf.len() * 2) as c_ulong);
    let end = buf.iter().position(|&c| c == 0).unwrap_or(buf.len());
    String::from_utf16_lossy(&buf[..end])
}

fn fs_rect(r: PageRect) -> FS_RECTF {
    FS_RECTF { left: r.left as f32, top: r.top as f32, right: r.right as f32, bottom: r.bottom as f32 }
}

unsafe fn set_color(a: FPDF_ANNOTATION, c: Rgba) {
    unsafe { FPDFAnnot_SetColor(a, FPDFANNOT_COLORTYPE_Color, c.r.into(), c.g.into(), c.b.into(), c.a.into()) };
}

unsafe fn set_string(a: FPDF_ANNOTATION, key: &std::ffi::CStr, value: &str) {
    let w = wide(value);
    unsafe { FPDFAnnot_SetStringValue(a, key.as_ptr(), w.as_ptr()) };
}

#[repr(C)]
struct Sink {
    fw: FPDF_FILEWRITE, // must be the first member
    data: Vec<u8>,
}

unsafe extern "C" fn sink_write(this: *mut FPDF_FILEWRITE, data: *const c_void, size: c_ulong) -> c_int {
    unsafe {
        let sink = &mut *(this as *mut Sink);
        sink.data.extend_from_slice(std::slice::from_raw_parts(data as *const u8, size as usize));
    }
    1
}

fn save_document(doc: FPDF_DOCUMENT, flags: u32) -> Result<Vec<u8>> {
    let mut sink = Sink { fw: FPDF_FILEWRITE { version: 1, WriteBlock: Some(sink_write) }, data: Vec::new() };
    if unsafe { FPDF_SaveAsCopy(doc, &mut sink.fw, flags as FPDF_DWORD) } == 0 {
        return Err(EngineError::SaveFailed);
    }
    Ok(sink.data)
}

/// TrueType fonts for non-Latin-1 text stamps (Fedora paths; other distros
/// fall back to Helvetica, which shows only Latin-1). PDFium embeds the
/// whole file, so prefer the small Latin/Cyrillic/Greek font when it suffices.
pub const UNICODE_FONTS: &[&str] = &[
    "/usr/share/fonts/dejavu-sans-fonts/DejaVuSans.ttf",
    "/usr/share/fonts/truetype/dejavu/DejaVuSans.ttf",
    "/usr/share/fonts/google-droid-sans-fonts/DroidSans.ttf",
];
pub const CJK_FONTS: &[&str] = &[
    "/usr/share/fonts/google-droid-sans-fonts/DroidSansFallbackFull.ttf",
    "/usr/share/fonts/truetype/droid/DroidSansFallbackFull.ttf",
];

fn font_for(text: &str) -> Option<Vec<u8>> {
    if text.chars().all(|c| (c as u32) < 0x100) {
        return None;
    }
    let cjk = text.chars().any(|c| (c as u32) >= 0x2E80);
    let list: Vec<&str> = if cjk { CJK_FONTS.iter().chain(UNICODE_FONTS).copied().collect() } else { UNICODE_FONTS.to_vec() };
    list.iter().find_map(|p| std::fs::read(p).ok())
}
