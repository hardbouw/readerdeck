//! Port of macos/ReaderDeckEngine/Tests (EngineTests.swift + Phase1Tests.swift).
//! Needs the generated corpus (tools/make_corpus.sh); tests skip without it.
//! Run per variant: `cargo test` and `PDFIUM_VARIANT=v8 cargo test --target-dir target-v8`.

use std::path::PathBuf;
use std::process::Command;

use readerdeck_engine::*;

const USER_PW: &str = "user-pw-123";

fn corpus(name: &str) -> PathBuf {
    PathBuf::from(env!("CARGO_MANIFEST_DIR")).join("../../testpdfs/generated").join(name)
}

/// Skips the test (returns) when the corpus is missing.
macro_rules! need_corpus {
    () => {
        if !corpus("plain_v1.7.pdf").exists() {
            eprintln!("corpus missing: run tools/make_corpus.sh");
            return;
        }
    };
}

fn open(name: &str) -> PdfEngine {
    open_pw(name, None)
}

fn open_pw(name: &str, password: Option<&str>) -> PdfEngine {
    let e = PdfEngine::new();
    assert_eq!(e.open_file(&corpus(name), password).wait(), OpenResult::Ok, "{name}");
    e
}

fn reopen(data: Vec<u8>) -> PdfEngine {
    let e = PdfEngine::new();
    assert_eq!(e.open(data, None).wait(), OpenResult::Ok);
    e
}

fn v8() -> bool {
    PdfiumVariant::current() == PdfiumVariant::V8
}

fn field(fields: &[FormField], name: &str) -> FormField {
    fields.iter().find(|f| f.name == name).unwrap_or_else(|| panic!("no field {name}")).clone()
}

fn mean_diff(a: &RenderedPage, b: &RenderedPage) -> f64 {
    if a.bgra.len() != b.bgra.len() {
        return 255.0;
    }
    let sum: u64 = a.bgra.iter().zip(&b.bgra).map(|(x, y)| (*x as i64 - *y as i64).unsigned_abs()).sum();
    sum as f64 / a.bgra.len() as f64
}

// ---------------------------------------------------------------- corpus

/// Fails clearly when a generated test file was saved over (e.g. by opening
/// it in the app and saving), instead of confusing form/value failures.
#[test]
fn generated_files_match_manifest() {
    need_corpus!();
    let Ok(text) = std::fs::read_to_string(corpus("MANIFEST.sha256")) else { return };
    let mut modified = Vec::new();
    for line in text.lines() {
        let Some((sum, name)) = line.split_once(' ') else { continue };
        let name = name.trim();
        if !corpus(name).exists() {
            continue;
        }
        let out = Command::new("sha256sum").arg(corpus(name)).output().expect("sha256sum");
        let got = String::from_utf8_lossy(&out.stdout);
        if got.split_whitespace().next() != Some(sum) {
            modified.push(name.to_string());
        }
    }
    assert!(modified.is_empty(), "corpus files were modified after generation: {modified:?}. Delete them and run tools/make_corpus.sh");
}

// ---------------------------------------------------------------- open

#[test]
fn open_results() {
    need_corpus!();
    let cases: &[(&str, Option<&str>, OpenResult)] = &[
        ("plain_v1.3.pdf", None, OpenResult::Ok),
        ("plain_v2.0.pdf", None, OpenResult::Ok),
        ("enc_rc4_40.pdf", None, OpenResult::PasswordRequired),
        ("enc_rc4_40.pdf", Some("nope"), OpenResult::WrongPassword),
        ("enc_rc4_40.pdf", Some(USER_PW), OpenResult::Ok),
        ("enc_aes_256_r5.pdf", Some(USER_PW), OpenResult::Ok),
        ("enc_aes_256_r6.pdf", None, OpenResult::PasswordRequired),
        ("enc_aes_256_r6.pdf", Some("owner-pw-456"), OpenResult::Ok),
        ("enc_owner_only.pdf", None, OpenResult::Ok),
        ("enc_pubsec.pdf", None, OpenResult::UnsupportedSecurity { filter: Some("Adobe.PubSec".into()) }),
        ("synthetic_adobe_aps.pdf", Some(USER_PW), OpenResult::UnsupportedSecurity { filter: Some("Adobe.APS".into()) }),
        ("truncated.pdf", None, OpenResult::Corrupt),
        ("garbage.pdf", None, OpenResult::Corrupt),
    ];
    for (file, pw, expected) in cases {
        let e = PdfEngine::new();
        assert_eq!(&e.open_file(&corpus(file), *pw).wait(), expected, "{file} {pw:?}");
    }
}

