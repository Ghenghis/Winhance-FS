//! Kinds of file by extension, for Drive Atlas (the coloured drive bar and the type breakdown).
//!
//! A kind is decided from the file name alone, so a whole drive is summed from the name index without reading the
//! disk. Extensions not listed are "other"; files Windows marks as system files with an unlisted extension are
//! "system".

/// The kinds, in the order they are shown. The index of a kind in this list is its id.
pub const KINDS: [&str; 12] = [
    "documents",
    "pictures",
    "video",
    "music",
    "archives",
    "code",
    "apps",
    "disk images",
    "data",
    "fonts",
    "system",
    "other",
];

pub const SYSTEM: u8 = 10;
pub const OTHER: u8 = 11;

/// Extensions (lower case, sorted within each kind is not required) of every kind except "other".
const TABLE: [(u8, &[&str]); 11] = [
    (
        0,
        &[
            "doc", "docx", "docm", "dot", "dotx", "odt", "rtf", "txt", "md", "pdf", "xps", "epub",
            "mobi", "azw", "azw3", "djvu", "xls", "xlsx", "xlsm", "xlsb", "ods", "csv", "tsv",
            "ppt", "pptx", "pptm", "pps", "ppsx", "odp", "key", "pages", "numbers", "one", "pub",
            "vsd", "vsdx", "tex", "log", "msg", "eml", "wpd", "wps", "chm",
        ],
    ),
    (
        1,
        &[
            "jpg", "jpeg", "jpe", "png", "gif", "bmp", "tif", "tiff", "webp", "heic", "heif",
            "avif", "svg", "ico", "cur", "psd", "psb", "ai", "eps", "xcf", "kra", "raw", "cr2",
            "cr3", "nef", "arw", "dng", "orf", "rw2", "raf", "pef", "srw", "tga", "dds", "exr",
            "hdr", "jxl", "jp2", "pcx", "indd", "cdr", "sketch", "fig",
        ],
    ),
    (
        2,
        &[
            "mp4", "m4v", "mkv", "avi", "mov", "wmv", "flv", "webm", "mpg", "mpeg", "m2ts", "mts",
            "ts", "vob", "3gp", "3g2", "ogv", "rm", "rmvb", "asf", "divx", "f4v", "mxf", "srt",
            "ass", "vtt", "sub",
        ],
    ),
    (
        3,
        &[
            "mp3", "flac", "wav", "aac", "m4a", "ogg", "oga", "opus", "wma", "aiff", "aif", "ape",
            "alac", "mid", "midi", "amr", "mka", "m3u", "m3u8", "pls", "cue", "dsf", "wv",
        ],
    ),
    (
        4,
        &[
            "zip", "7z", "rar", "tar", "gz", "tgz", "bz2", "tbz2", "xz", "txz", "zst", "lz", "lz4",
            "lzma", "cab", "arj", "ace", "z", "jar", "war", "apk", "xapk", "aab", "ipa", "deb",
            "rpm", "pkg", "nupkg", "whl", "crate", "gem", "001",
        ],
    ),
    (
        5,
        &[
            "c",
            "h",
            "cpp",
            "hpp",
            "cc",
            "cxx",
            "hxx",
            "cs",
            "csproj",
            "sln",
            "vb",
            "fs",
            "java",
            "kt",
            "kts",
            "scala",
            "go",
            "rs",
            "py",
            "pyw",
            "ipynb",
            "rb",
            "php",
            "pl",
            "pm",
            "lua",
            "r",
            "jl",
            "swift",
            "m",
            "mm",
            "dart",
            "js",
            "mjs",
            "cjs",
            "jsx",
            "tsx",
            "vue",
            "svelte",
            "html",
            "htm",
            "xhtml",
            "css",
            "scss",
            "sass",
            "less",
            "xml",
            "xaml",
            "xsl",
            "xsd",
            "json",
            "jsonc",
            "yaml",
            "yml",
            "toml",
            "ini",
            "cfg",
            "conf",
            "config",
            "props",
            "targets",
            "sh",
            "bash",
            "zsh",
            "fish",
            "ps1",
            "psm1",
            "psd1",
            "bat",
            "cmd",
            "vbs",
            "ahk",
            "sql",
            "proto",
            "gradle",
            "cmake",
            "mk",
            "asm",
            "s",
            "v",
            "vhd1",
            "ino",
            "gd",
            "shader",
            "glsl",
            "hlsl",
            "wgsl",
            "lock",
            "gitignore",
            "gitattributes",
            "editorconfig",
            "dockerfile",
            "tf",
            "bicep",
            "pdb",
            "obj",
            "o",
            "a",
            "lib",
            "class",
            "pyc",
            "pyd",
            "rlib",
            "rmeta",
            "map",
            "resx",
        ],
    ),
    (
        6,
        &[
            "exe",
            "dll",
            "msi",
            "msix",
            "msixbundle",
            "appx",
            "appxbundle",
            "msu",
            "msp",
            "com",
            "scr",
            "cpl",
            "ocx",
            "ax",
            "lnk",
            "url",
            "appref-ms",
            "so",
            "dylib",
            "app",
            "node",
            "winmd",
        ],
    ),
    (
        7,
        &[
            "iso", "img", "vhd", "vhdx", "vmdk", "vdi", "qcow2", "wim", "esd", "swm", "dmg", "bin",
            "nrg", "mdf", "mds", "ova", "ovf", "avhdx", "hdd", "gho", "tib", "tibx", "vbk",
        ],
    ),
    (
        8,
        &[
            "db",
            "sqlite",
            "sqlite3",
            "mdb",
            "accdb",
            "ldf",
            "ndf",
            "bak",
            "dat",
            "dmp",
            "pst",
            "ost",
            "parquet",
            "feather",
            "arrow",
            "h5",
            "hdf5",
            "npy",
            "npz",
            "pkl",
            "pickle",
            "mat",
            "sav",
            "safetensors",
            "gguf",
            "ggml",
            "ckpt",
            "pt",
            "pth",
            "onnx",
            "pb",
            "tflite",
            "pak",
            "vpk",
            "wad",
            "uasset",
            "umap",
            "unity3d",
            "assets",
            "bundle",
            "rpf",
            "bsa",
            "ba2",
            "idx",
            "cache",
            "blob",
            "wal",
            "shm",
            "edb",
            "jrs",
            "chk",
            "nsf",
            "kdbx",
            "torrent",
        ],
    ),
    (
        9,
        &[
            "ttf", "otf", "ttc", "woff", "woff2", "fon", "eot", "pfb", "pfm",
        ],
    ),
    (
        10,
        &[
            "sys",
            "drv",
            "mui",
            "cat",
            "inf",
            "pnf",
            "etl",
            "evtx",
            "manifest",
            "mum",
            "nls",
            "tlb",
            "regtrans-ms",
            "blf",
            "sdb",
            "pri",
            "efi",
            "wer",
            "prefetch",
            "pf",
            "hiv",
            "theme",
            "msstyles",
            "admx",
            "adml",
            "mof",
            "tmp",
        ],
    ),
];

