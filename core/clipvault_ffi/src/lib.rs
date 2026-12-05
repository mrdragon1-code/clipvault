//! C ABI over `clipvault_core`.
//!
//! Rules: every function returns an `i32` status (0 = ok, negative = error) and writes results to out
//! parameters. Strings are UTF-8 `ptr + len` without NUL. Buffers returned in `CvBuf` are owned by Rust
//! and must be released with `cv_buf_free`. No panic crosses the boundary. Errors never carry content.

#![allow(clippy::missing_safety_doc)]

use clipvault_core::db::{Db, DbError};
use clipvault_core::imaging::{self, ImageFormat};
use clipvault_core::model::{Expiry, IngestOutcome, Tab};
use clipvault_core::sensitive;
use clipvault_core::settings::{RetentionConfig, Settings};
use std::panic::{catch_unwind, AssertUnwindSafe};
use std::path::PathBuf;
use std::sync::Mutex;

/// Bumped on every breaking change of this ABI; the C# side refuses to run on a mismatch.
pub const CV_ABI_VERSION: u32 = 2;

pub const CV_OK: i32 = 0;
pub const CV_ERR_INVALID_ARG: i32 = -1;
pub const CV_ERR_UTF8: i32 = -2;
pub const CV_ERR_WRONG_KEY: i32 = -3;
pub const CV_ERR_IO: i32 = -4;
pub const CV_ERR_NOT_FOUND: i32 = -5;
pub const CV_ERR_INTERNAL: i32 = -6;
pub const CV_ERR_PANIC: i32 = -7;
pub const CV_ERR_JSON: i32 = -8;

pub const CV_INGEST_STORED: i32 = 0;
pub const CV_INGEST_DUPLICATE: i32 = 1;
pub const CV_INGEST_FILTERED: i32 = 2;
pub const CV_INGEST_EXCLUDED_APP: i32 = 3;
pub const CV_INGEST_CATEGORY_DISABLED: i32 = 4;
pub const CV_INGEST_TOO_LARGE: i32 = 5;
pub const CV_INGEST_EMPTY: i32 = 6;

#[repr(C)]
pub struct CvBuf {
    pub ptr: *mut u8,
    pub len: usize,
    pub cap: usize,
}

#[repr(C)]
pub struct CvIngestResult {
    /// One of `CV_INGEST_*`.
    pub status: i32,
    /// For `CV_INGEST_FILTERED`: the secret kind (1 password, 2 token, 3 api key, 4 card, 5 iban).
    pub detail: i32,
    /// Item id for stored or duplicate, otherwise 0.
    pub id: i64,
}

/// Opaque handle.
pub struct CvDb(Mutex<Db>);

fn err_code(e: DbError) -> i32 {
    match e {
        DbError::WrongKeyOrCorrupt => CV_ERR_WRONG_KEY,
        DbError::Io => CV_ERR_IO,
        DbError::NotFound => CV_ERR_NOT_FOUND,
        DbError::InvalidArgument => CV_ERR_INVALID_ARG,
        DbError::Internal => CV_ERR_INTERNAL,
    }
}

fn guard(f: impl FnOnce() -> Result<(), i32>) -> i32 {
    match catch_unwind(AssertUnwindSafe(f)) {
        Ok(Ok(())) => CV_OK,
        Ok(Err(code)) => code,
        Err(_) => CV_ERR_PANIC,
    }
}

unsafe fn bytes<'a>(ptr: *const u8, len: usize) -> Result<&'a [u8], i32> {
    if len == 0 {
        return Ok(&[]);
    }
    if ptr.is_null() || len > isize::MAX as usize {
        return Err(CV_ERR_INVALID_ARG);
    }
    Ok(unsafe { std::slice::from_raw_parts(ptr, len) })
}

unsafe fn text<'a>(ptr: *const u8, len: usize) -> Result<&'a str, i32> {
    std::str::from_utf8(unsafe { bytes(ptr, len)? }).map_err(|_| CV_ERR_UTF8)
}

