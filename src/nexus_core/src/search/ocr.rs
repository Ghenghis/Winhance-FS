//! On-device text recognition with the OCR engine built into Windows 10 and 11 (Windows.Media.Ocr): pictures and
//! scanned PDF pages (rendered with Windows.Data.Pdf). Nothing is sent anywhere. The language is the one the user
//! picked in the app (any OCR language installed on the PC, see [`languages`]) or, by default, the first language
//! of the user's Windows profile that has OCR installed (Settings > Time & language > Language).
//!
//! Plan D1, the newer engine: where this PC and this copy of Winhance-FS have Windows' AI text recognition
//! (`Microsoft.Windows.AI.Imaging.TextRecognizer`: a Copilot+ PC, the Setup install on Windows 11), pictures and
//! scanned pages are read with it instead, see [`super::ocr_ai`]; Windows.Media.Ocr is the fallback, also for a picture
//! the newer engine could not read. [`engine_name`] names the engine in use and [`engine_note`] why the newer one is
//! not used.

/// The text of each PDF page read with OCR, and why reading stopped early (pages read before it are kept).
pub type PdfPages = (Vec<(u32, String)>, Option<String>);

/// Why OCR cannot run: Windows has no OCR language for the user's languages (also the reason kept for a picture).
pub const NO_LANGUAGE: &str = "Windows has no OCR language installed for your languages";

/// The OCR engine built into Windows 10 and 11, used unless the newer one is available (plan D1).
pub const ENGINE: &str = "Windows OCR (Windows.Media.Ocr)";

/// The newer engine (plan D1), on Copilot+ PCs with the Setup install.
pub const AI_ENGINE: &str = "Windows AI text recognition (Microsoft.Windows.AI.Imaging)";

/// The engine that reads pictures and scans in this process.
pub fn engine_name() -> &'static str {
    if super::ocr_ai::status().is_ok() {
        AI_ENGINE
    } else {
        ENGINE
    }
}

/// Why the newer engine is not used (None when it is): "Windows AI text recognition not used: needs ...".
pub fn engine_note() -> Option<String> {
    super::ocr_ai::status()
        .err()
        .map(|why| format!("Windows AI text recognition not used: {}", why.reason()))
}

/// Resilience tests only (plan S4): `WINHANCE_OCR_LANGUAGES=none` makes the engine behave as on a PC where Windows
/// has no OCR language for the user, without uninstalling one. Read once per process.
#[cfg_attr(not(windows), allow(dead_code))]
fn languages_hidden() -> bool {
    static HIDDEN: std::sync::OnceLock<bool> = std::sync::OnceLock::new();
    *HIDDEN.get_or_init(|| {
        std::env::var("WINHANCE_OCR_LANGUAGES").is_ok_and(|v| v.trim().eq_ignore_ascii_case("none"))
    })
}

#[cfg(windows)]
mod imp {
    use super::PdfPages;
    use std::cell::RefCell;
    use std::path::Path;
    use windows::core::HSTRING;
    use windows::Data::Pdf::{PdfDocument, PdfPageRenderOptions};
    use windows::Globalization::Language;
    use windows::Graphics::Imaging::{
        BitmapAlphaMode, BitmapDecoder, BitmapInterpolationMode, BitmapPixelFormat,
        BitmapTransform, ColorManagementMode, ExifOrientationMode, SoftwareBitmap,
    };
    use windows::Media::Ocr::OcrEngine;
    use windows::Storage::StorageFile;
    use windows::Storage::Streams::{IRandomAccessStream, InMemoryRandomAccessStream};
    use windows::Win32::System::Com::CoIncrementMTAUsage;
    use windows::Win32::System::WinRT::{RoInitialize, RoUninitialize, RO_INIT_MULTITHREADED};

    /// Smallest picture read: icons and thumbnails hold no text worth finding.
    const MIN_SIDE: u32 = 48;

    /// This thread's WinRT state: whether it joined the multithreaded apartment (and so must leave it), and its
    /// OCR engine with the language asked for (None = the user's languages), released before the thread leaves.
    #[derive(Default)]
    struct ThreadWinRt {
        tried: bool,
        joined: bool,
        engine: Option<(Option<String>, OcrEngine)>,
    }

    impl Drop for ThreadWinRt {
        fn drop(&mut self) {
            self.engine = None;
            if self.joined {
                // SAFETY: balances the successful RoInitialize made on this same thread.
                unsafe { RoUninitialize() };
            }
        }
    }