/// Every listed extension with its kind's name, for colouring single files the way Drive Atlas counts them.
pub fn table() -> impl Iterator<Item = (&'static str, &'static str)> {
    TABLE
        .iter()
        .flat_map(|(kind, exts)| exts.iter().map(move |e| (*e, KINDS[*kind as usize])))
}

/// The kind id of a lower-case extension (without the dot). `system_file`: Windows marks the file as a system file.
pub fn kind_of(ext: &str, system_file: bool) -> u8 {
    static MAP: once_cell::sync::Lazy<std::collections::HashMap<&'static str, u8>> =
        once_cell::sync::Lazy::new(|| {
            let mut m = std::collections::HashMap::new();
            for (kind, exts) in TABLE {
                for e in exts {
                    m.entry(*e).or_insert(kind);
                }
            }
            m
        });
    match MAP.get(ext) {
        Some(&k) => k,
        None if system_file => SYSTEM,
        None => OTHER,
    }
}

/// A name's extension as a fixed lower-case key, or all zeros for "no extension": names without a dot, names
/// that only start with one (`.gitignore`), and endings that are not a plain extension (over 12 bytes, or with
/// characters other than ASCII letters, digits, `-` and `_`).
pub fn ext_key(name: &str) -> [u8; 12] {
    let mut key = [0u8; 12];
    let Some((stem, ext)) = name.rsplit_once('.') else {
        return key;
    };
    if stem.is_empty() || ext.is_empty() || ext.len() > key.len() {
        return key;
    }
    for (slot, b) in key.iter_mut().zip(ext.bytes()) {
        if !(b.is_ascii_alphanumeric() || b == b'-' || b == b'_') {
            return [0u8; 12];
        }
        *slot = b.to_ascii_lowercase();
    }
    key
}

/// The extension a key stands for ("" for no extension).
pub fn key_str(key: &[u8; 12]) -> &str {
    let len = key.iter().position(|&b| b == 0).unwrap_or(key.len());
    std::str::from_utf8(&key[..len]).unwrap_or("")
}

