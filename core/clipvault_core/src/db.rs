//! Encrypted store (SQLCipher). All content lives in one file; nothing is written in clear text.

use crate::filters;
use crate::imaging::{self, ImageError, ImageFormat};
use crate::model::{is_link, is_video_path, IngestOutcome, ItemSummary, Kind, Page, Tab};
use crate::query;
use crate::settings::{Settings, DAY_MS};
use rusqlite::{params, params_from_iter, Connection, OptionalExtension, ToSql};
use std::path::Path;
use zeroize::Zeroizing;

pub const KEY_LEN: usize = 32;
const SCHEMA_VERSION: i32 = 1;
/// Text captures bigger than this are skipped (about 2 million characters).
pub const MAX_TEXT_BYTES: usize = 8 * 1024 * 1024;
/// Only the start of a text is indexed for search.
const SEARCH_PREFIX: usize = 4096;
const PREVIEW_CHARS: usize = 300;

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum DbError {
    /// The key does not open this file, or the file is not a database.
    WrongKeyOrCorrupt,
    Io,
    NotFound,
    InvalidArgument,
    Internal,
}

impl From<rusqlite::Error> for DbError {
    fn from(e: rusqlite::Error) -> Self {
        match e {
            rusqlite::Error::QueryReturnedNoRows => DbError::NotFound,
            rusqlite::Error::SqliteFailure(f, _) => match f.code {
                rusqlite::ErrorCode::NotADatabase | rusqlite::ErrorCode::DatabaseCorrupt => DbError::WrongKeyOrCorrupt,
                rusqlite::ErrorCode::CannotOpen
                | rusqlite::ErrorCode::PermissionDenied
                | rusqlite::ErrorCode::DiskFull
                | rusqlite::ErrorCode::SystemIoFailure
                | rusqlite::ErrorCode::ReadOnly => DbError::Io,
                _ => DbError::Internal,
            },
            _ => DbError::Internal,
        }
    }
}

pub type Result<T> = std::result::Result<T, DbError>;

pub struct Db {
    conn: Connection,
    settings: Settings,
}

impl Db {
    /// Opens (or creates) the database at `path` with a raw 256-bit key.
    pub fn open(path: &Path, key: &[u8]) -> Result<Self> {
        if key.len() != KEY_LEN {
            return Err(DbError::InvalidArgument);
        }
        let conn = Connection::open(path)?;
        Self::init(conn, key)
    }

    #[cfg(test)]
    pub fn open_in_memory(key: &[u8]) -> Result<Self> {
        Self::init(Connection::open_in_memory()?, key)
    }

    fn init(conn: Connection, key: &[u8]) -> Result<Self> {
        let mut hex = Zeroizing::new(String::with_capacity(KEY_LEN * 2 + 3));
        hex.push_str("x'");
        for b in key {
            hex.push(char::from(b"0123456789ABCDEF"[usize::from(b >> 4)]));
            hex.push(char::from(b"0123456789ABCDEF"[usize::from(b & 15)]));
        }
        hex.push('\'');
        // SQLCipher has its own stderr logger; keep it silent (it never sees content, but nothing is logged).
        let _ = conn.query_row("PRAGMA cipher_log_level = NONE", [], |_| Ok(()));
        // sqlite3_key directly instead of `PRAGMA key = ...`: building the SQL text would leave an
        // unwiped copy of the key in memory. SQLCipher copies and later wipes it itself.
        let rc = unsafe {
            sqlite3_key(conn.handle(), hex.as_ptr().cast(), hex.len() as std::os::raw::c_int)
        };
        if rc != rusqlite::ffi::SQLITE_OK {
            return Err(DbError::Internal);
        }
        // First read proves the key; SQLCipher reports a wrong key as "file is not a database".
        // Wrong key and damage map to WrongKeyOrCorrupt via `From`; busy or disk errors stay what they are,
        // so the app never offers to set aside a database that is merely locked.
        conn.query_row("SELECT count(*) FROM sqlite_master", [], |r| r.get::<_, i64>(0))?;
        conn.execute_batch(
            "PRAGMA foreign_keys = ON;
             PRAGMA secure_delete = ON;
             PRAGMA temp_store = MEMORY;
             PRAGMA cipher_memory_security = ON;",
        )?;
        // WAL is not available for in-memory databases; ignore the answer there.
        let _: String = conn.query_row("PRAGMA journal_mode = WAL", [], |r| r.get(0))?;
        conn.execute_batch("PRAGMA synchronous = NORMAL;")?;
        migrate(&conn)?;
        let settings = load_settings(&conn)?;
        Ok(Self { conn, settings })
    }

    pub fn settings(&self) -> &Settings {
        &self.settings
    }

    pub fn set_settings(&mut self, s: Settings) -> Result<()> {
        let s = s.normalized();
        let json = serde_json::to_string(&s).map_err(|_| DbError::Internal)?;
        self.conn.execute(
            "INSERT INTO settings(key, value) VALUES('settings', ?1)
             ON CONFLICT(key) DO UPDATE SET value = excluded.value",
            [json],
        )?;
        self.settings = s;
        Ok(())
    }

    // ---------- capture ----------

