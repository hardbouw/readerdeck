//! Headless Phase 0 PoC for Linux. Same questions and greppable output as
//! macos readerdeck-poc and the Android instrumented tests: every line starts
//! with a tag (OPEN, Q1..Q4, VARIANT) and sections end with
//! "<TAG> RESULT: PASS|FAIL|PARTIAL|SKIP".
//!
//! Like Android, this binary does the engine-side work and writes its outputs
//! to linux/.poc-out/<variant>/poc/ (same layout); tools/verify_linux.py then
//! checks them with qpdf, poppler, mupdf and pyHanko
//! (linux/scripts/run-poc.sh runs both).

use std::collections::BTreeSet;
use std::fs;
use std::path::{Path, PathBuf};
use std::process::{Command, ExitCode};
use std::time::Instant;

use readerdeck_engine::*;
use serde_json::Value;

const USAGE: &str = "usage: readerdeck-poc open|q1|q2|q3|q4|variant|all|ttfp <file>";
const DPI: f64 = 100.0;
const LARGE: &str = "large_500p.pdf";

fn root() -> PathBuf {
    std::env::var_os("READERDECK_ROOT").map_or_else(|| PathBuf::from(env!("CARGO_MANIFEST_DIR")).join("../.."), PathBuf::from)
}

fn generated(name: &str) -> PathBuf {
    root().join("testpdfs/generated").join(name)
}

fn out_dir() -> PathBuf {
    let d = root().join("linux/.poc-out").join(PdfiumVariant::current().name()).join("poc");
    fs::create_dir_all(d.join("q1")).unwrap();
    d
}

struct Report {
    tag: &'static str,
    verdict: &'static str,
}

impl Report {
    fn new(tag: &'static str) -> Self {
        Self { tag, verdict: "PASS" }
    }
    fn log(&self, s: impl AsRef<str>) {
        println!("{} {}", self.tag, s.as_ref());
    }
    fn fail(&mut self, s: impl AsRef<str>) {
        self.log(format!("FAIL: {}", s.as_ref()));
        self.verdict = "FAIL";
    }
    fn skip(&mut self, s: impl AsRef<str>) {
        self.log(format!("SKIP: {}", s.as_ref()));
        if self.verdict == "PASS" {
            self.verdict = "SKIP";
        }
    }
    fn done(self) -> &'static str {
        println!("{} RESULT: {}", self.tag, self.verdict);
        self.verdict
    }
}

fn passwords() -> serde_json::Map<String, Value> {
    let mut all = serde_json::Map::new();
    for dir in ["testpdfs/generated", "testpdfs/manual"] {
        if let Ok(text) = fs::read_to_string(root().join(dir).join("passwords.json"))
            && let Ok(Value::Object(m)) = serde_json::from_str(&text)
        {
            for (k, v) in m {
                all.entry(k).or_insert(v);
            }
        }
    }
    all
}

fn pw_of(pws: &serde_json::Map<String, Value>, name: &str, key: &str) -> Option<String> {
    pws.get(name)?.get(key)?.as_str().filter(|s| !s.is_empty()).map(str::to_owned)
}

/// All PDFs in generated/ and manual/, sorted.
fn corpus_files() -> Vec<PathBuf> {
    let mut files = Vec::new();
    for dir in ["testpdfs/generated", "testpdfs/manual"] {
        if let Ok(rd) = fs::read_dir(root().join(dir)) {
            let mut v: Vec<PathBuf> = rd.filter_map(|e| e.ok().map(|e| e.path())).filter(|p| p.extension().is_some_and(|x| x.eq_ignore_ascii_case("pdf"))).collect();
            v.sort();
            files.extend(v);
        }
    }
    files
}

fn name_of(p: &Path) -> String {
    p.file_name().unwrap().to_string_lossy().into_owned()
}

/// Opens with the corpus password (user, else owner) when one is known.
fn open_with_corpus_password(e: &PdfEngine, path: &Path) -> (OpenResult, Option<String>) {
    let first = e.open_file(path, None).wait();
    let pws = passwords();
    let name = name_of(path);
    match pw_of(&pws, &name, "user").or_else(|| pw_of(&pws, &name, "owner")) {
        Some(pw) if first == OpenResult::PasswordRequired => (e.open_file(path, Some(&pw)).wait(), Some(pw)),
        _ => (first, None),
    }
}