/// Null pointer or empty string means "unknown".
unsafe fn opt_text<'a>(ptr: *const u8, len: usize) -> Result<Option<&'a str>, i32> {
    if ptr.is_null() || len == 0 {
        return Ok(None);
    }
    unsafe { text(ptr, len) }.map(Some)
}

unsafe fn with_db<T>(db: *const CvDb, f: impl FnOnce(&mut Db) -> Result<T, DbError>) -> Result<T, i32> {
    let h = unsafe { db.as_ref() }.ok_or(CV_ERR_INVALID_ARG)?;
    // A panic while locked leaves SQLite consistent (transactions roll back on drop), so recover.
    let mut g = h.0.lock().unwrap_or_else(|p| p.into_inner());
    f(&mut g).map_err(err_code)
}

unsafe fn out<T>(p: *mut T) -> Result<&'static mut T, i32> {
    unsafe { p.as_mut() }.ok_or(CV_ERR_INVALID_ARG)
}

fn into_buf(mut v: Vec<u8>) -> CvBuf {
    let b = CvBuf { ptr: v.as_mut_ptr(), len: v.len(), cap: v.capacity() };
    std::mem::forget(v);
    b
}

fn write_ingest(o: IngestOutcome, r: &mut CvIngestResult) {
    let (status, detail, id) = match o {
        IngestOutcome::Stored(id) => (CV_INGEST_STORED, 0, id),
        IngestOutcome::Duplicate(id) => (CV_INGEST_DUPLICATE, 0, id),
        IngestOutcome::Filtered(k) => (CV_INGEST_FILTERED, k as i32, 0),
        IngestOutcome::ExcludedApp => (CV_INGEST_EXCLUDED_APP, 0, 0),
        IngestOutcome::CategoryDisabled => (CV_INGEST_CATEGORY_DISABLED, 0, 0),
        IngestOutcome::TooLarge => (CV_INGEST_TOO_LARGE, 0, 0),
        IngestOutcome::Empty => (CV_INGEST_EMPTY, 0, 0),
    };
    *r = CvIngestResult { status, detail, id };
}

#[unsafe(no_mangle)]
pub extern "C" fn cv_abi_version() -> u32 {
    CV_ABI_VERSION
}

/// Releases a buffer returned by this library. Safe to call with a zeroed buffer.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn cv_buf_free(buf: CvBuf) {
    if !buf.ptr.is_null() {
        let _ = catch_unwind(|| drop(unsafe { Vec::from_raw_parts(buf.ptr, buf.len, buf.cap) }));
    }
}

#[unsafe(no_mangle)]
pub unsafe extern "C" fn cv_open(path: *const u8, path_len: usize, key: *const u8, key_len: usize, out_db: *mut *mut CvDb) -> i32 {
    guard(|| {
        let out_db = unsafe { out(out_db)? };
        *out_db = std::ptr::null_mut();
        let path = PathBuf::from(unsafe { text(path, path_len)? });
        let key = unsafe { bytes(key, key_len)? };
        let db = Db::open(&path, key).map_err(err_code)?;
        *out_db = Box::into_raw(Box::new(CvDb(Mutex::new(db))));
        Ok(())
    })
}

#[unsafe(no_mangle)]
pub unsafe extern "C" fn cv_close(db: *mut CvDb) {
    if !db.is_null() {
        let _ = catch_unwind(AssertUnwindSafe(|| drop(unsafe { Box::from_raw(db) })));
    }
}

#[unsafe(no_mangle)]
pub unsafe extern "C" fn cv_ingest_text(
    db: *const CvDb, txt: *const u8, txt_len: usize, app: *const u8, app_len: usize, now_ms: i64,
    result: *mut CvIngestResult,
) -> i32 {
    guard(|| {
        let r = unsafe { out(result)? };
        let (t, a) = unsafe { (text(txt, txt_len)?, opt_text(app, app_len)?) };
        let o = unsafe { with_db(db, |d| d.ingest_text(t, a, now_ms))? };
        write_ingest(o, r);
        Ok(())
    })
}

