// rpath: the dev build finds libpdfium.so in linux/ThirdParty; an installed
// build finds it in ../lib/readerdeck next to bin/ (scripts/install.sh, Flatpak).
// Also compiles data/ (CSS, icons) into a GResource.
// READERDECK_INSTALL=1 (install.sh, Flatpak) leaves out the dev rpath, so an
// installed binary only ever loads its own copy of libpdfium.so.
fn main() {
    println!("cargo:rerun-if-env-changed=READERDECK_INSTALL");
    if std::env::var_os("READERDECK_INSTALL").is_none()
        && let Ok(dir) = std::env::var("DEP_PDFIUM_LIB_DIR")
    {
        println!("cargo:rustc-link-arg=-Wl,-rpath,{dir}");
    }
    println!("cargo:rustc-link-arg=-Wl,-rpath,$ORIGIN/../lib/readerdeck");
    glib_build_tools::compile_resources(&["data"], "data/readerdeck.gresource.xml", "readerdeck.gresource");
}