    pub fn ingest_text(&mut self, text: &str, app: Option<&str>, now_ms: i64) -> Result<IngestOutcome> {
        if let Some(o) = self.precheck(app) {
            return Ok(o);
        }
        if text.trim().is_empty() {
            return Ok(IngestOutcome::Empty);
        }
        if text.len() > MAX_TEXT_BYTES {
            return Ok(IngestOutcome::TooLarge);
        }
        let kind = if is_link(text) { Kind::Link } else { Kind::Text };
        let cap = &self.settings.capture;
        if (kind == Kind::Link && !cap.links) || (kind == Kind::Text && !cap.text) {
            return Ok(IngestOutcome::CategoryDisabled);
        }
        if let Some(k) = filters::detect(text, &self.settings.filters) {
            return Ok(IngestOutcome::Filtered(k));
        }
        let content = if kind == Kind::Link { text.trim() } else { text };
        let hash = content_hash(kind, content.as_bytes());
        self.insert_or_bump(NewItem {
            kind,
            app,
            now_ms,
            title: None,
            text: content,
            hash: Some(&hash),
            size: content.len() as u64,
            width: 0,
            height: 0,
            file_count: 0,
            blobs: None,
        })
    }

    /// Decodes and stores an image. The FFI layer uses the three steps below instead, so the slow
    /// decode/encode runs without holding the database lock.
    pub fn ingest_image(&mut self, bytes: &[u8], format: ImageFormat, app: Option<&str>, now_ms: i64) -> Result<IngestOutcome> {
        if let Some(o) = self.image_precheck(bytes, app) {
            return Ok(o);
        }
        match process_image(bytes, format)? {
            Ok(p) => self.store_image(&p, app, now_ms),
            Err(o) => Ok(o),
        }
    }

    /// Cheap checks before decoding: excluded app, category off, empty input.
    pub fn image_precheck(&self, bytes: &[u8], app: Option<&str>) -> Option<IngestOutcome> {
        if let Some(o) = self.precheck(app) {
            return Some(o);
        }
        if !self.settings.capture.images {
            return Some(IngestOutcome::CategoryDisabled);
        }
        if bytes.is_empty() {
            return Some(IngestOutcome::Empty);
        }
        if bytes.len() as u64 > imaging::MAX_INPUT_BYTES {
            return Some(IngestOutcome::TooLarge);
        }
        None
    }

    pub fn store_image(&mut self, p: &imaging::Processed, app: Option<&str>, now_ms: i64) -> Result<IngestOutcome> {
        // Settings may have changed while the image was being decoded outside the lock.
        if let Some(o) = self.precheck(app) {
            return Ok(o);
        }
        if !self.settings.capture.images {
            return Ok(IngestOutcome::CategoryDisabled);
        }
        if p.png.len() as u64 > self.settings.max_image_bytes {
            return Ok(IngestOutcome::TooLarge);
        }
        let size = (p.png.len() + p.thumb.len()) as u64;
        self.insert_or_bump(NewItem {
            kind: Kind::Image,
            app,
            now_ms,
            title: None,
            text: "",
            hash: Some(&p.hash),
            size,
            width: p.width,
            height: p.height,
            file_count: 0,
            blobs: Some((&p.thumb, &p.png)),
        })
    }

    /// `paths`: one absolute path per entry (CF_HDROP). All videos -> Video, otherwise File.
    pub fn ingest_files(&mut self, paths: &[&str], app: Option<&str>, now_ms: i64) -> Result<IngestOutcome> {
        if let Some(o) = self.precheck(app) {
            return Ok(o);
        }
        let paths: Vec<&str> = paths.iter().map(|p| p.trim()).filter(|p| !p.is_empty()).collect();
        if paths.is_empty() {
            return Ok(IngestOutcome::Empty);
        }
        let kind = if paths.iter().all(|p| is_video_path(p)) { Kind::Video } else { Kind::File };
        let enabled = if kind == Kind::Video { self.settings.capture.videos } else { self.settings.capture.files };
        if !enabled {
            return Ok(IngestOutcome::CategoryDisabled);
        }
        let joined = paths.join("\n");
        if joined.len() > MAX_TEXT_BYTES {
            return Ok(IngestOutcome::TooLarge);
        }
        let hash = content_hash(kind, joined.as_bytes());
        self.insert_or_bump(NewItem {
            kind,
            app,
            now_ms,
            title: None,
            text: &joined,
            hash: Some(&hash),
            size: joined.len() as u64,
            width: 0,
            height: 0,
            file_count: paths.len() as u32,
            blobs: None,
        })
    }

    fn precheck(&self, app: Option<&str>) -> Option<IngestOutcome> {
        if app.is_some_and(|a| self.settings.is_app_excluded(a)) {
            return Some(IngestOutcome::ExcludedApp);
        }
        None
    }