#[test]
fn missing_file_is_other() {
    let e = PdfEngine::new();
    assert_eq!(e.open_file(&corpus("does-not-exist.pdf"), None).wait(), OpenResult::Other { code: 2 });
}

#[test]
fn security_info_for_open_document() {
    need_corpus!();
    let e = open_pw("enc_aes_256_r6.pdf", Some(USER_PW));
    let s = e.security_info().wait();
    assert_eq!(s.filter, SecurityFilter::Standard);
    assert_eq!(s.r, Some(6));
    assert_eq!(s.pdfium_revision, Some(6));
    assert_eq!(s.cipher_description(), "AES-256");
}

#[test]
fn form_types() {
    need_corpus!();
    for (file, expected) in [
        ("form_all_types.pdf", FormType::AcroForm),
        ("formless.pdf", FormType::None),
        ("xfa_full_synthetic.pdf", FormType::XfaFull),
        ("xfa_foreground_synthetic.pdf", FormType::XfaForeground),
    ] {
        let e = PdfEngine::new();
        let _ = e.open_file(&corpus(file), None).wait();
        assert_eq!(e.form_type().wait(), expected, "{file}");
    }
}

// ---------------------------------------------------------------- render

#[test]
fn render_size_and_scale() {
    need_corpus!();
    let e = open("plain_v1.7.pdf");
    assert_eq!(e.page_count().wait(), 5);
    let (w, _) = e.page_size(0).wait().unwrap();
    assert!((w - 595.28).abs() < 0.1);
    let p1 = e.render_page(0, 300, 400).wait().unwrap();
    let p2 = e.render_page(0, 600, 800).wait().unwrap();
    assert_eq!((p1.width, p1.height, p1.bgra.len()), (300, 400, 300 * 400 * 4));
    assert_eq!((p2.width, p2.height), (600, 800));
    assert!(p1.bgra.iter().any(|&b| b < 64), "page is blank");
    assert_eq!(e.render_page(9, 10, 10).wait().unwrap_err(), EngineError::PageOutOfRange(9));
}

/// Many engines rendering at once from many threads: all PDFium calls must be
/// serialised on the single PDFium thread (would crash otherwise). Half of
/// them go through the async path.
#[test]
fn concurrent_engines_are_serialised() {
    need_corpus!();
    let handles: Vec<_> = (0..16)
        .map(|i| {
            std::thread::spawn(move || {
                let e = PdfEngine::new();
                let file = if i % 2 == 0 { "plain_v1.4.pdf" } else { "large_500p.pdf" };
                let _ = e.open_file(&corpus(file), None).wait();
                let p = if i % 4 < 2 { e.render_page(i % 5, 200, 280).wait() } else { pollster::block_on(e.render_page(i % 5, 200, 280)) };
                p.unwrap().width
            })
        })
        .collect();
    for h in handles {
        assert_eq!(h.join().unwrap(), 200);
    }
}

#[test]
fn tile_matches_full_render() {
    need_corpus!();
    let e = open("plain_v1.7.pdf");
    let full = e.render_page(0, 400, 566).wait().unwrap();
    let tile = e.render_tile(0, 400, 566, 100, 200, 120, 80, false).wait().unwrap();
    assert_eq!((tile.width, tile.height), (120, 80));
    let mut sum = 0u64;
    for y in 0..80 {
        for x in 0..120 {
            for c in 0..3 {
                let a = full.bgra[(y + 200) * full.stride + (x + 100) * 4 + c] as i64;
                let b = tile.bgra[y * tile.stride + x * 4 + c] as i64;
                sum += (a - b).unsigned_abs();
            }
        }
    }
    assert!((sum as f64) / (80.0 * 120.0 * 3.0) < 1.0);
}

