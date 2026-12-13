//! Plan D10: how a picture looks, as two 64-bit fingerprints (perceptual hashes), so copies that were resized or
//! saved again at another quality can be grouped although their bytes differ.
//!
//! The picture is decoded with Windows' own decoders (Windows.Graphics.Imaging: JPEG, PNG, GIF, BMP, TIFF, ICO,
//! JPEG XR, and WebP or HEIC where their Windows extensions are installed), upright as the camera saw it, scaled by
//! the decoder to 32 x 32 and turned grey (on white where it is transparent). From that:
//!
//! * dHash: the grey picture averaged down to 9 x 8; each bit says whether a cell is brighter than its right-hand
//!   neighbour.
//! * pHash: a 2-D DCT of the 32 x 32 grey picture; each bit says whether one of the 8 x 8 lowest frequencies is above
//!   their median (the DC term left out of the median).
//!
//! Two pictures look alike when both fingerprints differ in only a few bits (the app decides how few).

/// Side of the grey picture the fingerprints are made from.
pub const SIDE: usize = 32;

/// What is known about one picture.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub struct PictureHash {
    /// Width as shown (after the camera's rotation).
    pub width: u32,
    /// Height as shown.
    pub height: u32,
    pub dhash: u64,
    pub phash: u64,
}

/// The dHash of a 32 x 32 grey picture (row by row, 0 to 255).
pub fn dhash(grey: &[f64]) -> u64 {
    debug_assert_eq!(grey.len(), SIDE * SIDE);
    // Average down to 9 x 8 cells (each cell the source pixels it covers).
    let mut cells = [[0f64; 9]; 8];
    for (y, row) in cells.iter_mut().enumerate() {
        let (y0, y1) = (y * SIDE / 8, (y + 1) * SIDE / 8);
        for (x, cell) in row.iter_mut().enumerate() {
            let x0 = x * SIDE / 9;
            let x1 = ((x + 1) * SIDE / 9).max(x0 + 1);
            let mut sum = 0.0;
            let mut n = 0.0;
            for sy in y0..y1 {
                for sx in x0..x1 {
                    sum += grey[sy * SIDE + sx];
                    n += 1.0;
                }
            }
            *cell = sum / n;
        }
    }
    cells
        .iter()
        .flat_map(|row| row.windows(2))
        .fold(0u64, |bits, pair| {
            (bits << 1) | u64::from(pair[0] > pair[1])
        })
}

/// The pHash of a 32 x 32 grey picture (row by row, 0 to 255).
pub fn phash(grey: &[f64]) -> u64 {
    debug_assert_eq!(grey.len(), SIDE * SIDE);
    const LOW: usize = 8;
    let n = SIDE as f64;
    // cos((2x + 1) u pi / 2N) for the low frequencies only.
    let mut cos = [[0f64; SIDE]; LOW];
    for (u, row) in cos.iter_mut().enumerate() {
        for (x, c) in row.iter_mut().enumerate() {
            *c = (((2 * x + 1) as f64) * (u as f64) * std::f64::consts::PI / (2.0 * n)).cos();
        }
    }
    // Rows first (each row to its 8 low frequencies), then columns.
    let mut rows = vec![[0f64; LOW]; SIDE];
    for (y, out) in rows.iter_mut().enumerate() {
        for (u, o) in out.iter_mut().enumerate() {
            *o = (0..SIDE).map(|x| grey[y * SIDE + x] * cos[u][x]).sum();
        }
    }
    let mut low = [0f64; LOW * LOW];
    for v in 0..LOW {
        for u in 0..LOW {
            low[v * LOW + u] = (0..SIDE).map(|y| rows[y][u] * cos[v][y]).sum();
        }
    }
    let mut rest: Vec<f64> = low[1..].to_vec();
    rest.sort_by(f64::total_cmp);
    let median = (rest[rest.len() / 2 - 1] + rest[rest.len() / 2]) / 2.0;
    low.iter()
        .fold(0u64, |bits, &c| (bits << 1) | u64::from(c > median))
}

