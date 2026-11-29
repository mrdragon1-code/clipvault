//! Clipboard image decoding, PNG re-encoding and thumbnails.

use image::codecs::bmp::BmpDecoder;
use image::codecs::png::{CompressionType, FilterType, PngEncoder};
use image::{DynamicImage, ImageEncoder, RgbaImage};
use std::io::Cursor;

pub const THUMB_MAX: u32 = 256;
/// Hard cap on decoded pixels (about 200 MB RGBA) so a hostile bitmap cannot exhaust memory.
pub const MAX_PIXELS: u64 = 50_000_000;
/// Inputs larger than an uncompressed bitmap at the pixel cap are rejected before decoding.
pub const MAX_INPUT_BYTES: u64 = MAX_PIXELS * 4 + 4096;

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
#[repr(i32)]
pub enum ImageFormat {
    /// CF_DIB / CF_DIBV5 content: BITMAPINFOHEADER (or V5) + optional masks/palette + bits.
    Dib = 1,
    Png = 2,
}

pub struct Processed {
    pub png: Vec<u8>,
    pub thumb: Vec<u8>,
    pub width: u32,
    pub height: u32,
    pub hash: [u8; 32],
}

#[derive(Debug, PartialEq, Eq)]
pub enum ImageError {
    Invalid,
    TooLarge,
}

pub fn process(bytes: &[u8], format: ImageFormat) -> Result<Processed, ImageError> {
    let img = decode(bytes, format)?;
    let rgba: RgbaImage = img.into_rgba8();
    let (width, height) = rgba.dimensions();
    let mut hasher = blake3::Hasher::new();
    hasher.update(&width.to_le_bytes());
    hasher.update(&height.to_le_bytes());
    hasher.update(rgba.as_raw());
    let hash = *hasher.finalize().as_bytes();

    let png = encode_png(&rgba, CompressionType::Fast)?;
    let thumb_img = if width > THUMB_MAX || height > THUMB_MAX {
        image::imageops::thumbnail(&rgba, fit(width, height).0, fit(width, height).1)
    } else {
        rgba.clone()
    };
    let thumb = encode_png(&thumb_img, CompressionType::Default)?;
    Ok(Processed { png, thumb, width, height, hash })
}

fn fit(w: u32, h: u32) -> (u32, u32) {
    if w >= h {
        (THUMB_MAX, (u64::from(h) * u64::from(THUMB_MAX) / u64::from(w)).max(1) as u32)
    } else {
        ((u64::from(w) * u64::from(THUMB_MAX) / u64::from(h)).max(1) as u32, THUMB_MAX)
    }
}

fn decode(bytes: &[u8], format: ImageFormat) -> Result<DynamicImage, ImageError> {
    let check = |w: u32, h: u32| {
        if w == 0 || h == 0 {
            Err(ImageError::Invalid)
        } else if u64::from(w) * u64::from(h) > MAX_PIXELS {
            Err(ImageError::TooLarge)
        } else {
            Ok(())
        }
    };
    match format {
        ImageFormat::Png => {
            let dec = image::codecs::png::PngDecoder::new(Cursor::new(bytes)).map_err(|_| ImageError::Invalid)?;
            let (w, h) = image::ImageDecoder::dimensions(&dec);
            check(w, h)?;
            DynamicImage::from_decoder(dec).map_err(|_| ImageError::Invalid)
        }
        ImageFormat::Dib => {
            let mut cur = Cursor::new(bytes);
            let dec = BmpDecoder::new_without_file_header(&mut cur).map_err(|_| ImageError::Invalid)?;
            let (w, h) = image::ImageDecoder::dimensions(&dec);
            check(w, h)?;
            let img = DynamicImage::from_decoder(dec).map_err(|_| ImageError::Invalid)?;
            Ok(fix_dib_alpha(img))
        }
    }
}

/// Many apps put 32-bit DIBs on the clipboard with an all-zero alpha channel; treat those as opaque.
fn fix_dib_alpha(img: DynamicImage) -> DynamicImage {
    match img {
        DynamicImage::ImageRgba8(mut buf) => {
            if buf.pixels().all(|p| p.0[3] == 0) {
                for p in buf.pixels_mut() {
                    p.0[3] = 255;
                }
            }
            DynamicImage::ImageRgba8(buf)
        }
        other => other,
    }
}