    fn insert_or_bump(&mut self, n: NewItem<'_>) -> Result<IngestOutcome> {
        // Bigger than the whole space limit: it would be evicted right after being stored.
        let max_bytes = self.settings.retention.max_bytes;
        if max_bytes > 0 && n.size > max_bytes {
            return Ok(IngestOutcome::TooLarge);
        }
        let tx = self.conn.transaction()?;
        if let Some(hash) = n.hash {
            let existing: Option<i64> = tx
                .query_row("SELECT id FROM items WHERE hash = ?1", [&hash[..]], |r| r.get(0))
                .optional()?;
            if let Some(id) = existing {
                tx.execute(
                    "UPDATE items SET last_used_ms = ?2, source_app = COALESCE(?3, source_app) WHERE id = ?1",
                    params![id, n.now_ms, n.app],
                )?;
                tx.commit()?;
                return Ok(IngestOutcome::Duplicate(id));
            }
        }
        tx.execute(
            "INSERT INTO items(kind, created_ms, last_used_ms, pinned, source_app, title, content, search_text,
                               hash, size_bytes, width, height, file_count, has_thumb)
             VALUES(?1, ?2, ?2, 0, ?3, ?4, ?5, ?6, ?7, ?8, ?9, ?10, ?11, ?12)",
            params![
                n.kind as i32,
                n.now_ms,
                n.app,
                n.title,
                n.text,
                search_text(n.title, n.text, n.app),
                n.hash.map(|h| &h[..]),
                n.size as i64,
                n.width,
                n.height,
                n.file_count,
                n.blobs.is_some(),
            ],
        )?;
        let id = tx.last_insert_rowid();
        if let Some((thumb, data)) = n.blobs {
            tx.execute("INSERT INTO blobs(item_id, thumb, data) VALUES(?1, ?2, ?3)", params![id, thumb, data])?;
        }
        tx.commit()?;
        // The item is saved at this point; a failed eviction must not turn that into an error.
        // The next purge (hourly or on the next insert) tries again.
        let _ = self.enforce_limits();
        Ok(IngestOutcome::Stored(id))
    }

    // ---------- notes, pins, deletion ----------

    /// Creates a note when `id` is None, otherwise edits it. Returns the note id.
    pub fn upsert_note(&mut self, id: Option<i64>, title: &str, body: &str, now_ms: i64) -> Result<i64> {
        if body.len() + title.len() > MAX_TEXT_BYTES {
            return Err(DbError::InvalidArgument);
        }
        let title = Some(title.trim()).filter(|t| !t.is_empty());
        let st = search_text(title, body, None);
        match id {
            None => {
                self.conn.execute(
                    "INSERT INTO items(kind, created_ms, last_used_ms, pinned, title, content, search_text, size_bytes)
                     VALUES(?1, ?2, ?2, 0, ?3, ?4, ?5, ?6)",
                    params![Kind::Note as i32, now_ms, title, body, st, (body.len() + title.map_or(0, str::len)) as i64],
                )?;
                Ok(self.conn.last_insert_rowid())
            }
            Some(id) => {
                let n = self.conn.execute(
                    "UPDATE items SET title = ?2, content = ?3, search_text = ?4, size_bytes = ?5, last_used_ms = ?6
                     WHERE id = ?1 AND kind = ?7",
                    params![id, title, body, st, (body.len() + title.map_or(0, str::len)) as i64, now_ms, Kind::Note as i32],
                )?;
                if n == 0 { Err(DbError::NotFound) } else { Ok(id) }
            }
        }
    }

    pub fn set_pinned(&mut self, id: i64, pinned: bool) -> Result<()> {
        let n = self.conn.execute("UPDATE items SET pinned = ?2 WHERE id = ?1", params![id, pinned])?;
        if n == 0 { Err(DbError::NotFound) } else { Ok(()) }
    }

    /// Marks an item as just used (pasted), moving it to the top.
    pub fn touch(&mut self, id: i64, now_ms: i64) -> Result<()> {
        let n = self.conn.execute("UPDATE items SET last_used_ms = ?2 WHERE id = ?1", params![id, now_ms])?;
        if n == 0 { Err(DbError::NotFound) } else { Ok(()) }
    }

    pub fn delete(&mut self, id: i64) -> Result<()> {
        let n = self.conn.execute("DELETE FROM items WHERE id = ?1", [id])?;
        if n == 0 { Err(DbError::NotFound) } else { Ok(()) }
    }

    /// Deletes every item; with `keep_protected` pinned items and notes survive.
    /// Then rewrites the file so deleted pages do not linger.
    pub fn clear_all(&mut self, keep_protected: bool) -> Result<u64> {
        let n = if keep_protected {
            self.conn.execute("DELETE FROM items WHERE pinned = 0 AND kind <> ?1", [Kind::Note as i32])?
        } else {
            self.conn.execute("DELETE FROM items", [])?
        };
        self.compact()?;
        Ok(n as u64)
    }

    fn compact(&self) -> Result<()> {
        self.conn.execute_batch("INSERT INTO items_fts(items_fts) VALUES('optimize'); VACUUM;")?;
        // Truncate the WAL so old (encrypted) pages are dropped too.
        let _ = self.conn.query_row("PRAGMA wal_checkpoint(TRUNCATE)", [], |_| Ok(()));
        Ok(())
    }

    // ---------- retention ----------

    /// Removes expired items, then enforces count and size limits. Returns removed count.
    pub fn purge(&mut self, now_ms: i64) -> Result<u64> {
        let r = self.settings.retention.clone();
        let mut removed = 0u64;
        for (kind, days) in [
            (Kind::Text, r.text_days),
            (Kind::Link, r.link_days),
            (Kind::Image, r.image_days),
            (Kind::File, r.file_days),
            (Kind::Video, r.video_days),
        ] {
            if days == 0 {
                continue;
            }
            let cutoff = now_ms - i64::from(days) * DAY_MS;
            removed += self.conn.execute(
                "DELETE FROM items WHERE pinned = 0 AND kind = ?1 AND last_used_ms < ?2",
                params![kind as i32, cutoff],
            )? as u64;
        }
        removed += self.enforce_limits()?;
        Ok(removed)
    }

    /// Evicts the least recently used unprotected items until count and size are within limits.
    fn enforce_limits(&mut self) -> Result<u64> {
        let r = &self.settings.retention;
        let (max_items, max_bytes) = (u64::from(r.max_items), r.max_bytes);
        let note = Kind::Note as i32;
        let mut removed = 0u64;
        if max_items > 0 {
            let count: i64 = self.conn.query_row(
                "SELECT count(*) FROM items WHERE pinned = 0 AND kind <> ?1", [note], |r| r.get(0))?;
            let excess = (count as u64).saturating_sub(max_items);
            if excess > 0 {
                removed += self.conn.execute(
                    "DELETE FROM items WHERE id IN (
                        SELECT id FROM items WHERE pinned = 0 AND kind <> ?1 ORDER BY last_used_ms ASC, id ASC LIMIT ?2)",
                    params![note, excess as i64],
                )? as u64;
            }
        }
        if max_bytes > 0 {
            let total: i64 = self.conn.query_row("SELECT COALESCE(sum(size_bytes), 0) FROM items", [], |r| r.get(0))?;
            let mut over = (total as u64).saturating_sub(max_bytes);
            if over > 0 {
                let mut ids = Vec::new();
                {
                    let mut st = self.conn.prepare(
                        "SELECT id, size_bytes FROM items WHERE pinned = 0 AND kind <> ?1 ORDER BY last_used_ms ASC, id ASC")?;
                    let mut rows = st.query([note])?;
                    while over > 0 {
                        let Some(row) = rows.next()? else { break };
                        ids.push(row.get::<_, i64>(0)?);
                        over = over.saturating_sub(row.get::<_, i64>(1)? as u64);
                    }
                }
                let tx = self.conn.transaction()?;
                for id in &ids {
                    tx.execute("DELETE FROM items WHERE id = ?1", [id])?;
                }
                tx.commit()?;
                removed += ids.len() as u64;
            }
        }
        Ok(removed)
    }

    // ---------- reading ----------

    pub fn query(&self, raw: &str, tab: Tab, offset: u32, limit: u32, now_ms: i64, tz_offset_min: i32) -> Result<Page> {
        let q = query::parse(raw, now_ms, tz_offset_min);
        let mut wh: Vec<String> = Vec::new();
        let mut args: Vec<Box<dyn ToSql>> = Vec::new();

        let mut kinds: Vec<i32> = tab.kinds().iter().map(|k| *k as i32).collect();
        if let Some(k) = q.kind {
            // A type filter narrows the tab; outside the tab it yields nothing.
            kinds = if kinds.is_empty() || kinds.contains(&(k as i32)) { vec![k as i32] } else { vec![-1] };
        }
        if !kinds.is_empty() {
            wh.push(format!("kind IN ({})", vec!["?"; kinds.len()].join(",")));
            args.extend(kinds.into_iter().map(|k| Box::new(k) as Box<dyn ToSql>));
        }
        if let Some(app) = q.app {
            wh.push("lower(COALESCE(source_app, '')) LIKE ? ESCAPE '\\'".into());
            args.push(Box::new(format!("%{}%", like_escape(&app))));
        }
        if let Some(f) = q.from_ms {
            wh.push("last_used_ms >= ?".into());
            args.push(Box::new(f));
        }
        if let Some(t) = q.to_ms {
            wh.push("last_used_ms < ?".into());
            args.push(Box::new(t));
        }
        let (long, short): (Vec<String>, Vec<String>) = q.terms.into_iter().partition(|t| t.chars().count() >= 3);
        if !long.is_empty() {
            let m = long.iter().map(|t| format!("\"{}\"", t.replace('"', "\"\""))).collect::<Vec<_>>().join(" AND ");
            wh.push("id IN (SELECT rowid FROM items_fts WHERE items_fts MATCH ?)".into());
            args.push(Box::new(m));
        }
        for t in short {
            wh.push("search_text LIKE ? ESCAPE '\\'".into());
            args.push(Box::new(format!("%{}%", like_escape(&t))));
        }
        let where_sql = if wh.is_empty() { String::new() } else { format!("WHERE {}", wh.join(" AND ")) };

        let total: i64 = self.conn.query_row(
            &format!("SELECT count(*) FROM items {where_sql}"),
            params_from_iter(args.iter().map(|b| b.as_ref())),
            |r| r.get(0),
        )?;
        let limit = limit.clamp(1, 500);
        let sql = format!(
            "SELECT id, kind, created_ms, last_used_ms, pinned, source_app, title, substr(content, 1, ?), has_thumb,
                    width, height, size_bytes, file_count
             FROM items {where_sql} ORDER BY pinned DESC, last_used_ms DESC, id DESC LIMIT ? OFFSET ?"
        );
        let mut st = self.conn.prepare_cached(&sql)?;
        let mut all: Vec<&dyn ToSql> = Vec::with_capacity(args.len() + 3);
        let preview_len = (PREVIEW_CHARS * 2) as i64;
        all.push(&preview_len);
        all.extend(args.iter().map(|b| b.as_ref()));
        let (limit, offset) = (i64::from(limit), i64::from(offset));
        all.push(&limit);
        all.push(&offset);
        let items = st
            .query_map(params_from_iter(all), |r| {
                let kind = Kind::from_i32(r.get(1)?).unwrap_or(Kind::Text);
                let raw: String = r.get(7)?;
                Ok(ItemSummary {
                    id: r.get(0)?,
                    kind,
                    created_ms: r.get(2)?,
                    last_used_ms: r.get(3)?,
                    pinned: r.get(4)?,
                    source_app: r.get(5)?,
                    title: r.get(6)?,
                    preview: preview(kind, &raw),
                    has_thumb: r.get(8)?,
                    width: r.get(9)?,
                    height: r.get(10)?,
                    size_bytes: r.get::<_, i64>(11)? as u64,
                    file_count: r.get(12)?,
                })
            })?
            .collect::<std::result::Result<Vec<_>, _>>()?;
        Ok(Page { items, total: total as u64 })
    }

    /// Full text (text, link, note body) or newline-separated paths (file, video).
    pub fn content(&self, id: i64) -> Result<(Kind, String)> {
        let (k, c): (i32, String) =
            self.conn.query_row("SELECT kind, content FROM items WHERE id = ?1", [id], |r| Ok((r.get(0)?, r.get(1)?)))?;
        Ok((Kind::from_i32(k).ok_or(DbError::Internal)?, c))
    }

    pub fn thumb(&self, id: i64) -> Result<Vec<u8>> {
        Ok(self.conn.query_row("SELECT thumb FROM blobs WHERE item_id = ?1", [id], |r| r.get(0))?)
    }

    pub fn image(&self, id: i64) -> Result<Vec<u8>> {
        Ok(self.conn.query_row("SELECT data FROM blobs WHERE item_id = ?1", [id], |r| r.get(0))?)
    }

    pub fn count(&self) -> Result<u64> {
        Ok(self.conn.query_row("SELECT count(*) FROM items", [], |r| r.get::<_, i64>(0))? as u64)
    }
}