/// Grey (0 to 255) of straight-alpha BGRA pixels, on white where transparent.
pub fn grey_of_bgra(bgra: &[u8]) -> Vec<f64> {
    bgra.as_chunks::<4>()
        .0
        .iter()
        .map(|p| {
            let (b, g, r, a) = (p[0] as f64, p[1] as f64, p[2] as f64, p[3] as f64 / 255.0);
            let luma = 0.299 * r + 0.587 * g + 0.114 * b;
            luma * a + 255.0 * (1.0 - a)
        })
        .collect()
}

#[cfg(windows)]
mod imp {
    use super::{dhash, grey_of_bgra, phash, PictureHash, SIDE};
    use std::path::Path;
    use windows::Graphics::Imaging::{
        BitmapAlphaMode, BitmapDecoder, BitmapInterpolationMode, BitmapPixelFormat,
        BitmapTransform, ColorManagementMode, ExifOrientationMode,
    };

    fn err(what: &str, e: windows::core::Error) -> String {
        format!("{what}: {}", e.message())
    }

    /// Decodes the picture at `path` and makes its fingerprints.
    pub fn hash_file(path: &Path) -> Result<PictureHash, String> {
        let stream = crate::search::ocr::open_read(path)?;
        let decoder = BitmapDecoder::CreateAsync(&stream)
            .and_then(|op| op.get())
            .map_err(|e| err("not a picture Windows can read", e))?;
        let width = decoder.OrientedPixelWidth().unwrap_or(0);
        let height = decoder.OrientedPixelHeight().unwrap_or(0);
        if width == 0 || height == 0 {
            return Err("the picture has no size".into());
        }
        let transform =
            BitmapTransform::new().map_err(|e| err("the picture could not be read", e))?;
        transform
            .SetScaledWidth(SIDE as u32)
            .and_then(|_| transform.SetScaledHeight(SIDE as u32))
            .and_then(|_| transform.SetInterpolationMode(BitmapInterpolationMode::Fant))
            .map_err(|e| err("the picture could not be scaled", e))?;
        let pixels = decoder
            .GetPixelDataTransformedAsync(
                BitmapPixelFormat::Bgra8,
                BitmapAlphaMode::Straight,
                &transform,
                ExifOrientationMode::RespectExifOrientation,
                ColorManagementMode::ColorManageToSRgb,
            )
            .and_then(|op| op.get())
            .and_then(|p| p.DetachPixelData())
            .map_err(|e| err("the picture could not be decoded", e))?;
        if pixels.len() != SIDE * SIDE * 4 {
            return Err("the picture could not be decoded".into());
        }
        let grey = grey_of_bgra(&pixels);
        Ok(PictureHash {
            width,
            height,
            dhash: dhash(&grey),
            phash: phash(&grey),
        })
    }
}

#[cfg(not(windows))]
mod imp {
    use super::PictureHash;
    use std::path::Path;

    pub fn hash_file(_path: &Path) -> Result<PictureHash, String> {
        Err("picture fingerprints need Windows".into())
    }
}

pub use imp::hash_file;

#[cfg(test)]
mod tests {
    use super::*;

    fn picture(f: impl Fn(usize, usize) -> f64) -> Vec<f64> {
        (0..SIDE * SIDE).map(|i| f(i % SIDE, i / SIDE)).collect()
    }

    #[test]
    fn a_slightly_brighter_copy_keeps_its_fingerprints() {
        let a = picture(|x, y| ((x * 7 + y * 3) % 32) as f64 * 8.0);
        let b: Vec<f64> = a.iter().map(|v| (v * 0.95 + 4.0).min(255.0)).collect();
        assert!((dhash(&a) ^ dhash(&b)).count_ones() <= 4);
        assert!((phash(&a) ^ phash(&b)).count_ones() <= 4);
    }

    #[test]
    fn different_pictures_have_different_fingerprints() {
        let a = picture(|x, _| x as f64 * 8.0);
        let b = picture(|_, y| y as f64 * 8.0);
        assert!((phash(&a) ^ phash(&b)).count_ones() > 16);
        let c = picture(|x, y| if (x / 8 + y / 8) % 2 == 0 { 255.0 } else { 0.0 });
        assert!((dhash(&a) ^ dhash(&c)).count_ones() > 16);
    }

    #[test]
    fn transparent_pixels_count_as_white() {
        assert_eq!(grey_of_bgra(&[0, 0, 0, 0]), vec![255.0]);
        assert_eq!(grey_of_bgra(&[0, 0, 0, 255]), vec![0.0]);
    }
}