fn peak_rss_mib() -> f64 {
    fs::read_to_string("/proc/self/status")
        .ok()
        .and_then(|s| s.lines().find(|l| l.starts_with("VmHWM:")).and_then(|l| l.split_whitespace().nth(1)?.parse::<f64>().ok()))
        .map_or(0.0, |kb| kb / 1024.0)
}

fn ms(t: Instant) -> f64 {
    t.elapsed().as_secs_f64() * 1000.0
}

fn write_png(page: &RenderedPage, path: &Path) -> std::io::Result<()> {
    let mut rgba = Vec::with_capacity(page.width * page.height * 4);
    for y in 0..page.height {
        for px in page.bgra[y * page.stride..y * page.stride + page.width * 4].as_chunks::<4>().0 {
            rgba.extend_from_slice(&[px[2], px[1], px[0], 255]);
        }
    }
    let mut enc = png::Encoder::new(fs::File::create(path)?, page.width as u32, page.height as u32);
    enc.set_color(png::ColorType::Rgba);
    enc.set_depth(png::BitDepth::Eight);
    enc.write_header()?.write_image_data(&rgba)?;
    Ok(())
}

fn size_px(e: &PdfEngine, index: usize, scale: f64) -> Result<(usize, usize)> {
    let (w, h) = e.page_size(index).wait()?;
    Ok(((w * DPI / 72.0 * scale).round() as usize, (h * DPI / 72.0 * scale).round() as usize))
}

// ---------------------------------------------------------------- OPEN

fn open_table() -> &'static str {
    let rep = Report::new("OPEN");
    rep.log(format!("variant={}", PdfiumVariant::current().name()));
    let pws = passwords();
    for path in corpus_files() {
        let name = name_of(&path);
        let e = PdfEngine::new();
        let r0 = e.open_file(&path, None).wait();
        let mut r1 = None;
        if r0 != OpenResult::Ok
            && let Some(pw) = pw_of(&pws, &name, "user").or_else(|| pw_of(&pws, &name, "owner"))
        {
            r1 = Some(e.open_file(&path, Some(&pw)).wait());
        }
        let opened = r0 == OpenResult::Ok || r1 == Some(OpenResult::Ok);
        let sec = if opened { Some(e.security_info().wait()) } else { fs::read(&path).ok().and_then(|d| PdfEngine::security_info_of(&d)) };
        let sec = sec.map_or("?".into(), |s| {
            if s.filter == SecurityFilter::None {
                "none".into()
            } else {
                let o = |v: Option<i64>| v.map_or("?".into(), |v| v.to_string());
                format!(
                    "{} {} V={} R={} len={} pdfiumR={}",
                    s.filter.name(),
                    s.cipher_description(),
                    o(s.v),
                    o(s.r),
                    o(s.key_length_bits),
                    s.pdfium_revision.map_or("n/a".into(), |r| r.to_string())
                )
            }
        });
        let form = if opened { format!("{:?}", e.form_type().wait()) } else { "-".into() };
        rep.log(format!(
            "file={name} nopw={} pw={} pages={} form={form} security=[{sec}]",
            r0.label(),
            r1.map_or("-".into(), |r| r.label()),
            e.page_count().wait()
        ));
    }
    if !root().join("testpdfs/manual").read_dir().is_ok_and(|mut d| d.any(|e| e.is_ok_and(|e| e.path().extension().is_some_and(|x| x == "pdf")))) {
        rep.log("NOTE: testpdfs/manual is empty; not covered: Adobe.APS (real rights-managed file), dynamic XFA (real), scanned PDF, real-world forms");
    }
    rep.done()
}

// ---------------------------------------------------------------- Q1