/// Decode, re-encode and thumbnail; needs no database. `Ok(Err(o))` is a skip outcome (too large).
pub fn process_image(bytes: &[u8], format: ImageFormat) -> Result<std::result::Result<imaging::Processed, IngestOutcome>> {
    match imaging::process(bytes, format) {
        Ok(p) => Ok(Ok(p)),
        Err(ImageError::TooLarge) => Ok(Err(IngestOutcome::TooLarge)),
        Err(ImageError::Invalid) => Err(DbError::InvalidArgument),
    }
}

unsafe extern "C" {
    /// Provided by the bundled SQLCipher amalgamation (SQLITE_HAS_CODEC).
    fn sqlite3_key(db: *mut rusqlite::ffi::sqlite3, key: *const std::os::raw::c_void, n: std::os::raw::c_int) -> std::os::raw::c_int;
}

struct NewItem<'a> {
    kind: Kind,
    app: Option<&'a str>,
    now_ms: i64,
    title: Option<&'a str>,
    text: &'a str,
    hash: Option<&'a [u8; 32]>,
    size: u64,
    width: u32,
    height: u32,
    file_count: u32,
    blobs: Option<(&'a [u8], &'a [u8])>,
}

fn content_hash(kind: Kind, bytes: &[u8]) -> [u8; 32] {
    let mut h = blake3::Hasher::new();
    h.update(&(kind as i32).to_le_bytes());
    h.update(bytes);
    *h.finalize().as_bytes()
}