#[test]
fn coordinate_round_trip_with_rotation() {
    need_corpus!();
    let e = open("plain_v1.7.pdf");
    e.rotate_page(0, 1).wait().unwrap();
    let (w, h) = e.page_size(0).wait().unwrap();
    let size = ((w * 4.0) as usize, (h * 4.0) as usize);
    let p = e.page_point(0, size, Point::new(400.0, 200.0)).wait().unwrap();
    let back = e.device_rect(0, size, PageRect::new(p.x, p.y, p.x, p.y)).wait().unwrap();
    assert!((back.x - 400.0).abs() <= 1.0 && (back.y - 200.0).abs() <= 1.0, "{back:?}");
}

// ---------------------------------------------------------------- forms

#[test]
fn list_fields_all_types() {
    need_corpus!();
    let e = open("form_all_types.pdf");
    let fields = e.list_form_fields(0).wait().unwrap();
    let mut types: Vec<(String, FieldType)> = fields.iter().map(|f| (f.name.clone(), f.field_type)).collect();
    types.sort_by(|a, b| a.0.cmp(&b.0));
    types.dedup_by(|a, b| a.0 == b.0);
    let mut want = vec![
        ("name", FieldType::Text),
        ("notes", FieldType::Text),
        ("agree", FieldType::CheckBox),
        ("size", FieldType::RadioButton),
        ("country", FieldType::ComboBox),
        ("colours", FieldType::ListBox),
        ("date", FieldType::Text),
    ];
    want.sort_by(|a, b| a.0.cmp(b.0));
    assert_eq!(types, want.into_iter().map(|(n, t)| (n.to_string(), t)).collect::<Vec<_>>());
    let mut exports: Vec<String> = fields.iter().filter(|f| f.name == "size").filter_map(|f| f.export_value.clone()).collect();
    exports.sort();
    assert_eq!(exports, ["large", "medium", "small"]);
    assert_eq!(field(&fields, "country").options, ["South Africa", "Netherlands", "Japan"]);
}

#[test]
fn set_save_reopen() {
    need_corpus!();
    let e = open("form_all_types.pdf");
    e.set_field_value("name", FieldValue::Text("Ünïcødé 名前".into())).wait().unwrap();
    e.set_field_value("agree", FieldValue::Checked(true)).wait().unwrap();
    e.set_field_value("size", FieldValue::Select("large".into())).wait().unwrap();
    e.set_field_value("country", FieldValue::Select("Netherlands".into())).wait().unwrap();
    assert_eq!(e.set_field_value("nope", FieldValue::Text("x".into())).wait().unwrap_err(), EngineError::FieldNotFound("nope".into()));
    let data = e.save_data(true, true).wait().unwrap();

    let f = reopen(data);
    let fields = f.list_all_form_fields().wait().unwrap();
    assert_eq!(field(&fields, "name").value, "Ünïcødé 名前");
    assert_eq!(field(&fields, "agree").is_checked, Some(true));
    assert!(fields.iter().any(|f| f.name == "size" && f.export_value.as_deref() == Some("large") && f.is_checked == Some(true)));
    assert_eq!(field(&fields, "country").value, "Netherlands");
}

#[test]
fn javascript_runs_only_with_v8() {
    need_corpus!();
    let e = open("form_js.pdf");
    e.set_field_value("a", FieldValue::Text("2".into())).wait().unwrap();
    e.set_field_value("b", FieldValue::Text("40".into())).wait().unwrap();
    let total = field(&e.list_all_form_fields().wait().unwrap(), "total").value;
    assert_eq!(total, if v8() { "42" } else { "" });
}