fn q1(out: &Path) -> &'static str {
    let mut rep = Report::new("Q1");
    let mut rendered = 0;
    for path in corpus_files() {
        let name = name_of(&path);
        if name == LARGE {
            continue;
        }
        let e = PdfEngine::new();
        let (res, _) = open_with_corpus_password(&e, &path);
        if res != OpenResult::Ok {
            rep.log(format!("file={name} open={} render=n/a", res.label()));
            continue;
        }
        let count = e.page_count().wait();
        for index in BTreeSet::from([0, count / 2]) {
            let r = size_px(&e, index, 1.0).and_then(|(w, h)| e.render_page(index, w, h).wait());
            match r {
                Ok(page) => {
                    if let Err(err) = write_png(&page, &out.join("q1").join(format!("{name}-p{}.pdfium.png", index + 1))) {
                        rep.fail(format!("{name}: png {err}"));
                    }
                    rendered += 1;
                }
                Err(err) => rep.fail(format!("{name} page {}: render error {err}", index + 1)),
            }
        }
    }
    rep.log(format!("rendered={rendered} (PNG in poc/q1; compared with poppler and mupdf by tools/verify_linux.py)"));
    performance(&mut rep);
    rep.done()
}

struct FirstPage {
    open_ms: f64,
    render_ms: f64,
}

fn time_to_first_page(path: &Path, scale: f64) -> Result<FirstPage> {
    let e = PdfEngine::new();
    let t = Instant::now();
    let r = e.open_file(path, None).wait();
    let open_ms = ms(t);
    if r != OpenResult::Ok {
        return Err(EngineError::Failed(format!("open {}", r.label())));
    }
    let t = Instant::now();
    let (w, h) = size_px(&e, 0, scale)?;
    e.render_page(0, w, h).wait()?;
    Ok(FirstPage { open_ms, render_ms: ms(t) })
}

fn performance(rep: &mut Report) {
    let path = generated(LARGE);
    if !path.exists() {
        rep.skip(format!("{LARGE} missing"));
        return;
    }
    let run = || -> Result<()> {
        // fresh process: includes loading libpdfium.so, PDFium init and the first file read
        let exe = std::env::current_exe().unwrap();
        let child = Command::new(exe).arg("ttfp").arg(&path).output().map_err(|e| EngineError::Failed(e.to_string()))?;
        let text = String::from_utf8_lossy(&child.stdout);
        rep.log(format!("large cold(fresh process): {}", text.lines().find(|l| l.starts_with("TTFP")).unwrap_or("TTFP failed")));
        let mut warm = Vec::new();
        for _ in 0..5 {
            let f = time_to_first_page(&path, 1.0)?;
            warm.push(f.open_ms + f.render_ms);
        }
        warm.sort_by(f64::total_cmp);
        rep.log(format!("large warm total_ms median={:.1} min={:.1} max={:.1} (5 runs)", warm[2], warm[0], warm[4]));
        let x1 = time_to_first_page(&path, 1.0)?;
        let x2 = time_to_first_page(&path, 2.0)?;
        rep.log(format!("large page1 render_ms 1x={:.1} 2x(HiDPI)={:.1}", x1.render_ms, x2.render_ms));
        let e = PdfEngine::new();
        let _ = e.open_file(&path, None).wait();
        let n = e.page_count().wait();
        let t = Instant::now();
        for i in 0..n {
            let (w, h) = size_px(&e, i, 0.25)?;
            e.render_page(i, w, h).wait()?;
        }
        let all = ms(t);
        rep.log(format!("large all {n} pages at 0.25x: total_ms={all:.0} per_page_ms={:.2}", all / n as f64));
        rep.log(format!("peak_rss_mib={:.1} (whole Q1 run, this process)", peak_rss_mib()));
        Ok(())
    };
    if let Err(e) = run() {
        rep.fail(format!("large-file timing: {e}"));
    }
}

fn ttfp(path: &Path) -> ExitCode {
    match time_to_first_page(path, 1.0) {
        Ok(f) => {
            println!(
                "TTFP open_ms={:.1} render_ms={:.1} total_ms={:.1} peak_rss_mib={:.1}",
                f.open_ms,
                f.render_ms,
                f.open_ms + f.render_ms,
                peak_rss_mib()
            );
            ExitCode::SUCCESS
        }
        Err(e) => {
            println!("TTFP failed: {e}");
            ExitCode::FAILURE
        }
    }
}