/// `format`: 1 = DIB (CF_DIB/CF_DIBV5 bytes), 2 = PNG.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn cv_ingest_image(
    db: *const CvDb, data: *const u8, data_len: usize, format: i32, app: *const u8, app_len: usize, now_ms: i64,
    result: *mut CvIngestResult,
) -> i32 {
    guard(|| {
        let r = unsafe { out(result)? };
        let fmt = match format {
            1 => ImageFormat::Dib,
            2 => ImageFormat::Png,
            _ => return Err(CV_ERR_INVALID_ARG),
        };
        let (b, a) = unsafe { (bytes(data, data_len)?, opt_text(app, app_len)?) };
        // Decoding a big screenshot takes a while; do it without the lock so queries stay instant.
        if let Some(o) = unsafe { with_db(db, |d| Ok(d.image_precheck(b, a)))? } {
            write_ingest(o, r);
            return Ok(());
        }
        let o = match clipvault_core::db::process_image(b, fmt).map_err(err_code)? {
            Ok(p) => unsafe { with_db(db, |d| d.store_image(&p, a, now_ms))? },
            Err(o) => o,
        };
        write_ingest(o, r);
        Ok(())
    })
}

/// `paths`: UTF-8, one path per line.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn cv_ingest_files(
    db: *const CvDb, paths: *const u8, paths_len: usize, app: *const u8, app_len: usize, now_ms: i64,
    result: *mut CvIngestResult,
) -> i32 {
    guard(|| {
        let r = unsafe { out(result)? };
        let (p, a) = unsafe { (text(paths, paths_len)?, opt_text(app, app_len)?) };
        let list: Vec<&str> = p.lines().collect();
        let o = unsafe { with_db(db, |d| d.ingest_files(&list, a, now_ms))? };
        write_ingest(o, r);
        Ok(())
    })
}

/// Writes a JSON `{ items: [...], total }` page. `tab`: 0 all, 1 text, 2 images, 3 videos, 4 files, 5 notes.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn cv_query(
    db: *const CvDb, q: *const u8, q_len: usize, tab: i32, offset: u32, limit: u32, now_ms: i64, tz_offset_min: i32,
    out_json: *mut CvBuf,
) -> i32 {
    guard(|| {
        let o = unsafe { out(out_json)? };
        let q = unsafe { text(q, q_len)? };
        let tab = Tab::from_i32(tab).ok_or(CV_ERR_INVALID_ARG)?;
        let page = unsafe { with_db(db, |d| d.query(q, tab, offset, limit, now_ms, tz_offset_min))? };
        *o = into_buf(serde_json::to_vec(&page).map_err(|_| CV_ERR_INTERNAL)?);
        Ok(())
    })
}

/// Full text, or newline-separated paths for files and videos. `out_kind` receives the item kind.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn cv_get_content(db: *const CvDb, id: i64, out_kind: *mut i32, out_text: *mut CvBuf) -> i32 {
    guard(|| {
        let (k, o) = unsafe { (out(out_kind)?, out(out_text)?) };
        let (kind, content) = unsafe { with_db(db, |d| d.content(id))? };
        *k = kind as i32;
        *o = into_buf(content.into_bytes());
        Ok(())
    })
}

/// PNG thumbnail (max 256 px).
#[unsafe(no_mangle)]
pub unsafe extern "C" fn cv_get_thumb(db: *const CvDb, id: i64, out_png: *mut CvBuf) -> i32 {
    guard(|| {
        let o = unsafe { out(out_png)? };
        *o = into_buf(unsafe { with_db(db, |d| d.thumb(id))? });
        Ok(())
    })
}

/// Full-size image. `format`: 1 = CF_DIB bytes, 2 = PNG.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn cv_get_image(db: *const CvDb, id: i64, format: i32, out_data: *mut CvBuf) -> i32 {
    guard(|| {
        let o = unsafe { out(out_data)? };
        if !(1..=2).contains(&format) {
            return Err(CV_ERR_INVALID_ARG);
        }
        let png = unsafe { with_db(db, |d| d.image(id))? };
        let data = if format == 1 { imaging::png_to_dib(&png).map_err(|_| CV_ERR_INTERNAL)? } else { png };
        *o = into_buf(data);
        Ok(())
    })
}

