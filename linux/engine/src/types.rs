//! Public types. Same outcomes and names as macos/ReaderDeckEngine/Types.swift
//! and android/engine/Types.kt.

use std::fmt;

/// Result of `PdfEngine::open`. Mapped from FPDF_GetLastError().
#[derive(Debug, Clone, PartialEq, Eq)]
pub enum OpenResult {
    Ok,
    /// FPDF_ERR_PASSWORD and no password was given.
    PasswordRequired,
    /// FPDF_ERR_PASSWORD and a password was given.
    WrongPassword,
    /// FPDF_ERR_SECURITY (e.g. Adobe.APS / Adobe.PubSec). `filter` comes from
    /// the raw /Encrypt dictionary.
    UnsupportedSecurity { filter: Option<String> },
    /// FPDF_ERR_FORMAT: not a PDF, or damaged beyond PDFium's repair.
    Corrupt,
    /// FPDF_ERR_FILE / FPDF_ERR_UNKNOWN / anything else, with the raw code.
    Other { code: u64 },
}

impl OpenResult {
    pub fn label(&self) -> String {
        match self {
            Self::Ok => "ok".into(),
            Self::PasswordRequired => "passwordRequired".into(),
            Self::WrongPassword => "wrongPassword".into(),
            Self::UnsupportedSecurity { filter } => format!("unsupportedSecurity({})", filter.as_deref().unwrap_or("?")),
            Self::Corrupt => "corrupt".into(),
            Self::Other { code } => format!("other({code})"),
        }
    }
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum FormType {
    None,
    AcroForm,
    XfaFull,
    XfaForeground,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash)]
pub enum FieldType {
    Unknown,
    PushButton,
    CheckBox,
    RadioButton,
    ComboBox,
    ListBox,
    Text,
    Signature,
    /// XFA-only types reported by XFA builds.
    Xfa,
}

impl FieldType {
    pub(crate) fn from_pdfium(t: i32) -> Self {
        match t {
            1 => Self::PushButton,
            2 => Self::CheckBox,
            3 => Self::RadioButton,
            4 => Self::ComboBox,
            5 => Self::ListBox,
            6 => Self::Text,
            7 => Self::Signature,
            8..=15 => Self::Xfa,
            _ => Self::Unknown,
        }
    }
}

/// Rectangle in PDF page points (origin bottom-left, `top > bottom`).
#[derive(Debug, Clone, Copy, PartialEq, Default)]
pub struct PageRect {
    pub left: f64,
    pub bottom: f64,
    pub right: f64,
    pub top: f64,
}

impl PageRect {
    pub fn new(left: f64, bottom: f64, right: f64, top: f64) -> Self {
        Self { left: left.min(right), bottom: bottom.min(top), right: left.max(right), top: bottom.max(top) }
    }
    pub fn width(&self) -> f64 {
        self.right - self.left
    }
    pub fn height(&self) -> f64 {
        self.top - self.bottom
    }
    pub fn center(&self) -> Point {
        Point { x: (self.left + self.right) / 2.0, y: (self.bottom + self.top) / 2.0 }
    }
}

/// A point: page points (bottom-left origin) or device pixels (top-left),
/// depending on the call.
#[derive(Debug, Clone, Copy, PartialEq, Default)]
pub struct Point {
    pub x: f64,
    pub y: f64,
}

impl Point {
    pub fn new(x: f64, y: f64) -> Self {
        Self { x, y }
    }
}

/// Device rectangle in pixels, top-left origin.
#[derive(Debug, Clone, Copy, PartialEq, Default)]
pub struct DeviceRect {
    pub x: f64,
    pub y: f64,
    pub width: f64,
    pub height: f64,
}