/// The kind of a file name (its extension and the system mark), as Drive Atlas counts it.
pub fn kind_of_name(name: &str, system_file: bool) -> u8 {
    kind_of(key_str(&ext_key(name)), system_file)
}

/// The kind id a word names (plan H9: `kind:photos`, "largest of kind video"): a kind's own name, or a common word
/// for it (`photos`, `images`, `movies`, `audio`, `zip`, `programs`...). Case-insensitive; `None` when unknown.
pub fn kind_named(word: &str) -> Option<u8> {
    let w = word.trim().to_ascii_lowercase();
    let w = w.as_str();
    if let Some(k) = KINDS.iter().position(|k| *k == w) {
        return Some(k as u8);
    }
    Some(match w {
        "document" | "doc" | "docs" | "text" | "office" | "pdfs" => 0,
        "picture" | "photo" | "photos" | "image" | "images" | "pics" | "imgs" => 1,
        "videos" | "movie" | "movies" | "films" | "clips" => 2,
        "audio" | "songs" | "sound" | "sounds" => 3,
        "archive" | "zip" | "zips" | "compressed" => 4,
        "source" | "sources" | "programming" => 5,
        "app" | "programs" | "program" | "executables" => 6,
        "disk image" | "diskimages" | "disk-images" | "iso" | "isos" | "images-disk" => 7,
        "database" | "databases" | "models" => 8,
        "font" => 9,
        _ => return None,
    })
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn extensions_are_keyed_in_lower_case_and_odd_endings_have_none() {
        assert_eq!(key_str(&ext_key("Report.PDF")), "pdf");
        assert_eq!(key_str(&ext_key("archive.tar.gz")), "gz");
        assert_eq!(key_str(&ext_key(".gitignore")), "");
        assert_eq!(key_str(&ext_key("README")), "");
        assert_eq!(key_str(&ext_key("trailing.")), "");
        assert_eq!(key_str(&ext_key("v1.2 final")), "");
        assert_eq!(key_str(&ext_key("a.averyveryverylongending")), "");
        assert_eq!(key_str(&ext_key("caf\u{e9}.d\u{e9}j")), "");
    }

    #[test]
    fn kinds_come_from_the_extension_and_the_system_mark() {
        let name = |ext, system| KINDS[kind_of(ext, system) as usize];
        assert_eq!(name("docx", false), "documents");
        assert_eq!(name("heic", false), "pictures");
        assert_eq!(name("mkv", false), "video");
        assert_eq!(name("flac", false), "music");
        assert_eq!(name("7z", false), "archives");
        assert_eq!(name("rs", false), "code");
        assert_eq!(name("exe", false), "apps");
        assert_eq!(name("vhdx", false), "disk images");
        assert_eq!(name("gguf", false), "data");
        assert_eq!(name("ttf", false), "fonts");
        assert_eq!(name("sys", false), "system");
        assert_eq!(name("xyz", false), "other");
        assert_eq!(name("xyz", true), "system");
        assert_eq!(name("", false), "other");
        // A listed extension keeps its kind even on a system file.
        assert_eq!(name("dll", true), "apps");
    }

    #[test]
    fn kinds_are_named_by_their_own_name_or_a_common_word() {
        let named = |w| kind_named(w).map(|k| KINDS[k as usize]);
        assert_eq!(named("pictures"), Some("pictures"));
        assert_eq!(named("Photos"), Some("pictures"));
        assert_eq!(named("movies"), Some("video"));
        assert_eq!(named("disk images"), Some("disk images"));
        assert_eq!(named("other"), Some("other"));
        assert_eq!(named("system"), Some("system"));
        assert_eq!(named("spreadsheets-of-doom"), None);
        assert_eq!(
            KINDS[kind_of_name("IMG_0001.JPG", false) as usize],
            "pictures"
        );
        assert_eq!(KINDS[kind_of_name("README", false) as usize], "other");
    }

    #[test]
    fn the_table_gives_each_listed_extension_its_kind() {
        let all: Vec<_> = table().collect();
        assert!(all.contains(&("pdf", "documents")));
        assert!(all.contains(&("mp4", "video")));
        for (ext, kind) in &all {
            assert_eq!(KINDS[kind_of(ext, false) as usize], *kind, "{ext}");
        }
    }

    #[test]
    fn no_extension_is_listed_under_two_kinds() {
        let mut seen = std::collections::HashMap::new();
        for (kind, exts) in TABLE {
            for e in exts {
                if let Some(first) = seen.insert(*e, kind) {
                    panic!(
                        "{e} is listed under {} and {}",
                        KINDS[first as usize], KINDS[kind as usize]
                    );
                }
            }
        }
    }
}
