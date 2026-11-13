//! ReaderDeck engine for Linux: PDFium behind one thread, same API and
//! behaviour as macos/ReaderDeckEngine and android/engine.

mod doc;
mod engine;
pub mod encrypt_dictionary;
mod ffi;
pub mod incremental_pruner;
mod types;
mod worker;

pub use doc::{CJK_FONTS, UNICODE_FONTS};
pub use engine::{PdfEngine, PdfiumVariant};
pub use types::*;
pub use worker::Reply;

/// The variant this crate was linked against (PDFIUM_VARIANT at build time).
pub const BUILD_VARIANT: &str = env!("READERDECK_PDFIUM_VARIANT");
