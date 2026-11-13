// Links the PDFium build chosen by PDFIUM_VARIANT (plain | v8, default plain)
// from linux/ThirdParty/pdfium-<variant>/ (or PDFIUM_DIR) and generates the
// FFI bindings.
// Use one target dir per variant: PDFIUM_VARIANT=v8 cargo build --target-dir target-v8
use std::{env, path::PathBuf};

fn main() {
    println!("cargo:rerun-if-env-changed=PDFIUM_VARIANT");
    println!("cargo:rerun-if-changed=wrapper.h");
    let variant = env::var("PDFIUM_VARIANT").unwrap_or_else(|_| "plain".into());
    assert!(variant == "plain" || variant == "v8", "PDFIUM_VARIANT must be plain or v8, got {variant}");
    println!("cargo:rerun-if-env-changed=PDFIUM_DIR");
    let manifest = PathBuf::from(env::var("CARGO_MANIFEST_DIR").unwrap());
    // PDFIUM_DIR overrides the location (Flatpak build: an extracted archive).
    let dir = env::var_os("PDFIUM_DIR")
        .map(PathBuf::from)
        .unwrap_or_else(|| manifest.parent().unwrap().join("ThirdParty").join(format!("pdfium-{variant}")));
    let lib = dir.join("lib");
    assert!(lib.join("libpdfium.so").exists(), "{} missing: run linux/scripts/fetch-pdfium.sh", lib.display());

    println!("cargo:rustc-link-search=native={}", lib.display());
    println!("cargo:rustc-link-lib=dylib=pdfium");
    // Own tests and examples find the library in place; dependents read
    // DEP_PDFIUM_LIB_DIR and set the same rpath in their build.rs.
    println!("cargo:rustc-link-arg=-Wl,-rpath,{}", lib.display());
    println!("cargo:lib_dir={}", lib.display());
    println!("cargo:rustc-env=READERDECK_PDFIUM_VARIANT={variant}");

    let bindings = bindgen::Builder::default()
        .header(manifest.join("wrapper.h").to_string_lossy())
        .clang_arg(format!("-I{}", dir.join("include").display()))
        .allowlist_function("FPDF.*|FORM_.*")
        .allowlist_type("FPDF.*|FS_.*|IPDF_.*")
        .allowlist_var("FPDF.*|FORMTYPE_.*|FXCT_.*")
        .prepend_enum_name(false)
        .layout_tests(false)
        .generate()
        .expect("bindgen failed");
    let out = PathBuf::from(env::var("OUT_DIR").unwrap()).join("bindings.rs");
    bindings.write_to_file(out).unwrap();
}