#[test]
fn live_form_typing_runs_javascript() {
    need_corpus!();
    let e = open("form_js.pdf");
    let fields = e.list_form_fields(0).wait().unwrap();
    let center = |n: &str| field(&fields, n).bounds.center();
    assert_eq!(e.field_at(0, center("a")).wait(), Some(FieldType::Text));
    assert_eq!(e.field_at(0, Point::new(5.0, 5.0)).wait(), None);
    let _ = e.form_mouse(MouseKind::Down, 0, center("a")).wait();
    let _ = e.form_mouse(MouseKind::Up, 0, center("a")).wait();
    assert_eq!(e.focused_page().wait(), Some(0));
    let _ = e.form_type_text("12", 0).wait();
    let _ = e.form_key(FormKey::Backspace, 0).wait();
    let _ = e.form_type_text("5", 0).wait();
    let _ = e.form_key(FormKey::Tab, 0).wait(); // tab moves focus to b and commits a
    let _ = e.form_type_text("30", 0).wait();
    e.kill_form_focus().wait();
    let after = e.list_form_fields(0).wait().unwrap();
    assert_eq!(field(&after, "a").value, "15");
    assert_eq!(field(&after, "b").value, "30");
    assert_eq!(field(&after, "total").value, if v8() { "45" } else { "" });
    // click the checkbox
    let _ = e.form_mouse(MouseKind::Down, 0, center("agree")).wait();
    let _ = e.form_mouse(MouseKind::Up, 0, center("agree")).wait();
    e.kill_form_focus().wait();
    assert_eq!(field(&e.list_form_fields(0).wait().unwrap(), "agree").is_checked, Some(true));
}

// ---------------------------------------------------------------- text, outline

#[test]
fn text_and_search() {
    need_corpus!();
    let e = open("plain_v1.7.pdf");
    assert!(e.text(0).wait().contains("The quick brown fox"));
    let hits = e.search("lazy dog", false, false).wait();
    assert_eq!(hits.len(), 5 * 18); // 18 lines per page, 5 pages
    assert!(hits.iter().all(|h| !h.rects.is_empty() && h.context.contains("lazy dog")));
    assert!(e.search("LAZY DOG", true, false).wait().is_empty());
    assert_eq!(e.search("fox", false, true).wait().len(), 90);
    // char hit test lands inside the found word
    let h = &hits[0];
    let idx = e.char_index(0, h.rects[0].center()).wait().unwrap();
    assert!((h.char_index..h.char_index + h.char_count).contains(&idx));
}

#[test]
fn cjk_search() {
    need_corpus!();
    if !corpus("cjk_embedded.pdf").exists() {
        eprintln!("cjk_embedded.pdf missing (needs a CJK TrueType font, see tools/make_corpus.py)");
        return;
    }
    let e = open("cjk_embedded.pdf");
    assert!(!e.search("日本語", false, false).wait().is_empty());
    assert!(!e.search("한국어", false, false).wait().is_empty());
}

#[test]
fn outline() {
    need_corpus!();
    let e = open("outline.pdf");
    let o = e.outline().wait();
    assert_eq!(o.iter().map(|i| i.title.as_str()).collect::<Vec<_>>(), ["Introduction", "Methods", "Results", "Discussion"]);
    assert_eq!(o.iter().map(|i| i.page_index).collect::<Vec<_>>(), [Some(0), Some(2), Some(4), Some(6)]);
    assert_eq!(o[1].children[0].title, "Methods detail");
    assert_eq!(o[1].children[0].page_index, Some(3));
}

// ---------------------------------------------------------------- page tools

#[test]
fn page_tools() {
    need_corpus!();
    let e = open("outline.pdf");
    assert!(e.text(2).wait().starts_with("Methods (1)"));
    e.rotate_page(0, 1).wait().unwrap();
    assert_eq!(e.page_rotation(0).wait().unwrap(), 90);
    let (w, h) = e.page_size(0).wait().unwrap();
    assert!(w > h, "landscape after rotation");
    e.move_pages(&[7], 0).wait().unwrap();
    assert!(e.text(0).wait().starts_with("Discussion (2)"));
    e.delete_page(0).wait().unwrap();
    assert_eq!(e.page_count().wait(), 7);
    e.insert_blank_page(7, None).wait().unwrap();
    assert_eq!(e.page_count().wait(), 8);
    let plain = std::fs::read(corpus("plain_v1.4.pdf")).unwrap();
    assert_eq!(e.import_pages(plain, None, Some(vec![0, 1]), 0).wait().unwrap(), 2);
    assert_eq!(e.page_count().wait(), 10);
    assert!(e.text(0).wait().starts_with("Plain multi-page"));
    let extracted = e.extract_pages(&[2, 3]).wait().unwrap();
    let saved = e.save_data(false, true).wait().unwrap();

    let x = reopen(extracted);
    assert_eq!(x.page_count().wait(), 2);
    assert_eq!(x.page_rotation(0).wait().unwrap(), 90); // rotation travels with the page
    let r = reopen(saved);
    assert_eq!(r.page_count().wait(), 10);
    assert_eq!(r.page_rotation(2).wait().unwrap(), 90);
}