#[unsafe(no_mangle)]
pub unsafe extern "C" fn cv_set_pinned(db: *const CvDb, id: i64, pinned: bool, now_ms: i64) -> i32 {
    guard(|| unsafe { with_db(db, |d| d.set_pinned(id, pinned, now_ms)) })
}

#[unsafe(no_mangle)]
pub unsafe extern "C" fn cv_touch(db: *const CvDb, id: i64, now_ms: i64) -> i32 {
    guard(|| unsafe { with_db(db, |d| d.touch(id, now_ms)) })
}

#[unsafe(no_mangle)]
pub unsafe extern "C" fn cv_delete(db: *const CvDb, id: i64) -> i32 {
    guard(|| unsafe { with_db(db, |d| d.delete(id)) })
}

/// `expiry`: -1 follow the category rule, 0 keep until deleted, positive delete at that instant (Unix ms).
#[unsafe(no_mangle)]
pub unsafe extern "C" fn cv_set_expiry(db: *const CvDb, id: i64, expiry: i64, now_ms: i64) -> i32 {
    guard(|| {
        let e = Expiry::from_i64(expiry).ok_or(CV_ERR_INVALID_ARG)?;
        unsafe { with_db(db, |d| d.set_expiry(id, e, now_ms)) }
    })
}

/// Writes JSON `{ items, counted, bytes }` for what is visible at `now_ms`.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn cv_stats(db: *const CvDb, now_ms: i64, out_json: *mut CvBuf) -> i32 {
    guard(|| {
        let o = unsafe { out(out_json)? };
        let s = unsafe { with_db(db, |d| d.stats(now_ms))? };
        *o = into_buf(serde_json::to_vec(&s).map_err(|_| CV_ERR_INTERNAL)?);
        Ok(())
    })
}

/// `json`: a retention object. Writes how many visible items it would delete; deletes nothing.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn cv_preview_retention(
    db: *const CvDb, json: *const u8, json_len: usize, now_ms: i64, out_count: *mut u64,
) -> i32 {
    guard(|| {
        let o = unsafe { out(out_count)? };
        let j = unsafe { text(json, json_len)? };
        let r: RetentionConfig = serde_json::from_str(j).map_err(|_| CV_ERR_JSON)?;
        *o = unsafe { with_db(db, |d| d.preview_retention(&r, now_ms))? };
        Ok(())
    })
}

/// Writes the shipped list of sensitive apps as JSON `[{ category, apps }]`. Needs no database.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn cv_sensitive_apps(out_json: *mut CvBuf) -> i32 {
    guard(|| {
        let o = unsafe { out(out_json)? };
        *o = into_buf(serde_json::to_vec(sensitive::categories()).map_err(|_| CV_ERR_INTERNAL)?);
        Ok(())
    })
}

/// With `keep_protected`, pinned items and notes survive.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn cv_clear_all(db: *const CvDb, keep_protected: bool, out_removed: *mut u64) -> i32 {
    guard(|| {
        let o = unsafe { out(out_removed)? };
        *o = unsafe { with_db(db, |d| d.clear_all(keep_protected))? };
        Ok(())
    })
}

/// `id` = 0 creates a new note. The note id is written to `out_id`.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn cv_upsert_note(
    db: *const CvDb, id: i64, title: *const u8, title_len: usize, body: *const u8, body_len: usize, now_ms: i64,
    out_id: *mut i64,
) -> i32 {
    guard(|| {
        let o = unsafe { out(out_id)? };
        let (t, b) = unsafe { (text(title, title_len)?, text(body, body_len)?) };
        let id = (id != 0).then_some(id);
        *o = unsafe { with_db(db, |d| d.upsert_note(id, t, b, now_ms))? };
        Ok(())
    })
}