// ---------------------------------------------------------------- Q2

/// field, value, expected read-back
fn fills() -> Vec<(&'static str, FieldValue, &'static str)> {
    vec![
        ("name", FieldValue::Text("Jane Doe".into()), "Jane Doe"),
        ("notes", FieldValue::Text("Line one\rLine two".into()), "Line two"), // \r is PDFium's line break
        ("agree", FieldValue::Checked(true), "checked"),
        ("size", FieldValue::Select("medium".into()), "medium"),
        ("country", FieldValue::Select("Japan".into()), "Japan"),
        ("colours", FieldValue::Select("Blue".into()), "Blue"),
        ("date", FieldValue::Text("2026-11-12".into()), "2026-11-12"),
    ]
}

fn q2(out: &Path) -> &'static str {
    let mut rep = Report::new("Q2");
    let src = generated("form_all_types.pdf");
    if !src.exists() {
        rep.skip("form_all_types.pdf missing: run tools/make_corpus.sh");
        return rep.done();
    }
    let e = PdfEngine::new();
    if e.open_file(&src, None).wait() != OpenResult::Ok {
        rep.fail("cannot open form_all_types.pdf");
        return rep.done();
    }
    let fields = e.list_all_form_fields().wait().unwrap_or_default();
    rep.log(format!("fields: {}", fields.iter().map(|f| format!("{}:{:?}", f.name, f.field_type)).collect::<Vec<_>>().join(" ")));
    for (name, value, _) in fills() {
        match e.set_field_value(name, value.clone()).wait() {
            Ok(()) => rep.log(format!("set {name} = {value:?}")),
            Err(err) => rep.fail(format!("set {name}: {err}")),
        }
    }
    for (label, incremental) in [("full", false), ("incremental", true)] {
        let path = out.join(format!("q2_filled_{label}.pdf"));
        if let Err(err) = e.save_file(&path, incremental).wait() {
            rep.fail(format!("save {label}: {err}"));
            continue;
        }
        let fresh = PdfEngine::new();
        if fresh.open_file(&path, None).wait() != OpenResult::Ok {
            rep.fail(format!("fresh engine cannot reopen {label}"));
            continue;
        }
        let after = fresh.list_all_form_fields().wait().unwrap_or_default();
        let mut ok = 0;
        for (name, value, expect) in fills() {
            let w = after.iter().find(|f| f.name == name);
            let got = match value {
                FieldValue::Checked(_) => if w.and_then(|f| f.is_checked) == Some(true) { "checked".into() } else { "unchecked".into() },
                _ => w.map_or("<missing>".into(), |f| f.value.clone()),
            };
            if got.contains(expect) {
                ok += 1;
            } else {
                rep.fail(format!("{label} readback {name} = {got:?} (want {expect})"));
            }
        }
        rep.log(format!("{label} readback {ok}/{} {}", fills().len(), if ok == fills().len() { "OK" } else { "MISMATCH" }));
    }
    rep.done()
}

// ---------------------------------------------------------------- Q3

