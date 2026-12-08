//! On-device text recognition with the OCR engine built into Windows 10 and 11 (Windows.Media.Ocr): pictures and
//! scanned PDF pages (rendered with Windows.Data.Pdf). Nothing is sent anywhere. The languages are those of the
//! user's Windows profile that have OCR installed (Settings > Time & language > Language).

/// The text of each PDF page read with OCR, and why reading stopped early (pages read before it are kept).
pub type PdfPages = (Vec<(u32, String)>, Option<String>);

/// Why OCR cannot run: Windows has no OCR language for the user's languages (also the reason kept for a picture).
pub const NO_LANGUAGE: &str = "Windows has no OCR language installed for your languages";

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
    use windows::Graphics::Imaging::{
        BitmapAlphaMode, BitmapDecoder, BitmapInterpolationMode, BitmapPixelFormat,
        BitmapTransform, ColorManagementMode, ExifOrientationMode, SoftwareBitmap,
    };
    use windows::Media::Ocr::OcrEngine;
    use windows::Storage::StorageFile;
    use windows::Storage::Streams::{IRandomAccessStream, InMemoryRandomAccessStream};
    use windows::Win32::System::WinRT::{RoInitialize, RoUninitialize, RO_INIT_MULTITHREADED};

    /// Smallest picture read: icons and thumbnails hold no text worth finding.
    const MIN_SIDE: u32 = 48;

    /// This thread's WinRT state: whether it joined the multithreaded apartment (and so must leave it), and its
    /// OCR engine, released before the thread leaves.
    #[derive(Default)]
    struct ThreadWinRt {
        tried: bool,
        joined: bool,
        engine: Option<OcrEngine>,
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

    fn init_thread() {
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

    fn engine() -> Result<OcrEngine, String> {
        if super::languages_hidden() {
            return Err(super::NO_LANGUAGE.to_string());
        }
        init_thread();
        WINRT.with(|w| {
            if let Some(engine) = w.borrow().engine.as_ref() {
                return Ok(engine.clone());
            }
            let engine = OcrEngine::TryCreateFromUserProfileLanguages()
                .map_err(|_| super::NO_LANGUAGE.to_string())?;
            w.borrow_mut().engine = Some(engine.clone());
            Ok(engine)
        })
    }

    fn err(what: &str, e: windows::core::Error) -> String {
        format!("{what}: {}", e.message())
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

    pub fn image_text(path: &Path) -> Result<String, String> {
        let engine = engine()?;
        let file = open(path)?;
        let stream: IRandomAccessStream = file
            .OpenReadAsync()
            .and_then(|op| op.get())
            .and_then(|s| windows::core::Interface::cast(&s))
            .map_err(|e| err("the file could not be read", e))?;
        match decode(&stream)? {
            Some(bitmap) => recognize(&engine, &bitmap),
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
    ) -> Result<PdfPages, String> {
        let engine = engine()?;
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
            match page_text(&engine, &doc, i, target) {
                Ok(text) => read.push((i, text)),
                Err(e) => return Ok((read, Some(format!("page {}: {e}", i + 1)))),
            }
        }
        Ok((read, None))
    }

    fn page_text(
        engine: &OcrEngine,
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
            Some(bitmap) => recognize(engine, &bitmap),
            None => Ok(String::new()),
        }
    }

    /// The OCR languages Windows has for this user ("en-US", ...), empty when OCR cannot run.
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

    /// Whether OCR can run for this user (a language of the profile has OCR installed).
    pub fn available() -> bool {
        engine().is_ok()
    }
}

#[cfg(windows)]
pub use imp::{available, image_text, languages, pdf_pages};

#[cfg(not(windows))]
mod imp {
    use super::PdfPages;
    use std::path::Path;

    pub fn image_text(_path: &Path) -> Result<String, String> {
        Err("OCR needs Windows".into())
    }

    pub fn pdf_pages(
        _path: &Path,
        _pages: Option<&[u32]>,
        _max_pages: u32,
    ) -> Result<PdfPages, String> {
        Err("OCR needs Windows".into())
    }

    pub fn languages() -> Vec<String> {
        Vec::new()
    }

    pub fn available() -> bool {
        false
    }
}

#[cfg(not(windows))]
pub use imp::{available, image_text, languages, pdf_pages};