/// One widget annotation of a form field (radio groups have several).
#[derive(Debug, Clone, PartialEq)]
pub struct FormField {
    pub name: String,
    pub field_type: FieldType,
    pub page: usize,
    pub bounds: PageRect,
    /// Field value (/V) as PDFium reports it.
    pub value: String,
    /// Checkbox / radio: whether this widget is on; None for other types.
    pub is_checked: Option<bool>,
    /// Checkbox / radio: this widget's export ("on") value.
    pub export_value: Option<String>,
    /// Combo / list box option labels.
    pub options: Vec<String>,
    pub is_read_only: bool,
}

#[derive(Debug, Clone, PartialEq)]
pub enum FieldValue {
    Text(String),
    Checked(bool),
    /// Radio export value, or combo/list option label.
    Select(String),
}

#[derive(Debug, Clone, PartialEq, Eq)]
pub enum SecurityFilter {
    None,
    Standard,
    AdobeAps,
    AdobePubSec,
    Other(String),
}

impl SecurityFilter {
    pub fn from_name(name: &str) -> Self {
        match name {
            "Standard" => Self::Standard,
            "Adobe.APS" => Self::AdobeAps,
            "Adobe.PubSec" => Self::AdobePubSec,
            n => Self::Other(n.to_string()),
        }
    }

    pub fn name(&self) -> &str {
        match self {
            Self::None => "none",
            Self::Standard => "Standard",
            Self::AdobeAps => "Adobe.APS",
            Self::AdobePubSec => "Adobe.PubSec",
            Self::Other(n) => n,
        }
    }
}

#[derive(Debug, Clone, PartialEq, Eq)]
pub struct SecurityInfo {
    pub filter: SecurityFilter,
    pub sub_filter: Option<String>,
    /// /V (algorithm) and /R (revision) from /Encrypt.
    pub v: Option<i64>,
    pub r: Option<i64>,
    /// Key length in bits (/Length, default 40 for V1).
    pub key_length_bits: Option<i64>,
    /// Crypt filter method from /CF (V2 = RC4, AESV2 = AES-128, AESV3 = AES-256).
    pub crypt_filter_method: Option<String>,
    /// /P from the raw dictionary.
    pub permissions: Option<i64>,
    /// Revision as reported by PDFium (FPDF_GetSecurityHandlerRevision), -1 if none.
    pub pdfium_revision: Option<i32>,
}

impl SecurityInfo {
    pub const NONE: SecurityInfo = SecurityInfo {
        filter: SecurityFilter::None,
        sub_filter: None,
        v: None,
        r: None,
        key_length_bits: None,
        crypt_filter_method: None,
        permissions: None,
        pdfium_revision: None,
    };

    pub fn cipher_description(&self) -> String {
        if self.filter == SecurityFilter::None {
            return "none".into();
        }
        match (self.v, self.crypt_filter_method.as_deref()) {
            (Some(1), _) => "RC4-40".into(),
            (Some(2 | 3), _) => format!("RC4-{}", self.key_length_bits.unwrap_or(40)),
            (Some(4), Some("AESV2")) => "AES-128".into(),
            (Some(4), Some("V2")) => "RC4-128".into(),
            (Some(5), _) => "AES-256".into(),
            (v, _) => format!("{} V{}", self.filter.name(), v.map_or("?".into(), |v| v.to_string())),
        }
    }
}

/// Rendered page or tile in PDFium's native layout: BGRA, 8 bits per channel,
/// row stride `stride`. Rendered onto opaque white, so alpha is 255 everywhere
/// and premultiplied == straight alpha (GDK MemoryFormat::B8g8r8a8Premultiplied).
#[derive(Clone)]
pub struct RenderedPage {
    pub width: usize,
    pub height: usize,
    pub stride: usize,
    pub bgra: Vec<u8>,
}

impl fmt::Debug for RenderedPage {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        write!(f, "RenderedPage({}x{})", self.width, self.height)
    }
}

#[derive(Debug, Clone, PartialEq)]
pub struct SearchHit {
    pub page: usize,
    pub char_index: usize,
    pub char_count: usize,
    pub rects: Vec<PageRect>,
    pub context: String,
}