/// Stored PNG to a 32-bit bottom-up CF_DIB (BITMAPINFOHEADER + BGRA rows) for pasting into apps without PNG support.
pub fn png_to_dib(png: &[u8]) -> Result<Vec<u8>, ImageError> {
    let img = image::load_from_memory_with_format(png, image::ImageFormat::Png)
        .map_err(|_| ImageError::Invalid)?
        .into_rgba8();
    let (w, h) = img.dimensions();
    let row = w as usize * 4;
    let mut out = Vec::with_capacity(40 + row * h as usize);
    out.extend_from_slice(&40u32.to_le_bytes());
    out.extend_from_slice(&(w as i32).to_le_bytes());
    out.extend_from_slice(&(h as i32).to_le_bytes());
    out.extend_from_slice(&1u16.to_le_bytes());
    out.extend_from_slice(&32u16.to_le_bytes());
    out.extend_from_slice(&0u32.to_le_bytes()); // BI_RGB
    out.extend_from_slice(&((row * h as usize) as u32).to_le_bytes());
    out.extend_from_slice(&[0u8; 16]);
    for y in (0..h as usize).rev() {
        for px in img.as_raw()[y * row..(y + 1) * row].chunks_exact(4) {
            out.extend_from_slice(&[px[2], px[1], px[0], px[3]]);
        }
    }
    Ok(out)
}

fn encode_png(img: &RgbaImage, c: CompressionType) -> Result<Vec<u8>, ImageError> {
    let mut out = Vec::new();
    PngEncoder::new_with_quality(&mut out, c, FilterType::Adaptive)
        .write_image(img.as_raw(), img.width(), img.height(), image::ExtendedColorType::Rgba8)
        .map_err(|_| ImageError::Invalid)?;
    Ok(out)
}

#[cfg(test)]
pub(crate) mod tests {
    use super::*;

    /// 32-bit bottom-up DIB (BITMAPINFOHEADER, BI_RGB) with zero alpha, as Windows apps often produce.
    pub fn dib(w: u32, h: u32, bgr: [u8; 3]) -> Vec<u8> {
        let mut v = Vec::new();
        v.extend_from_slice(&40u32.to_le_bytes());
        v.extend_from_slice(&(w as i32).to_le_bytes());
        v.extend_from_slice(&(h as i32).to_le_bytes());
        v.extend_from_slice(&1u16.to_le_bytes());
        v.extend_from_slice(&32u16.to_le_bytes());
        v.extend_from_slice(&0u32.to_le_bytes()); // BI_RGB
        v.extend_from_slice(&(w * h * 4).to_le_bytes());
        v.extend_from_slice(&[0; 16]);
        for _ in 0..w * h {
            v.extend_from_slice(&[bgr[0], bgr[1], bgr[2], 0]);
        }
        v
    }

    #[test]
    fn dib_roundtrip_and_thumbnail() {
        let p = process(&dib(600, 300, [0, 0, 255]), ImageFormat::Dib).unwrap();
        assert_eq!((p.width, p.height), (600, 300));
        let back = image::load_from_memory(&p.png).unwrap().into_rgba8();
        assert_eq!(back.get_pixel(10, 10).0, [255, 0, 0, 255]); // red, made opaque
        let t = image::load_from_memory(&p.thumb).unwrap();
        assert_eq!((t.width(), t.height()), (256, 128));
    }

    #[test]
    fn png_input_and_same_hash() {
        let a = process(&dib(20, 20, [1, 2, 3]), ImageFormat::Dib).unwrap();
        let b = process(&a.png, ImageFormat::Png).unwrap();
        assert_eq!(a.hash, b.hash);
    }

    #[test]
    fn png_to_dib_roundtrip() {
        let a = process(&dib(3, 2, [10, 20, 30]), ImageFormat::Dib).unwrap();
        let d = png_to_dib(&a.png).unwrap();
        assert_eq!(d.len(), 40 + 3 * 2 * 4);
        let b = process(&d, ImageFormat::Dib).unwrap();
        assert_eq!(a.hash, b.hash);
    }

    #[test]
    fn garbage_is_rejected() {
        assert!(process(b"not an image", ImageFormat::Png).is_err());
        assert!(process(&[0u8; 8], ImageFormat::Dib).is_err());
    }
}