#[unsafe(no_mangle)]
pub unsafe extern "C" fn cv_purge(db: *const CvDb, now_ms: i64, out_removed: *mut u64) -> i32 {
    guard(|| {
        let o = unsafe { out(out_removed)? };
        *o = unsafe { with_db(db, |d| d.purge(now_ms))? };
        Ok(())
    })
}

#[unsafe(no_mangle)]
pub unsafe extern "C" fn cv_get_settings(db: *const CvDb, out_json: *mut CvBuf) -> i32 {
    guard(|| {
        let o = unsafe { out(out_json)? };
        let s = unsafe { with_db(db, |d| Ok(d.settings().clone()))? };
        *o = into_buf(serde_json::to_vec(&s).map_err(|_| CV_ERR_INTERNAL)?);
        Ok(())
    })
}

/// Replaces all settings. Missing fields take defaults; values are clamped. Then applies retention.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn cv_set_settings(db: *const CvDb, json: *const u8, json_len: usize, now_ms: i64) -> i32 {
    guard(|| {
        let j = unsafe { text(json, json_len)? };
        let s: Settings = serde_json::from_str(j).map_err(|_| CV_ERR_JSON)?;
        unsafe { with_db(db, |d| d.apply_settings(s, now_ms)) }
    })
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::ptr::{null, null_mut};

    const KEY: [u8; 32] = [3; 32];
    const NOW: i64 = 1_795_867_200_000;

    fn open(dir: &tempfile::TempDir) -> *mut CvDb {
        let p = dir.path().join("t.db").to_string_lossy().into_owned();
        let mut db = null_mut();
        assert_eq!(unsafe { cv_open(p.as_ptr(), p.len(), KEY.as_ptr(), KEY.len(), &mut db) }, CV_OK);
        assert!(!db.is_null());
        db
    }

    fn buf_string(b: CvBuf) -> String {
        let s = String::from_utf8(unsafe { std::slice::from_raw_parts(b.ptr, b.len) }.to_vec()).unwrap();
        unsafe { cv_buf_free(b) };
        s
    }

    fn empty_buf() -> CvBuf {
        CvBuf { ptr: null_mut(), len: 0, cap: 0 }
    }

    #[test]
    fn abi_version() {
        assert_eq!(cv_abi_version(), CV_ABI_VERSION);
    }

    #[test]
    fn roundtrip_through_abi() {
        let dir = tempfile::tempdir().unwrap();
        let db = open(&dir);
        let mut r = CvIngestResult { status: -99, detail: 0, id: 0 };
        let t = "ciao dal confine";
        let app = "notepad.exe";
        unsafe {
            assert_eq!(cv_ingest_text(db, t.as_ptr(), t.len(), app.as_ptr(), app.len(), NOW, &mut r), CV_OK);
            assert_eq!(r.status, CV_INGEST_STORED);
            let id = r.id;
            assert_eq!(cv_ingest_text(db, t.as_ptr(), t.len(), null(), 0, NOW, &mut r), CV_OK);
            assert_eq!((r.status, r.id), (CV_INGEST_DUPLICATE, id));
            let card = "4111111111111111";
            assert_eq!(cv_ingest_text(db, card.as_ptr(), card.len(), null(), 0, NOW, &mut r), CV_OK);
            assert_eq!((r.status, r.detail), (CV_INGEST_FILTERED, 4));

            let mut b = empty_buf();
            let q = "confine";
            assert_eq!(cv_query(db, q.as_ptr(), q.len(), 0, 0, 50, NOW, 60, &mut b), CV_OK);
            let json: serde_json::Value = serde_json::from_str(&buf_string(b)).unwrap();
            assert_eq!(json["total"], 1);
            assert_eq!(json["items"][0]["sourceApp"], "notepad.exe");
            assert_eq!(json["items"][0]["kind"], 1);

            let mut kind = 0;
            let mut b = empty_buf();
            assert_eq!(cv_get_content(db, id, &mut kind, &mut b), CV_OK);
            assert_eq!((kind, buf_string(b).as_str()), (1, t));

            assert_eq!(cv_set_pinned(db, id, true, NOW), CV_OK);
            assert_eq!(cv_touch(db, id, NOW + 1), CV_OK);
            let mut note = 0i64;
            let (nt, nb) = ("Titolo", "corpo nota");
            assert_eq!(cv_upsert_note(db, 0, nt.as_ptr(), nt.len(), nb.as_ptr(), nb.len(), NOW, &mut note), CV_OK);
            assert!(note > 0);

            let mut removed = 0u64;
            assert_eq!(cv_clear_all(db, true, &mut removed), CV_OK);
            assert_eq!(removed, 0);
            assert_eq!(cv_purge(db, NOW + 1000 * 86_400_000, &mut removed), CV_OK);
            assert_eq!(removed, 0, "pinned and notes never expire");
            assert_eq!(cv_delete(db, id), CV_OK);
            assert_eq!(cv_delete(db, id), CV_ERR_NOT_FOUND);
            cv_close(db);
        }
    }

    #[test]
    fn settings_through_abi() {
        let dir = tempfile::tempdir().unwrap();
        let db = open(&dir);
        unsafe {
            let j = r#"{"theme":"dark","excludedApps":["KeePass.exe"]}"#;
            assert_eq!(cv_set_settings(db, j.as_ptr(), j.len(), NOW), CV_OK);
            let mut b = empty_buf();
            assert_eq!(cv_get_settings(db, &mut b), CV_OK);
            let v: serde_json::Value = serde_json::from_str(&buf_string(b)).unwrap();
            assert_eq!(v["theme"], "dark");
            assert_eq!(v["excludedApps"][0], "keepass.exe");
            assert_eq!(v["retention"]["imageDays"], 7);
            let bad = "{not json";
            assert_eq!(cv_set_settings(db, bad.as_ptr(), bad.len(), NOW), CV_ERR_JSON);
            cv_close(db);
        }
    }

    #[test]
    fn expiry_stats_preview_and_dataset_through_abi() {
        let dir = tempfile::tempdir().unwrap();
        let db = open(&dir);
        let mut r = CvIngestResult { status: 0, detail: 0, id: 0 };
        let query = |now: i64| {
            let mut b = empty_buf();
            assert_eq!(unsafe { cv_query(db, null(), 0, 0, 0, 50, now, 0, &mut b) }, CV_OK);
            serde_json::from_str::<serde_json::Value>(&buf_string(b)).unwrap()
        };
        unsafe {
            for (i, t) in ["uno", "due"].iter().enumerate() {
                assert_eq!(cv_ingest_text(db, t.as_ptr(), t.len(), null(), 0, NOW + i as i64, &mut r), CV_OK);
            }
            let id = r.id;
            assert_eq!(cv_set_expiry(db, id, NOW + 1000, NOW), CV_OK);
            assert_eq!(query(NOW + 10)["items"][0]["expiresMs"], NOW + 1000);
            assert_eq!(query(NOW + 10)["items"][0]["expirySet"], true);
            assert_eq!(query(NOW + 2000)["total"], 1);
            assert_eq!(cv_set_expiry(db, id, -1, NOW), CV_OK);
            assert_eq!(query(NOW + 2000)["total"], 2);
            assert_eq!(cv_set_expiry(db, id, -2, NOW), CV_ERR_INVALID_ARG);
            assert_eq!(cv_set_expiry(db, 999, 0, NOW), CV_ERR_NOT_FOUND);

            let mut b = empty_buf();
            assert_eq!(cv_stats(db, NOW + 10, &mut b), CV_OK);
            let v: serde_json::Value = serde_json::from_str(&buf_string(b)).unwrap();
            assert_eq!((v["items"].as_u64(), v["counted"].as_u64(), v["bytes"].as_u64()), (Some(2), Some(2), Some(6)));

            let stricter = r#"{"maxItems":1}"#;
            let mut n = 0u64;
            assert_eq!(cv_preview_retention(db, stricter.as_ptr(), stricter.len(), NOW + 10, &mut n), CV_OK);
            assert_eq!(n, 1);
            assert_eq!(cv_preview_retention(db, "x".as_ptr(), 1, NOW, &mut n), CV_ERR_JSON);

            let mut b = empty_buf();
            assert_eq!(cv_sensitive_apps(&mut b), CV_OK);
            let v: serde_json::Value = serde_json::from_str(&buf_string(b)).unwrap();
            assert_eq!(v[0]["category"], "passwordManagers");
            assert!(v[0]["apps"].as_array().unwrap().iter().any(|a| a == "keepass.exe"));
            cv_close(db);
        }
    }

    #[test]
    fn bad_arguments_are_rejected_not_crashing() {
        let dir = tempfile::tempdir().unwrap();
        let mut r = CvIngestResult { status: 0, detail: 0, id: 0 };
        unsafe {
            let t = "x";
            assert_eq!(cv_ingest_text(null(), t.as_ptr(), 1, null(), 0, NOW, &mut r), CV_ERR_INVALID_ARG);
            let db = open(&dir);
            assert_eq!(cv_ingest_text(db, null(), 5, null(), 0, NOW, &mut r), CV_ERR_INVALID_ARG);
            assert_eq!(cv_ingest_text(db, t.as_ptr(), 1, null(), 0, NOW, null_mut()), CV_ERR_INVALID_ARG);
            let bad = [0xffu8, 0xfe];
            assert_eq!(cv_ingest_text(db, bad.as_ptr(), 2, null(), 0, NOW, &mut r), CV_ERR_UTF8);
            assert_eq!(cv_ingest_image(db, bad.as_ptr(), 2, 9, null(), 0, NOW, &mut r), CV_ERR_INVALID_ARG);
            assert_eq!(cv_ingest_image(db, bad.as_ptr(), 2, 2, null(), 0, NOW, &mut r), CV_ERR_INVALID_ARG);
            let mut b = empty_buf();
            assert_eq!(cv_query(db, t.as_ptr(), 1, 42, 0, 10, NOW, 0, &mut b), CV_ERR_INVALID_ARG);
            assert_eq!(cv_get_thumb(db, 12345, &mut b), CV_ERR_NOT_FOUND);
            assert!(b.ptr.is_null());
            cv_buf_free(empty_buf());
            cv_close(db);
            cv_close(null_mut());
        }
    }

    #[test]
    fn wrong_key_and_bad_key_length() {
        let dir = tempfile::tempdir().unwrap();
        unsafe { cv_close(open(&dir)) };
        let p = dir.path().join("t.db").to_string_lossy().into_owned();
        let mut db = 1 as *mut CvDb;
        let other = [4u8; 32];
        unsafe {
            assert_eq!(cv_open(p.as_ptr(), p.len(), other.as_ptr(), 32, &mut db), CV_ERR_WRONG_KEY);
            assert!(db.is_null(), "out handle is cleared on failure");
            assert_eq!(cv_open(p.as_ptr(), p.len(), other.as_ptr(), 16, &mut db), CV_ERR_INVALID_ARG);
        }
    }

    #[test]
    fn concurrent_use_from_threads() {
        let dir = tempfile::tempdir().unwrap();
        let db = open(&dir) as usize;
        let handles: Vec<_> = (0..4)
            .map(|t| {
                std::thread::spawn(move || {
                    for i in 0..50 {
                        let s = format!("thread {t} item {i}");
                        let mut r = CvIngestResult { status: 0, detail: 0, id: 0 };
                        let rc = unsafe { cv_ingest_text(db as *const CvDb, s.as_ptr(), s.len(), null(), 0, NOW + i, &mut r) };
                        assert_eq!(rc, CV_OK);
                    }
                })
            })
            .collect();
        for h in handles {
            h.join().unwrap();
        }
        let mut b = empty_buf();
        unsafe {
            assert_eq!(cv_query(db as *const CvDb, null(), 0, 0, 0, 1, NOW, 0, &mut b), CV_OK);
            let v: serde_json::Value = serde_json::from_str(&buf_string(b)).unwrap();
            assert_eq!(v["total"], 200);
            cv_close(db as *mut CvDb);
        }
    }
}