fn truncate_chars(s: &str, max_bytes: usize) -> &str {
    if s.len() <= max_bytes {
        return s;
    }
    let mut end = max_bytes;
    while !s.is_char_boundary(end) {
        end -= 1;
    }
    &s[..end]
}

fn search_text(title: Option<&str>, text: &str, app: Option<&str>) -> String {
    let mut s = String::new();
    if let Some(t) = title {
        s.push_str(t);
        s.push('\n');
    }
    s.push_str(truncate_chars(text, SEARCH_PREFIX));
    if let Some(a) = app {
        s.push('\n');
        s.push_str(a);
    }
    s.to_lowercase()
}

fn preview(kind: Kind, raw: &str) -> String {
    let src: String = match kind {
        Kind::File | Kind::Video => raw
            .lines()
            .map(|p| p.rsplit(['\\', '/']).next().unwrap_or(p))
            .collect::<Vec<_>>()
            .join(", "),
        _ => raw.to_string(),
    };
    let mut out = String::with_capacity(PREVIEW_CHARS);
    let mut count = 0;
    let mut last_space = false;
    for c in src.chars() {
        let c = if c.is_whitespace() { ' ' } else { c };
        if c == ' ' && (last_space || out.is_empty()) {
            continue;
        }
        last_space = c == ' ';
        out.push(c);
        count += 1;
        if count >= PREVIEW_CHARS {
            break;
        }
    }
    out.trim_end().to_string()
}

fn like_escape(s: &str) -> String {
    s.replace('\\', "\\\\").replace('%', "\\%").replace('_', "\\_")
}

fn load_settings(conn: &Connection) -> Result<Settings> {
    let json: Option<String> =
        conn.query_row("SELECT value FROM settings WHERE key = 'settings'", [], |r| r.get(0)).optional()?;
    Ok(json.and_then(|j| serde_json::from_str::<Settings>(&j).ok()).unwrap_or_default().normalized())
}