    thread_local! {
        static WINRT: RefCell<ThreadWinRt> = RefCell::new(ThreadWinRt::default());
    }

    pub(crate) fn init_thread() {
        // The multithreaded apartment stays for the life of the process: otherwise the last thread in it that
        // leaves (a finished worker) tears it down, and WinRT objects the windows crate keeps for every thread
        // (the OCR engine's factory) point at nothing: the next call crashes.
        static KEEP_MTA: std::sync::Once = std::sync::Once::new();
        KEEP_MTA.call_once(|| {
            // SAFETY: plain call; the cookie is never released on purpose.
            let _ = unsafe { CoIncrementMTAUsage() };
        });
        WINRT.with(|w| {
            let mut w = w.borrow_mut();
            if !w.tried {
                w.tried = true;
                // SAFETY: plain WinRT initialization of the calling thread. "Already initialized" (S_FALSE) is a
                // success and is balanced too; a thread in another apartment mode fails here and is left alone.
                w.joined = unsafe { RoInitialize(RO_INIT_MULTITHREADED) }.is_ok();
            }
        });
    }

    /// The OCR engine for `language` ("de-DE"), or for the user's profile languages when None or when that language
    /// has no OCR installed (any more).
    fn engine(language: Option<&str>) -> Result<OcrEngine, String> {
        if super::languages_hidden() {
            return Err(super::NO_LANGUAGE.to_string());
        }
        init_thread();
        let key = language.map(str::to_owned);
        WINRT.with(|w| {
            if let Some((k, engine)) = w.borrow().engine.as_ref() {
                if *k == key {
                    return Ok(engine.clone());
                }
            }
            let engine = match language.and_then(by_language) {
                Some(engine) => engine,
                None => OcrEngine::TryCreateFromUserProfileLanguages()
                    .map_err(|_| super::NO_LANGUAGE.to_string())?,
            };
            w.borrow_mut().engine = Some((key, engine.clone()));
            Ok(engine)
        })
    }

    fn by_language(tag: &str) -> Option<OcrEngine> {
        let language = Language::CreateLanguage(&HSTRING::from(tag)).ok()?;
        if !OcrEngine::IsLanguageSupported(&language).unwrap_or(false) {
            return None;
        }
        OcrEngine::TryCreateFromLanguage(&language).ok()
    }

    /// The language the engine reads in for `language` (see [`engine`]), or None when OCR cannot run.
    pub fn resolve(language: Option<&str>) -> Option<String> {
        let engine = engine(language).ok()?;
        engine
            .RecognizerLanguage()
            .and_then(|l| l.LanguageTag())
            .ok()
            .map(|t| t.to_string_lossy())
    }

    fn err(what: &str, e: windows::core::Error) -> String {
        format!("{what}: {}", e.message())
    }

    /// Reads a picture: with the newer engine when it is there (plan D1), else (or when it fails on this picture)
    /// with Windows.Media.Ocr. `engine` is None when Windows.Media.Ocr has no language for the user.
    fn read(engine: Option<&OcrEngine>, bitmap: &SoftwareBitmap) -> Result<String, String> {
        if super::super::ocr_ai::status().is_ok() {
            match super::super::ocr_ai::recognize(bitmap) {
                Ok(text) => return Ok(text),
                Err(e) if engine.is_none() => return Err(e),
                Err(_) => {}
            }
        }
        recognize(
            engine.ok_or_else(|| super::NO_LANGUAGE.to_string())?,
            bitmap,
        )
    }

    /// The classic engine, when the newer one is used without it: None when Windows.Media.Ocr has no language.
    fn classic(language: Option<&str>) -> Result<Option<OcrEngine>, String> {
        match engine(language) {
            Ok(e) => Ok(Some(e)),
            Err(_) if super::super::ocr_ai::status().is_ok() => Ok(None),
            Err(e) => Err(e),
        }
    }

    fn recognize(engine: &OcrEngine, bitmap: &SoftwareBitmap) -> Result<String, String> {
        let result = engine
            .RecognizeAsync(bitmap)
            .and_then(|op| op.get())
            .map_err(|e| err("OCR failed", e))?;
        let mut text = String::new();
        if let Ok(lines) = result.Lines() {
            for line in lines {
                if let Ok(t) = line.Text() {
                    text.push_str(&t.to_string_lossy());
                    text.push('\n');
                }
            }
        }
        Ok(text)
    }