// ---------------------------------------------------------------- annotations

#[test]
fn markup_ink_note_survive_save() {
    need_corpus!();
    let e = open("plain_v1.7.pdf");
    let hit = e.search("quick brown", false, false).wait().remove(0);
    e.add_markup(MarkupKind::Highlight, 0, &hit.rects, None).wait().unwrap();
    e.add_markup(MarkupKind::Underline, 0, &hit.rects, None).wait().unwrap();
    e.add_markup(MarkupKind::StrikeOut, 0, &hit.rects, None).wait().unwrap();
    let stroke = vec![Point::new(100.0, 100.0), Point::new(200.0, 150.0), Point::new(250.0, 90.0)];
    e.add_ink(0, vec![stroke], None, 2.0).wait().unwrap();
    e.add_note(0, Point::new(500.0, 800.0), "Check this").wait().unwrap();
    let before = e.render_page(0, 600, 848).wait().unwrap();
    let data = e.save_data(false, true).wait().unwrap();

    let r = reopen(data);
    let annots = r.annotations(0).wait().unwrap();
    let mut subtypes: Vec<i32> = annots.iter().map(|a| a.subtype).collect();
    subtypes.sort();
    assert_eq!(subtypes, [1, 9, 10, 12, 15]); // text, highlight, underline, strikeout, ink
    assert!(annots.iter().any(|a| a.contents == "Check this"));
    // appearance streams were generated and saved: re-render matches
    let after = r.render_page(0, 600, 848).wait().unwrap();
    assert!(mean_diff(&before, &after) < 1.0);
    let original = open("plain_v1.7.pdf").render_page(0, 600, 848).wait().unwrap();
    assert!(mean_diff(&original, &after) > 0.05, "markup is not visible");
    r.remove_annotation(0, 0).wait().unwrap();
    assert_eq!(r.annotations(0).wait().unwrap().len(), annots.len() - 1);
}

#[test]
fn text_and_image_stamps_on_formless_pdf() {
    need_corpus!();
    let e = open("formless.pdf");
    let rect = e.add_text(0, "Filled by ReaderDeck\nLine two Ünïcödé", Point::new(72.0, 300.0), 14.0, Rgba::BLACK).wait().unwrap();
    assert!(rect.width() > 100.0);
    e.add_text(0, "名前 テスト", Point::new(72.0, 250.0), 14.0, Rgba::BLACK).wait().unwrap();
    // 40x20 opaque red image with a transparent right half
    let mut px = vec![0u8; 40 * 20 * 4];
    for i in (0..px.len()).step_by(4) {
        if (i / 4) % 40 < 20 {
            px[i + 2] = 255;
            px[i + 3] = 255;
        }
    }
    e.add_image(0, px, 40, 20, PageRect::new(300.0, 400.0, 420.0, 460.0)).wait().unwrap();
    let data = e.save_data(true, true).wait().unwrap();

    let r = reopen(data);
    let annots = r.annotations(0).wait().unwrap();
    assert_eq!(annots.iter().filter(|a| a.subtype == AnnotationInfo::SUBTYPE_STAMP).count(), 3);
    assert!(annots.iter().any(|a| a.contents.starts_with("Filled by ReaderDeck")));
    // the image renders: red on the left half, white (transparent) on the right
    let (w, h) = r.page_size(0).wait().unwrap();
    let page = r.render_page(0, w as usize, h as usize).wait().unwrap();
    let pixel = |x: usize, y_from_bottom: usize| {
        let i = (h as usize - y_from_bottom) * page.stride + x * 4;
        (page.bgra[i + 2], page.bgra[i + 1], page.bgra[i])
    };
    let (left, right) = (pixel(330, 430), pixel(400, 430));
    assert!(left.0 > 200 && left.1 < 60, "left {left:?}");
    assert!(right.0 > 240 && right.1 > 240 && right.2 > 240, "right {right:?}");
}

