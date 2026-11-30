//! On-device text recognition with the OCR engine built into Windows 10 and 11 (Windows.Media.Ocr): pictures and
//! scanned PDF pages (rendered with Windows.Data.Pdf). Nothing is sent anywhere. The languages are those of the
//! user's Windows profile that have OCR installed (Settings > Time & language > Language).

#[cfg(windows)]
mod imp {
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
    use windows::Win32::System::WinRT::{RoInitialize, RO_INIT_MULTITHREADED};

    /// Smallest picture read: icons and thumbnails hold no text worth finding.
    const MIN_SIDE: u32 = 48;

    thread_local! {
        static ENGINE: RefCell<Option<OcrEngine>> = const { RefCell::new(None) };
    }

    fn init_thread() {
        // Each worker thread joins the multithreaded apartment once; "already initialized" is fine.
        thread_local! { static DONE: std::cell::Cell<bool> = const { std::cell::Cell::new(false) }; }
        DONE.with(|d| {
            if !d.get() {
                // SAFETY: plain COM/WinRT initialization of the calling thread.
                let _ = unsafe { RoInitialize(RO_INIT_MULTITHREADED) };
                d.set(true);
            }
        });
    }

    fn engine() -> Result<OcrEngine, String> {
        init_thread();
        ENGINE.with(|e| {
            if let Some(engine) = e.borrow().as_ref() {
                return Ok(engine.clone());
            }
            let engine = OcrEngine::TryCreateFromUserProfileLanguages().map_err(|_| {
                "Windows has no OCR language installed for your languages".to_string()
            })?;
            *e.borrow_mut() = Some(engine.clone());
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

    pub fn pdf_text(path: &Path, max_pages: u32) -> Result<String, String> {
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
        let pages = doc.PageCount().unwrap_or(0).min(max_pages);
        let target = OcrEngine::MaxImageDimension().unwrap_or(2600).min(2400);
        let mut text = String::new();
        for i in 0..pages {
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
            if let Some(bitmap) = decode(&stream)? {
                text.push_str(&recognize(&engine, &bitmap)?);
                text.push('\n');
            }
        }
        Ok(text)
    }

    /// The OCR languages Windows has for this user ("en-US", ...), empty when OCR cannot run.
    pub fn languages() -> Vec<String> {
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
pub use imp::{available, image_text, languages, pdf_text};

#[cfg(not(windows))]
mod imp {
    use std::path::Path;

    pub fn image_text(_path: &Path) -> Result<String, String> {
        Err("OCR needs Windows".into())
    }

    pub fn pdf_text(_path: &Path, _max_pages: u32) -> Result<String, String> {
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
pub use imp::{available, image_text, languages, pdf_text};