    /// Decodes a picture stream, scaled down to what the OCR engine accepts, upright as the camera saw it.
    fn decode(stream: &IRandomAccessStream) -> Result<Option<SoftwareBitmap>, String> {
        let decoder = BitmapDecoder::CreateAsync(stream)
            .and_then(|op| op.get())
            .map_err(|e| err("not a picture Windows can read", e))?;
        let (w, h) = (
            decoder.OrientedPixelWidth().unwrap_or(0),
            decoder.OrientedPixelHeight().unwrap_or(0),
        );
        if w < MIN_SIDE || h < MIN_SIDE {
            return Ok(None);
        }
        let max = OcrEngine::MaxImageDimension().unwrap_or(2600).max(MIN_SIDE);
        let transform = BitmapTransform::new().map_err(|e| err("OCR", e))?;
        let longest = w.max(h);
        if longest > max {
            // Scaling applies before orientation: give the stored (unrotated) sizes.
            let scale = max as f64 / longest as f64;
            let (pw, ph) = (
                decoder.PixelWidth().unwrap_or(w),
                decoder.PixelHeight().unwrap_or(h),
            );
            let _ = transform.SetScaledWidth(((pw as f64 * scale) as u32).max(1));
            let _ = transform.SetScaledHeight(((ph as f64 * scale) as u32).max(1));
            let _ = transform.SetInterpolationMode(BitmapInterpolationMode::Fant);
        }
        let bitmap = decoder
            .GetSoftwareBitmapTransformedAsync(
                BitmapPixelFormat::Bgra8,
                BitmapAlphaMode::Premultiplied,
                &transform,
                ExifOrientationMode::RespectExifOrientation,
                ColorManagementMode::DoNotColorManage,
            )
            .and_then(|op| op.get())
            .map_err(|e| err("the picture could not be decoded", e))?;
        Ok(Some(bitmap))
    }

    fn open(path: &Path) -> Result<StorageFile, String> {
        init_thread();
        let full = std::path::absolute(path).unwrap_or_else(|_| path.to_path_buf());
        StorageFile::GetFileFromPathAsync(&HSTRING::from(full.as_os_str()))
            .and_then(|op| op.get())
            .map_err(|e| err("the file could not be opened", e))
    }

    /// Opens a file for reading through WinRT on this thread (joined to the multithreaded apartment first); used by
    /// the picture fingerprints too (plan D10).
    pub(crate) fn open_read(path: &Path) -> Result<IRandomAccessStream, String> {
        let file = open(path)?;
        file.OpenReadAsync()
            .and_then(|op| op.get())
            .and_then(|s| windows::core::Interface::cast(&s))
            .map_err(|e| err("the file could not be read", e))
    }

    pub fn image_text(path: &Path, language: Option<&str>) -> Result<String, String> {
        let engine = classic(language)?;
        let file = open(path)?;
        let stream: IRandomAccessStream = file
            .OpenReadAsync()
            .and_then(|op| op.get())
            .and_then(|s| windows::core::Interface::cast(&s))
            .map_err(|e| err("the file could not be read", e))?;
        match decode(&stream)? {
            Some(bitmap) => read(engine.as_ref(), &bitmap),
            None => Ok(String::new()),
        }
    }

    /// Reads PDF pages with OCR: `pages` (0-based), or the first `max_pages` when None. Returns the text of each page
    /// read, and why reading stopped early when a page failed (the pages read before it are kept). An error means
    /// the PDF could not be opened at all.
    pub fn pdf_pages(
        path: &Path,
        pages: Option<&[u32]>,
        max_pages: u32,
        language: Option<&str>,
    ) -> Result<PdfPages, String> {
        let engine = classic(language)?;
        let file = open(path)?;
        let doc = PdfDocument::LoadFromFileAsync(&file)
            .and_then(|op| op.get())
            .map_err(|e| {
                if e.code().0 as u32 == 0x8007_052B {
                    "encrypted".to_string()
                } else {
                    err("Windows could not open the PDF", e)
                }
            })?;
        let count = doc.PageCount().unwrap_or(0);
        let wanted: Vec<u32> = match pages {
            Some(p) => p
                .iter()
                .copied()
                .filter(|&i| i < count)
                .take(max_pages as usize)
                .collect(),
            None => (0..count.min(max_pages)).collect(),
        };
        let target = OcrEngine::MaxImageDimension().unwrap_or(2600).min(2400);
        let mut read = Vec::new();
        for i in wanted {
            match page_text(engine.as_ref(), &doc, i, target) {
                Ok(text) => read.push((i, text)),
                Err(e) => return Ok((read, Some(format!("page {}: {e}", i + 1)))),
            }
        }
        Ok((read, None))
    }