/// Signatures (image stamps) must render on top of form fields, even with
/// the field highlight on and a value in the field.
#[test]
fn stamp_renders_above_form_fields() {
    need_corpus!();
    let e = open("form_all_types.pdf");
    e.set_field_highlight(Some(Rgba::new(204, 215, 255, 255))).wait();
    e.set_field_value("name", FieldValue::Text("Jane Doe".into())).wait().unwrap();
    let f = field(&e.list_form_fields(0).wait().unwrap(), "name");
    let mut px = vec![0u8; 8 * 8 * 4];
    for i in (0..px.len()).step_by(4) {
        px[i + 2] = 255;
        px[i + 3] = 255; // opaque red (BGRA)
    }
    e.add_image(0, px, 8, 8, f.bounds).wait().unwrap();
    let (w, h) = e.page_size(0).wait().unwrap();
    let page = e.render_page(0, w as usize, h as usize).wait().unwrap();
    let c = f.bounds.center();
    let i = (h - c.y) as usize * page.stride + c.x as usize * 4;
    assert!(page.bgra[i + 2] > 200 && page.bgra[i + 1] < 40 && page.bgra[i] < 40, "stamp is under the field");
    // pages without markup still render in one pass and keep the field visible
    let other = open("form_all_types.pdf").render_page(0, w as usize, h as usize).wait().unwrap();
    assert!(other.bgra[i + 2] < 250 || other.bgra[i + 1] > 40);
}

// ---------------------------------------------------------------- saves

#[test]
fn pruned_incremental_save_on_signed_file() {
    need_corpus!();
    let original = std::fs::read(corpus("signed.pdf")).unwrap();
    let e = open("signed.pdf");
    assert!(e.is_signed().wait());
    e.set_field_value("note", FieldValue::Text("pruned".into())).wait().unwrap();
    let _ = e.render_page(0, 300, 400).wait().unwrap();
    let _ = e.search("Signed", false, false).wait();
    let pruned = e.save_data(true, true).wait().unwrap();
    let raw = e.save_data(true, false).wait().unwrap();
    // no edit: pruning returns the original bytes unchanged
    let untouched = open("signed.pdf").save_data(true, true).wait().unwrap();
    assert!(untouched == original, "untouched save changed the file");
    assert!(pruned.starts_with(&original));
    assert!(pruned.len() < raw.len(), "pruned {} raw {}", pruned.len(), raw.len());
    let r = reopen(pruned);
    assert_eq!(field(&r.list_all_form_fields().wait().unwrap(), "note").value, "pruned");
    assert!(r.is_signed().wait());
}

/// V8/XFA PDFium keeps a per-index page cache that FPDFPage_New and
/// FPDF_ImportPagesByIndex do not update: without the engine's reopen, page
/// `at` would still load the page that used to be there.
#[test]
fn pages_inserted_in_the_middle_load_correctly() {
    need_corpus!();
    let e = open("outline.pdf");
    for i in 0..3 {
        let _ = e.render_page(i, 60, 80).wait().unwrap(); // populate PDFium's caches
    }
    e.insert_blank_page(1, None).wait().unwrap();
    assert_eq!(e.text(1).wait(), "", "page 1 must be the new blank page");
    e.rotate_page(1, 1).wait().unwrap();
    assert!(e.text(2).wait().starts_with("Introduction (2)"));
    let plain = std::fs::read(corpus("plain_v1.4.pdf")).unwrap();
    assert_eq!(e.import_pages(plain, None, Some(vec![0]), 2).wait().unwrap(), 1);
    assert!(e.text(2).wait().starts_with("Plain multi-page"), "page 2 must be the imported page");
    let r = reopen(e.save_data(false, true).wait().unwrap());
    let rotations: Vec<i32> = (0..r.page_count().wait()).map(|i| r.page_rotation(i).wait().unwrap()).collect();
    assert_eq!(&rotations[..4], [0, 90, 0, 0]);
    assert!(r.text(2).wait().starts_with("Plain multi-page"));
    assert!(r.text(3).wait().starts_with("Introduction (2)"));
}