#[derive(Debug, Clone, PartialEq)]
pub struct OutlineItem {
    pub title: String,
    pub page_index: Option<usize>,
    pub children: Vec<OutlineItem>,
}

#[derive(Debug, Clone, PartialEq)]
pub struct AnnotationInfo {
    pub index: usize,
    pub subtype: i32,
    pub rect: PageRect,
    pub contents: String,
}

impl AnnotationInfo {
    pub const SUBTYPE_TEXT: i32 = 1;
    pub const SUBTYPE_LINK: i32 = 2;
    pub const SUBTYPE_HIGHLIGHT: i32 = 9;
    pub const SUBTYPE_UNDERLINE: i32 = 10;
    pub const SUBTYPE_STRIKEOUT: i32 = 12;
    pub const SUBTYPE_STAMP: i32 = 13;
    pub const SUBTYPE_INK: i32 = 15;
    pub const SUBTYPE_POPUP: i32 = 16;
    pub const SUBTYPE_WIDGET: i32 = 20;

    pub fn is_markup(&self) -> bool {
        !matches!(self.subtype, Self::SUBTYPE_WIDGET | Self::SUBTYPE_LINK | Self::SUBTYPE_POPUP)
    }
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum MarkupKind {
    Highlight,
    Underline,
    StrikeOut,
}

impl MarkupKind {
    pub(crate) fn subtype(self) -> i32 {
        match self {
            Self::Highlight => 9,
            Self::Underline => 10,
            Self::StrikeOut => 12,
        }
    }
}

/// Keys PDFium's form layer understands (Windows virtual key codes).
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum FormKey {
    Backspace,
    Tab,
    Enter,
    Delete,
    Left,
    Right,
    Up,
    Down,
    Home,
    End,
}

impl FormKey {
    pub(crate) fn code(self) -> i32 {
        match self {
            Self::Backspace => 0x08,
            Self::Tab => 0x09,
            Self::Enter => 0x0D,
            Self::Delete => 0x2E,
            Self::Left => 0x25,
            Self::Up => 0x26,
            Self::Right => 0x27,
            Self::Down => 0x28,
            Self::Home => 0x24,
            Self::End => 0x23,
        }
    }
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum MouseKind {
    Move,
    Down,
    Up,
    DoubleClick,
}

/// 8-bit colour, straight alpha.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub struct Rgba {
    pub r: u8,
    pub g: u8,
    pub b: u8,
    pub a: u8,
}

impl Rgba {
    pub const BLACK: Rgba = Rgba::new(0, 0, 0, 255);
    pub const HIGHLIGHT: Rgba = Rgba::new(255, 220, 0, 255);
    pub const RED: Rgba = Rgba::new(220, 30, 30, 255);
    pub const INK: Rgba = Rgba::new(20, 60, 200, 255);

    pub const fn new(r: u8, g: u8, b: u8, a: u8) -> Self {
        Self { r, g, b, a }
    }
}

#[derive(Debug, Clone, PartialEq, Eq)]
pub enum EngineError {
    NotOpen,
    PageOutOfRange(usize),
    PageLoadFailed(usize),
    FieldNotFound(String),
    ValueNotSupported(String),
    RenderFailed,
    SaveFailed,
    Failed(String),
}

impl fmt::Display for EngineError {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        match self {
            Self::NotOpen => write!(f, "no document open"),
            Self::PageOutOfRange(p) => write!(f, "page {p} out of range"),
            Self::PageLoadFailed(p) => write!(f, "page {p} failed to load"),
            Self::FieldNotFound(n) => write!(f, "field not found: {n}"),
            Self::ValueNotSupported(n) => write!(f, "value not supported: {n}"),
            Self::RenderFailed => write!(f, "render failed"),
            Self::SaveFailed => write!(f, "save failed"),
            Self::Failed(m) => write!(f, "{m}"),
        }
    }
}

impl std::error::Error for EngineError {}

pub type Result<T> = std::result::Result<T, EngineError>;