fn q3(out: &Path) -> &'static str {
    let mut rep = Report::new("Q3");
    let src = generated("signed.pdf");
    if !src.exists() {
        rep.skip("signed.pdf missing: run tools/make_corpus.sh");
        return rep.done();
    }
    let run = |rep: &mut Report| -> Result<()> {
        let original = fs::read(&src).map_err(|e| EngineError::Failed(e.to_string()))?;
        let e = PdfEngine::new();
        if e.open_file(&src, None).wait() != OpenResult::Ok {
            return Err(EngineError::Failed("cannot open signed.pdf".into()));
        }
        e.set_field_value("note", FieldValue::Text("Edited after signing".into())).wait()?;
        let pruned = e.save_data(true, true).wait()?;
        let raw = e.save_data(true, false).wait()?;
        let full = e.save_data(false, true).wait()?;
        for (name, data) in [("q3_incremental.pdf", &pruned), ("q3_incremental_unpruned.pdf", &raw), ("q3_full_rewrite.pdf", &full)] {
            fs::write(out.join(name), data).map_err(|e| EngineError::Failed(e.to_string()))?;
        }
        let prefix = pruned.starts_with(&original);
        rep.log(format!(
            "incremental: {} -> pruned {} (unpruned {}), original_is_exact_prefix={prefix}",
            original.len(),
            pruned.len(),
            raw.len()
        ));
        if !prefix {
            rep.fail("incremental output does not start with the original bytes");
        }
        let noedit = PdfEngine::new();
        let _ = noedit.open_file(&src, None).wait();
        let same = noedit.save_data(true, true).wait()? == original;
        rep.log(format!("control(no edit): pruned incremental save identical to original={same}"));
        if !same {
            rep.fail("save without edits changed the file");
        }
        let check = PdfEngine::new();
        let _ = check.open(pruned, None).wait();
        let note = check.list_all_form_fields().wait()?.into_iter().find(|f| f.name == "note").map(|f| f.value);
        rep.log(format!("incremental: reopened note={note:?}"));
        if note.as_deref() != Some("Edited after signing") {
            rep.fail("edit not present after incremental save");
        }
        rep.log("signature validation (pyHanko): see tools/verify_linux.py");
        Ok(())
    };
    if let Err(e) = run(&mut rep) {
        rep.fail(format!("unexpected: {e}"));
    }
    rep.done()
}

// ---------------------------------------------------------------- Q4

const Q4_FILES: &[&str] = &["enc_rc4_40.pdf", "enc_rc4_128.pdf", "enc_aes_128.pdf", "enc_aes_256_r5.pdf", "enc_aes_256_r6.pdf", "enc_owner_only.pdf"];

fn q4(out: &Path) -> &'static str {
    let mut rep = Report::new("Q4");
    let pws = passwords();
    for name in Q4_FILES {
        let src = generated(name);
        if !src.exists() || !pws.contains_key(*name) {
            rep.skip(format!("{name} missing"));
            continue;
        }
        let pw = pw_of(&pws, name, "user");
        for (mode, incremental) in [("full", false), ("incremental", true)] {
            let e = PdfEngine::new();
            let r = e.open_file(&src, pw.as_deref()).wait();
            if r != OpenResult::Ok {
                rep.fail(format!("{name}: open with password -> {}", r.label()));
                continue;
            }
            let value = format!("Q4 edited ({mode})");
            let path = out.join(format!("q4_{mode}_{name}"));
            if let Err(err) = e.set_field_value("note", FieldValue::Text(value.clone())).wait().and_then(|_| e.save_file(&path, incremental).wait()) {
                rep.fail(format!("{name} ({mode}): {err}"));
                continue;
            }
            let before = e.security_info().wait();
            let f1 = PdfEngine::new();
            let no_pw = f1.open_file(&path, None).wait();
            let f2 = PdfEngine::new();
            let with_pw = f2.open_file(&path, pw.as_deref()).wait();
            let after = f2.security_info().wait();
            let read_back = f2.list_all_form_fields().wait().ok().and_then(|f| f.into_iter().find(|f| f.name == "note")).map(|f| f.value);
            let want_no_pw = if pw.is_none() { OpenResult::Ok } else { OpenResult::PasswordRequired };
            let ok = before.cipher_description() == after.cipher_description()
                && before.r == after.r
                && no_pw == want_no_pw
                && with_pw == OpenResult::Ok
                && read_back.as_deref() == Some(value.as_str());
            rep.log(format!(
                "file={name} save={mode} before=[{} R={:?}] after=[{} R={:?}] open_nopw={} open_pw={} readback_ok={} => {}",
                before.cipher_description(),
                before.r,
                after.cipher_description(),
                after.r,
                no_pw.label(),
                with_pw.label(),
                read_back.as_deref() == Some(value.as_str()),
                if ok { "OK" } else { "FAIL" }
            ));
            if !ok {
                rep.fail(format!("{name} ({mode}): encryption not preserved as required"));
            }
        }
    }
    rep.done()
}