fn migrate(conn: &Connection) -> Result<()> {
    let v: i32 = conn.query_row("PRAGMA user_version", [], |r| r.get(0))?;
    if v > SCHEMA_VERSION {
        return Err(DbError::Internal);
    }
    if v < 1 {
        conn.execute_batch(
            "BEGIN;
             CREATE TABLE items(
                id INTEGER PRIMARY KEY,
                kind INTEGER NOT NULL,
                created_ms INTEGER NOT NULL,
                last_used_ms INTEGER NOT NULL,
                pinned INTEGER NOT NULL DEFAULT 0,
                source_app TEXT,
                title TEXT,
                content TEXT NOT NULL DEFAULT '',
                search_text TEXT NOT NULL DEFAULT '',
                hash BLOB,
                size_bytes INTEGER NOT NULL DEFAULT 0,
                width INTEGER NOT NULL DEFAULT 0,
                height INTEGER NOT NULL DEFAULT 0,
                file_count INTEGER NOT NULL DEFAULT 0,
                has_thumb INTEGER NOT NULL DEFAULT 0
             );
             CREATE UNIQUE INDEX items_hash ON items(hash) WHERE hash IS NOT NULL;
             CREATE INDEX items_order ON items(pinned DESC, last_used_ms DESC);
             CREATE INDEX items_kind ON items(kind, last_used_ms DESC);
             CREATE TABLE blobs(
                item_id INTEGER PRIMARY KEY REFERENCES items(id) ON DELETE CASCADE,
                thumb BLOB NOT NULL,
                data BLOB NOT NULL
             );
             CREATE TABLE settings(key TEXT PRIMARY KEY, value TEXT NOT NULL);
             CREATE VIRTUAL TABLE items_fts USING fts5(search_text, content='items', content_rowid='id', tokenize='trigram');
             CREATE TRIGGER items_ai AFTER INSERT ON items BEGIN
                INSERT INTO items_fts(rowid, search_text) VALUES (new.id, new.search_text);
             END;
             CREATE TRIGGER items_ad AFTER DELETE ON items BEGIN
                INSERT INTO items_fts(items_fts, rowid, search_text) VALUES('delete', old.id, old.search_text);
             END;
             CREATE TRIGGER items_au AFTER UPDATE OF search_text ON items BEGIN
                INSERT INTO items_fts(items_fts, rowid, search_text) VALUES('delete', old.id, old.search_text);
                INSERT INTO items_fts(rowid, search_text) VALUES (new.id, new.search_text);
             END;
             PRAGMA user_version = 1;
             COMMIT;",
        )?;
    }
    Ok(())
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::filters::SecretKind;
    use crate::imaging::tests::dib;
    use crate::settings::RetentionConfig;

    const K: [u8; 32] = [7; 32];
    const T0: i64 = 1_795_867_200_000;

    fn db() -> Db {
        Db::open_in_memory(&K).unwrap()
    }

    fn stored(o: IngestOutcome) -> i64 {
        match o {
            IngestOutcome::Stored(id) => id,
            other => panic!("expected Stored, got {other:?}"),
        }
    }

    #[test]
    fn ingest_kinds_and_dedup() {
        let mut d = db();
        let a = stored(d.ingest_text("ciao mondo", Some("notepad.exe"), T0).unwrap());
        let l = stored(d.ingest_text("https://example.com", None, T0 + 1).unwrap());
        assert_eq!(d.content(l).unwrap().0, Kind::Link);
        assert_eq!(d.ingest_text("ciao mondo", Some("code.exe"), T0 + 5).unwrap(), IngestOutcome::Duplicate(a));
        let page = d.query("", Tab::All, 0, 50, T0, 0).unwrap();
        assert_eq!(page.total, 2);
        assert_eq!(page.items[0].id, a, "duplicate moves to top");
        assert_eq!(page.items[0].source_app.as_deref(), Some("code.exe"));
        let v = stored(d.ingest_files(&[r"C:\v\a.mp4", r"C:\v\b.mkv"], None, T0).unwrap());
        let f = stored(d.ingest_files(&[r"C:\v\a.mp4", r"C:\d\x.pdf"], None, T0).unwrap());
        assert_eq!(d.content(v).unwrap(), (Kind::Video, "C:\\v\\a.mp4\nC:\\v\\b.mkv".into()));
        assert_eq!(d.content(f).unwrap().0, Kind::File);
        let img = stored(d.ingest_image(&dib(40, 20, [9, 9, 9]), ImageFormat::Dib, None, T0).unwrap());
        assert!(!d.thumb(img).unwrap().is_empty());
        assert!(d.image(img).unwrap().starts_with(b"\x89PNG"));
        assert!(matches!(d.ingest_image(&dib(40, 20, [9, 9, 9]), ImageFormat::Dib, None, T0).unwrap(), IngestOutcome::Duplicate(_)));
    }

    #[test]
    fn secrets_excluded_apps_and_categories() {
        let mut d = db();
        assert_eq!(d.ingest_text("4111 1111 1111 1111", None, T0).unwrap(), IngestOutcome::Filtered(SecretKind::Card));
        assert_eq!(d.ingest_text("   ", None, T0).unwrap(), IngestOutcome::Empty);
        let mut s = d.settings().clone();
        s.excluded_apps = vec!["KeePassXC.exe".into()];
        s.capture.images = false;
        s.filters.cards = false;
        d.set_settings(s).unwrap();
        assert_eq!(d.ingest_text("x", Some("keepassxc.exe"), T0).unwrap(), IngestOutcome::ExcludedApp);
        assert_eq!(d.ingest_image(&dib(2, 2, [0, 0, 0]), ImageFormat::Dib, None, T0).unwrap(), IngestOutcome::CategoryDisabled);
        assert!(matches!(d.ingest_text("4111 1111 1111 1111", None, T0).unwrap(), IngestOutcome::Stored(_)));
        assert_eq!(d.count().unwrap(), 1);
    }

    #[test]
    fn search_by_text_type_app_and_date() {
        let mut d = db();
        d.ingest_text("Fattura gennaio Rossi", Some("outlook.exe"), T0).unwrap();
        d.ingest_text("lista spesa: pane", Some("notepad.exe"), T0 - 3 * DAY_MS).unwrap();
        d.ingest_text("https://rossi.example", Some("chrome.exe"), T0).unwrap();
        d.upsert_note(None, "Idee", "regalo per Rossi", T0).unwrap();
        let ids = |q: &str, tab| d.query(q, tab, 0, 50, T0, 0).unwrap().total;
        assert_eq!(ids("rossi", Tab::All), 3);
        assert_eq!(ids("ROSSI", Tab::Text), 2, "text tab includes links, excludes notes");
        assert_eq!(ids("rossi tipo:link", Tab::All), 1);
        assert_eq!(ids("tipo:nota", Tab::Text), 0, "type outside tab yields nothing");
        assert_eq!(ids("app:notepad", Tab::All), 1);
        assert_eq!(ids("oggi", Tab::All), 3);
        assert_eq!(ids("pa", Tab::All), 1, "short term uses LIKE");
        assert_eq!(ids("%_", Tab::All), 0, "LIKE wildcards are escaped");
        assert_eq!(ids("\"spesa: pane\"", Tab::All), 1);
        assert_eq!(ids("idee", Tab::Notes), 1, "note title is searchable");
    }

    #[test]
    fn retention_by_category_spares_pins_and_notes() {
        let mut d = db();
        let old_text = stored(d.ingest_text("old text", None, T0 - 31 * DAY_MS).unwrap());
        let new_text = stored(d.ingest_text("new text", None, T0 - 29 * DAY_MS).unwrap());
        let old_img = stored(d.ingest_image(&dib(2, 2, [1, 1, 1]), ImageFormat::Dib, None, T0 - 8 * DAY_MS).unwrap());
        let pinned = stored(d.ingest_text("pinned", None, T0 - 400 * DAY_MS).unwrap());
        d.set_pinned(pinned, true).unwrap();
        let note = d.upsert_note(None, "", "note", T0 - 400 * DAY_MS).unwrap();
        assert_eq!(d.purge(T0).unwrap(), 2);
        assert!(d.content(old_text).is_err());
        assert!(d.thumb(old_img).is_err(), "blobs cascade");
        for id in [new_text, pinned, note] {
            assert!(d.content(id).is_ok());
        }
    }

    #[test]
    fn item_bigger_than_space_limit_is_rejected() {
        let mut d = db();
        let mut s = d.settings().clone();
        s.retention.max_bytes = 10;
        d.set_settings(s).unwrap();
        assert_eq!(d.ingest_text("questo testo supera dieci byte", None, T0).unwrap(), IngestOutcome::TooLarge);
        assert!(matches!(d.ingest_text("corto", None, T0).unwrap(), IngestOutcome::Stored(_)));
    }

    #[test]
    fn settings_change_during_image_decode_is_respected() {
        let mut d = db();
        let p = match process_image(&dib(4, 4, [1, 2, 3]), ImageFormat::Dib).unwrap() {
            Ok(p) => p,
            Err(o) => panic!("{o:?}"),
        };
        let mut s = d.settings().clone();
        s.capture.images = false;
        d.set_settings(s).unwrap();
        assert_eq!(d.store_image(&p, None, T0).unwrap(), IngestOutcome::CategoryDisabled);
    }

    #[test]
    fn zero_days_means_never() {
        let mut d = db();
        let mut s = d.settings().clone();
        s.retention.text_days = 0;
        d.set_settings(s).unwrap();
        d.ingest_text("ancient", None, T0 - 3000 * DAY_MS).unwrap();
        assert_eq!(d.purge(T0).unwrap(), 0);
    }

    #[test]
    fn count_and_size_limits_evict_oldest_unprotected() {
        let mut d = db();
        let mut s = d.settings().clone();
        s.retention = RetentionConfig { max_items: 3, max_bytes: 0, ..RetentionConfig::default() };
        d.set_settings(s).unwrap();
        let first = stored(d.ingest_text("one", None, T0).unwrap());
        d.set_pinned(first, true).unwrap();
        d.upsert_note(None, "", "a note", T0).unwrap();
        for (i, t) in ["two", "three", "four", "five"].iter().enumerate() {
            d.ingest_text(t, None, T0 + i as i64 + 1).unwrap();
        }
        let page = d.query("", Tab::All, 0, 50, T0, 0).unwrap();
        let previews: Vec<_> = page.items.iter().map(|i| i.preview.as_str()).collect();
        assert_eq!(page.total, 5);
        assert!(previews.contains(&"one") && previews.contains(&"a note"));
        assert!(!previews.contains(&"two"));

        let mut s = d.settings().clone();
        s.retention.max_items = 0;
        s.retention.max_bytes = 10; // "one"(3) + "a note"(6) are protected, leaves 1 byte
        d.set_settings(s).unwrap();
        d.purge(T0 + 100).unwrap();
        let left = d.query("", Tab::All, 0, 50, T0, 0).unwrap();
        assert_eq!(left.total, 2, "only protected items remain");
    }

    #[test]
    fn clear_all_variants() {
        let mut d = db();
        let p = stored(d.ingest_text("keep me", None, T0).unwrap());
        d.set_pinned(p, true).unwrap();
        d.upsert_note(None, "", "note", T0).unwrap();
        d.ingest_text("drop me", None, T0).unwrap();
        assert_eq!(d.clear_all(true).unwrap(), 1);
        assert_eq!(d.count().unwrap(), 2);
        assert_eq!(d.query("drop", Tab::All, 0, 10, T0, 0).unwrap().total, 0, "fts cleaned");
        d.clear_all(false).unwrap();
        assert_eq!(d.count().unwrap(), 0);
    }

    #[test]
    fn notes_edit_and_errors() {
        let mut d = db();
        let n = d.upsert_note(None, " Titolo ", "corpo", T0).unwrap();
        assert_eq!(d.upsert_note(Some(n), "Nuovo", "testo nuovo", T0 + 1).unwrap(), n);
        assert_eq!(d.content(n).unwrap(), (Kind::Note, "testo nuovo".into()));
        assert_eq!(d.query("corpo", Tab::All, 0, 10, T0, 0).unwrap().total, 0, "old body unindexed");
        let t = stored(d.ingest_text("plain", None, T0).unwrap());
        assert_eq!(d.upsert_note(Some(t), "", "x", T0), Err(DbError::NotFound), "cannot edit non-note");
        assert_eq!(d.delete(9999), Err(DbError::NotFound));
    }

    #[test]
    fn preview_is_single_line_and_bounded() {
        assert_eq!(preview(Kind::Text, "  a\n\n b\tc  "), "a b c");
        assert_eq!(preview(Kind::File, "C:\\x\\one.txt\nD:/y/two.png"), "one.txt, two.png");
        assert_eq!(preview(Kind::Text, &"é".repeat(1000)).chars().count(), PREVIEW_CHARS);
    }

    #[test]
    fn file_is_encrypted_and_wrong_key_rejected() {
        let dir = tempfile::tempdir().unwrap();
        let path = dir.path().join("c.db");
        {
            let mut d = Db::open(&path, &K).unwrap();
            d.ingest_text("segreto in chiaro 12345", None, T0).unwrap();
        }
        let has_plain = |p: &Path| {
            std::fs::read(p).map_or(false, |raw| {
                raw.starts_with(b"SQLite format 3") || raw.windows(7).any(|w| w == b"segreto")
            })
        };
        assert!(!has_plain(&path), "database file is not encrypted");
        assert!(!has_plain(&path.with_extension("db-wal")), "wal leaks plaintext");
        assert_eq!(Db::open(&path, &[8; 32]).err(), Some(DbError::WrongKeyOrCorrupt));
        assert_eq!(Db::open(&path, &[1; 5]).err(), Some(DbError::InvalidArgument));
        let d = Db::open(&path, &K).unwrap();
        assert_eq!(d.query("segreto", Tab::All, 0, 10, T0, 0).unwrap().total, 1);
    }

    #[test]
    fn settings_persist_in_db() {
        let dir = tempfile::tempdir().unwrap();
        let path = dir.path().join("s.db");
        {
            let mut d = Db::open(&path, &K).unwrap();
            let mut s = d.settings().clone();
            s.theme = "dark".into();
            d.set_settings(s).unwrap();
        }
        assert_eq!(Db::open(&path, &K).unwrap().settings().theme, "dark");
    }

    #[test]
    fn performance_10k_items() {
        let mut d = db();
        let tx = d.conn.transaction().unwrap();
        for i in 0..10_000i64 {
            let text = format!("voce numero {i} con un po' di testo lorem ipsum {}", i * 7919 % 10007);
            tx.execute(
                "INSERT INTO items(kind, created_ms, last_used_ms, content, search_text, hash, size_bytes)
                 VALUES(1, ?1, ?1, ?2, ?3, ?4, ?5)",
                params![T0 - i * 1000, text, text.to_lowercase(), content_hash(Kind::Text, text.as_bytes()).to_vec(), text.len() as i64],
            )
            .unwrap();
        }
        tx.commit().unwrap();
        let t = std::time::Instant::now();
        let first = d.query("", Tab::All, 0, 50, T0, 0).unwrap();
        let first_ms = t.elapsed().as_millis();
        let t = std::time::Instant::now();
        let hit = d.query("numero 4242", Tab::Text, 0, 50, T0, 0).unwrap();
        let search_ms = t.elapsed().as_millis();
        assert_eq!(first.items.len(), 50);
        assert_eq!(first.total, 10_000);
        assert!(hit.total >= 1);
        // Generous bounds for debug builds on CI; release is far below.
        assert!(first_ms < 100, "first page took {first_ms} ms");
        assert!(search_ms < 100, "search took {search_ms} ms");
    }
}
