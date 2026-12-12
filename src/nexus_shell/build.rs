//! COM's DllGetClassObject and DllCanUnloadNow are exported by name, as COM finds them. The MSVC linker would like
//! them marked PRIVATE in a .def file (LNK4104, harmless); rustc writes the export list itself, so the warning is
//! turned off instead.
fn main() {
    if std::env::var("CARGO_CFG_TARGET_ENV").as_deref() == Ok("msvc") {
        println!("cargo:rustc-cdylib-link-arg=/IGNORE:4104");
    }
}