// ---------------------------------------------------------------- VARIANT

fn variant(out: &Path) -> &'static str {
    let mut rep = Report::new("VARIANT");
    let v = PdfiumVariant::current();
    rep.log(format!("variant={} build_variant={}", v.name(), BUILD_VARIANT));
    let lib = root().join(format!("linux/ThirdParty/pdfium-{}/lib/libpdfium.so", v.name()));
    rep.log(format!("lib_mib={:.1}", fs::metadata(&lib).map_or(0.0, |m| m.len() as f64 / 1_048_576.0)));
    let src = generated("form_js.pdf");
    if !src.exists() {
        rep.skip("form_js.pdf missing");
        return rep.done();
    }
    let e = PdfEngine::new();
    let t = Instant::now();
    let r = e.open_file(&src, None).wait();
    rep.log(format!("open_ms={:.1} result={}", ms(t), r.label()));
    let probe = || -> Result<String> {
        e.set_field_value("a", FieldValue::Text("2".into())).wait()?;
        e.set_field_value("b", FieldValue::Text("3".into())).wait()?;
        e.set_field_value("amount", FieldValue::Text("1234.5".into())).wait()?;
        let total = e.list_all_form_fields().wait()?.into_iter().find(|f| f.name == "total").map(|f| f.value).unwrap_or_default();
        e.save_file(&out.join("variant_form_js.pdf"), false).wait()?;
        Ok(total)
    };
    match probe() {
        Ok(total) => rep.log(format!("js_calculation(a=2,b=3 -> total)={total:?} runs={}", if total == "5" { "YES" } else { "NO" })),
        Err(err) => rep.fail(format!("form probe: {err}")),
    }
    for name in ["xfa_full_synthetic.pdf", "xfa_foreground_synthetic.pdf", "form_js.pdf"] {
        let x = PdfEngine::new();
        let r = x.open_file(&generated(name), None).wait();
        rep.log(format!(
            "formType file={name} open={} formType={:?} xfaLoaded={} pages={} fields={}",
            r.label(),
            x.form_type().wait(),
            x.xfa_loaded().wait(),
            x.page_count().wait(),
            x.list_all_form_fields().wait().map_or(-1, |f| f.len() as i64)
        ));
    }
    rep.log(format!("peak_rss_mib={:.1}", peak_rss_mib()));
    rep.done()
}

fn main() -> ExitCode {
    let args: Vec<String> = std::env::args().skip(1).collect();
    let cmd = args.first().map(String::as_str).unwrap_or("");
    if cmd == "ttfp" {
        return args.get(1).map_or(ExitCode::FAILURE, |p| ttfp(Path::new(p)));
    }
    if !generated("plain_v1.7.pdf").exists() {
        eprintln!("corpus missing: run tools/make_corpus.sh");
        return ExitCode::FAILURE;
    }
    println!("# readerdeck-poc variant={}", PdfiumVariant::current().name());
    let out = out_dir();
    let results: Vec<(&str, &str)> = match cmd {
        "open" => vec![("OPEN", open_table())],
        "q1" => vec![("Q1", q1(&out))],
        "q2" => vec![("Q2", q2(&out))],
        "q3" => vec![("Q3", q3(&out))],
        "q4" => vec![("Q4", q4(&out))],
        "variant" => vec![("VARIANT", variant(&out))],
        "all" => vec![
            ("OPEN", open_table()),
            ("Q1", q1(&out)),
            ("Q2", q2(&out)),
            ("Q3", q3(&out)),
            ("Q4", q4(&out)),
            ("VARIANT", variant(&out)),
        ],
        _ => {
            eprintln!("{USAGE}");
            return ExitCode::FAILURE;
        }
    };
    println!(
        "SUMMARY variant={} {}",
        PdfiumVariant::current().name(),
        results.iter().map(|(t, v)| format!("{t}={v}")).collect::<Vec<_>>().join(" ")
    );
    println!("# outputs: {}", out.display());
    if results.iter().any(|(_, v)| *v == "FAIL") { ExitCode::FAILURE } else { ExitCode::SUCCESS }
}
