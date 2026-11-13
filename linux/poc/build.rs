// Finds libpdfium.so next to the build (dev) via the engine's DEP_PDFIUM_LIB_DIR.
fn main() {
    if let Ok(dir) = std::env::var("DEP_PDFIUM_LIB_DIR") {
        println!("cargo:rustc-link-arg=-Wl,-rpath,{dir}");
    }
}