    fn page_text(
        engine: Option<&OcrEngine>,
        doc: &PdfDocument,
        i: u32,
        target: u32,
    ) -> Result<String, String> {
        let page = doc.GetPage(i).map_err(|e| err("PDF page", e))?;
        let size = page.Size().map_err(|e| err("PDF page", e))?;
        let options = PdfPageRenderOptions::new().map_err(|e| err("PDF page", e))?;
        if size.Width > 0.0 && size.Height > 0.0 {
            // About 200 dots per inch for a letter page, never more than the OCR engine accepts.
            let scale = (target as f32 / size.Width.max(size.Height)).min(200.0 / 96.0);
            let _ = options.SetDestinationWidth((size.Width * scale) as u32);
            let _ = options.SetDestinationHeight((size.Height * scale) as u32);
        }
        let stream = InMemoryRandomAccessStream::new().map_err(|e| err("PDF page", e))?;
        page.RenderWithOptionsToStreamAsync(&stream, &options)
            .and_then(|op| op.get())
            .map_err(|e| err("the PDF page could not be drawn", e))?;
        let stream: IRandomAccessStream =
            windows::core::Interface::cast(&stream).map_err(|e| err("PDF page", e))?;
        match decode(&stream)? {
            Some(bitmap) => read(engine, &bitmap),
            None => Ok(String::new()),
        }
    }

    /// The OCR languages installed on this PC ("en-US", ...), empty when OCR cannot run.
    pub fn languages() -> Vec<String> {
        if super::languages_hidden() {
            return Vec::new();
        }
        init_thread();
        let Ok(list) = OcrEngine::AvailableRecognizerLanguages() else {
            return Vec::new();
        };
        list.into_iter()
            .filter_map(|l| l.LanguageTag().ok().map(|t| t.to_string_lossy()))
            .collect()
    }

    /// Whether OCR can run for this user (a language of the profile has OCR installed, or the newer engine is there).
    pub fn available() -> bool {
        engine(None).is_ok() || super::super::ocr_ai::status().is_ok()
    }
}

#[cfg(windows)]
pub(crate) use imp::open_read;
#[cfg(windows)]
pub use imp::{available, image_text, languages, pdf_pages, resolve};

/// Joins this thread to WinRT's multithreaded apartment (once), for the newer engine's calls (plan D1).
#[cfg(windows)]
pub(crate) fn init_winrt() {
    imp::init_thread();
}

#[cfg(not(windows))]
mod imp {
    use super::PdfPages;
    use std::path::Path;

    pub fn image_text(_path: &Path, _language: Option<&str>) -> Result<String, String> {
        Err("OCR needs Windows".into())
    }

    pub fn pdf_pages(
        _path: &Path,
        _pages: Option<&[u32]>,
        _max_pages: u32,
        _language: Option<&str>,
    ) -> Result<PdfPages, String> {
        Err("OCR needs Windows".into())
    }

    pub fn resolve(_language: Option<&str>) -> Option<String> {
        None
    }

    pub fn languages() -> Vec<String> {
        Vec::new()
    }

    pub fn available() -> bool {
        false
    }
}

#[cfg(not(windows))]
pub use imp::{available, image_text, languages, pdf_pages, resolve};

#[cfg(test)]
mod tests {
    /// Plan D1: a language picked in the app is the one the engine reads in. Needs an OCR language installed;
    /// passes without checking anything on a PC that has none.
    #[test]
    fn a_chosen_language_is_the_engine_language() {
        let installed = super::languages();
        if installed.is_empty() {
            eprintln!("skipped: no OCR language installed");
            return;
        }
        for tag in &installed {
            assert_eq!(
                super::resolve(Some(tag)).as_deref(),
                Some(tag.as_str()),
                "the engine reads in the language asked for"
            );
        }
        // No choice: the user's profile language, which is one of the installed ones.
        let default = super::resolve(None).expect("OCR runs");
        assert!(installed.contains(&default), "{default} in {installed:?}");
        // A language with no OCR installed falls back to the default.
        assert_eq!(
            super::resolve(Some("x-none")).as_deref(),
            Some(default.as_str())
        );
    }
}
