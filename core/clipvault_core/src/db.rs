//! Encrypted store (SQLCipher). All content lives in one file; nothing is written in clear text.

use crate::filters;
use crate::imaging::{self, ImageError, ImageFormat};
use crate::model::{is_link, is_video_path, Expiry, IngestOutcome, ItemSummary, Kind, Page, Stats, Tab};
use crate::query;
use crate::sensitive;
use crate::settings::{RetentionConfig, Settings, DAY_MS};
use rusqlite::{params, params_from_iter, Connection, OptionalExtension, ToSql};
use std::path::Path;
use zeroize::Zeroizing;

pub const KEY_LEN: usize = 32;
const SCHEMA_VERSION: i32 = 2;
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

    /// Saves the settings and applies retention right away. Once saved they are in force, so a purge that fails
    /// (full disk, I/O) is not reported as a failed save: the periodic one retries it.
    pub fn apply_settings(&mut self, s: Settings, now_ms: i64) -> Result<()> {
        self.set_settings(s)?;
        let _ = self.purge(now_ms);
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
        if app.is_some_and(|a| self.settings.is_app_excluded(a) || sensitive::matches(&self.settings.sensitive, a)) {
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
                    // A deadline that has passed is forgotten: copying the same thing again brings it back.
                    "UPDATE items SET last_used_ms = ?2, source_app = COALESCE(?3, source_app),
                                      expires_ms = CASE WHEN expires_ms <= ?2 THEN NULL ELSE expires_ms END
                     WHERE id = ?1",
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
        // The next purge or insert tries again.
        let _ = self.enforce_limits(n.now_ms);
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
                    // A deadline that passed while the note was open is dropped: what was just written stays.
                    "UPDATE items SET title = ?2, content = ?3, search_text = ?4, size_bytes = ?5, last_used_ms = ?6,
                     expires_ms = CASE WHEN expires_ms > ?6 THEN expires_ms END
                     WHERE id = ?1 AND kind = ?7",
                    params![id, title, body, st, (body.len() + title.map_or(0, str::len)) as i64, now_ms, Kind::Note as i32],
                )?;
                if n == 0 { Err(DbError::NotFound) } else { Ok(id) }
            }
        }
    }

    /// Pinning forgets a deadline chosen earlier.
    pub fn set_pinned(&mut self, id: i64, pinned: bool, now_ms: i64) -> Result<()> {
        let n = self.conn.execute(
            "UPDATE items SET pinned = ?2, expires_ms = CASE WHEN ?2 THEN NULL ELSE expires_ms END WHERE id = ?1",
            params![id, pinned],
        )?;
        if n == 0 {
            return Err(DbError::NotFound);
        }
        if pinned { Ok(()) } else { self.restart_if_expired(id, now_ms) }
    }

    /// Chooses how long one item stays. A deadline applies to notes too and removes a pin.
    pub fn set_expiry(&mut self, id: i64, expiry: Expiry, now_ms: i64) -> Result<()> {
        let (pinned, at) = match expiry {
            Expiry::Rule => (false, None),
            Expiry::Never => (true, None),
            Expiry::At(t) => (false, Some(t)),
        };
        let n = self.conn.execute("UPDATE items SET pinned = ?2, expires_ms = ?3 WHERE id = ?1", params![id, pinned, at])?;
        if n == 0 {
            return Err(DbError::NotFound);
        }
        if matches!(expiry, Expiry::Rule) { self.restart_if_expired(id, now_ms) } else { Ok(()) }
    }

    /// An item that goes back to the rule of its category already past it starts its days over: otherwise
    /// taking the pin off something old would delete it on the spot.
    fn restart_if_expired(&self, id: i64, now_ms: i64) -> Result<()> {
        let alive = alive_sql(&self.settings.retention);
        self.conn.execute(
            &format!("UPDATE items SET last_used_ms = ? WHERE id = ? AND NOT ({alive})"),
            params![now_ms, id, now_ms],
        )?;
        Ok(())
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
        let alive = alive_sql(&self.settings.retention);
        let mut removed = self.conn.execute(&format!("DELETE FROM items WHERE NOT ({alive})"), [now_ms])? as u64;
        removed += self.enforce_limits(now_ms)?;
        Ok(removed)
    }

    /// Evicts what `limit_victims` names under the current rules.
    fn enforce_limits(&mut self, now_ms: i64) -> Result<u64> {
        let ids = self.limit_victims(&self.settings.retention, now_ms)?;
        if ids.is_empty() {
            return Ok(0);
        }
        let tx = self.conn.transaction()?;
        for id in &ids {
            tx.execute("DELETE FROM items WHERE id = ?1", [id])?;
        }
        tx.commit()?;
        Ok(ids.len() as u64)
    }

    /// Items the count and size limits of `r` would evict at `now_ms`: the least recently used among those
    /// not yet expired, never pins or notes.
    fn limit_victims(&self, r: &RetentionConfig, now_ms: i64) -> Result<Vec<i64>> {
        let (max_items, max_bytes) = (u64::from(r.max_items), r.max_bytes);
        let alive = alive_sql(r);
        let eligible = format!("pinned = 0 AND kind <> {} AND {alive}", Kind::Note as i32);
        let count: i64 =
            self.conn.query_row(&format!("SELECT count(*) FROM items WHERE {eligible}"), [now_ms], |r| r.get(0))?;
        let total: i64 = self.conn.query_row(
            &format!("SELECT COALESCE(sum(size_bytes), 0) FROM items WHERE {alive}"),
            [now_ms],
            |r| r.get(0),
        )?;
        let mut excess = if max_items > 0 { (count as u64).saturating_sub(max_items) } else { 0 };
        let mut over = if max_bytes > 0 { (total as u64).saturating_sub(max_bytes) } else { 0 };
        let mut ids = Vec::new();
        if excess == 0 && over == 0 {
            return Ok(ids);
        }
        let mut st = self
            .conn
            .prepare(&format!("SELECT id, size_bytes FROM items WHERE {eligible} ORDER BY last_used_ms ASC, id ASC"))?;
        let mut rows = st.query([now_ms])?;
        while excess > 0 || over > 0 {
            let Some(row) = rows.next()? else { break };
            ids.push(row.get(0)?);
            excess = excess.saturating_sub(1);
            over = over.saturating_sub(row.get::<_, i64>(1)? as u64);
        }
        Ok(ids)
    }

    /// How many items visible now would be deleted if `r` replaced the current rules.
    pub fn preview_retention(&self, r: &RetentionConfig, now_ms: i64) -> Result<u64> {
        let r = Settings { retention: r.clone(), ..self.settings.clone() }.normalized().retention;
        let (alive_now, alive_then) = (alive_sql(&self.settings.retention), alive_sql(&r));
        let expiring: i64 = self.conn.query_row(
            &format!("SELECT count(*) FROM items WHERE {alive_now} AND NOT ({alive_then})"),
            [now_ms, now_ms],
            |r| r.get(0),
        )?;
        Ok(expiring as u64 + self.limit_victims(&r, now_ms)?.len() as u64)
    }

    pub fn stats(&self, now_ms: i64) -> Result<Stats> {
        let alive = alive_sql(&self.settings.retention);
        let sql = format!(
            "SELECT count(*), COALESCE(sum(pinned = 0 AND kind <> {}), 0), COALESCE(sum(size_bytes), 0)
             FROM items WHERE {alive}",
            Kind::Note as i32
        );
        Ok(self.conn.query_row(&sql, [now_ms], |r| {
            Ok(Stats { items: r.get::<_, i64>(0)? as u64, counted: r.get::<_, i64>(1)? as u64, bytes: r.get::<_, i64>(2)? as u64 })
        })?)
    }

    // ---------- reading ----------

    pub fn query(&self, raw: &str, tab: Tab, offset: u32, limit: u32, now_ms: i64, tz_offset_min: i32) -> Result<Page> {
        let q = query::parse(raw, now_ms, tz_offset_min);
        // Expired items are gone for the user even before the next purge removes them.
        let mut wh: Vec<String> = vec![alive_sql(&self.settings.retention)];
        let mut args: Vec<Box<dyn ToSql>> = vec![Box::new(now_ms)];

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
        let where_sql = format!("WHERE {}", wh.join(" AND "));

        let total: i64 = self.conn.query_row(
            &format!("SELECT count(*) FROM items {where_sql}"),
            params_from_iter(args.iter().map(|b| b.as_ref())),
            |r| r.get(0),
        )?;
        let limit = limit.clamp(1, 500);
        let sql = format!(
            "SELECT id, kind, created_ms, last_used_ms, pinned, source_app, title, substr(content, 1, ?), has_thumb,
                    width, height, size_bytes, file_count, {}, expires_ms IS NOT NULL
             FROM items {where_sql} ORDER BY pinned DESC, last_used_ms DESC, id DESC LIMIT ? OFFSET ?",
            expiry_sql(&self.settings.retention)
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
                    expires_ms: r.get(13)?,
                    expiry_set: r.get(14)?,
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

/// SQL for the instant an item goes away because of its age, NULL if it never does. A pin never expires; a
/// deadline chosen for the item wins over its category; notes have no category rule. This is the only
/// definition, shared by the list, the purge, the preview and the counts.
fn expiry_sql(r: &RetentionConfig) -> String {
    let mut s = String::from("CASE WHEN pinned = 1 THEN NULL WHEN expires_ms IS NOT NULL THEN expires_ms");
    for (kind, days) in [
        (Kind::Text, r.text_days),
        (Kind::Link, r.link_days),
        (Kind::Image, r.image_days),
        (Kind::File, r.file_days),
        (Kind::Video, r.video_days),
    ] {
        if days > 0 {
            s.push_str(&format!(" WHEN kind = {} THEN last_used_ms + {}", kind as i32, i64::from(days) * DAY_MS));
        }
    }
    s.push_str(" END");
    s
}

/// Condition true for items not yet expired at the instant bound to its single `?`.
fn alive_sql(r: &RetentionConfig) -> String {
    format!("COALESCE({}, {}) > ?", expiry_sql(r), i64::MAX)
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
    if v < 2 {
        // `expires_ms`: a deadline chosen for one item; NULL follows the category rule.
        conn.execute_batch("BEGIN; ALTER TABLE items ADD COLUMN expires_ms INTEGER; PRAGMA user_version = 2; COMMIT;")?;
    }
    Ok(())
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::filters::SecretKind;
    use crate::imaging::tests::dib;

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
        d.set_pinned(pinned, true, T0).unwrap();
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
        d.set_pinned(first, true, T0).unwrap();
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
        d.set_pinned(p, true, T0).unwrap();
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

    const HOUR: i64 = 60 * 60 * 1000;

    fn visible(d: &Db, now: i64) -> Vec<i64> {
        d.query("", Tab::All, 0, 50, now, 0).unwrap().items.iter().map(|i| i.id).collect()
    }

    fn summary(d: &Db, id: i64, now: i64) -> ItemSummary {
        d.query("", Tab::All, 0, 50, now, 0).unwrap().items.into_iter().find(|i| i.id == id).expect("item listed")
    }

    #[test]
    fn version_1_database_is_upgraded_in_place() {
        let dir = tempfile::tempdir().unwrap();
        let path = dir.path().join("old.db");
        let id = {
            let mut d = Db::open(&path, &K).unwrap();
            let id = stored(d.ingest_text("scritto con la 1.1.0", None, T0).unwrap());
            d.conn.execute_batch("ALTER TABLE items DROP COLUMN expires_ms; PRAGMA user_version = 1;").unwrap();
            id
        };
        let d = Db::open(&path, &K).unwrap();
        assert_eq!(visible(&d, T0), vec![id]);
        assert_eq!(d.query("scritto", Tab::All, 0, 10, T0, 0).unwrap().total, 1, "search index survives");
        assert!(!summary(&d, id, T0).expiry_set);
    }

    #[test]
    fn expired_items_disappear_before_any_purge() {
        let mut d = db();
        let by_rule = stored(d.ingest_text("regola", None, T0 - 31 * DAY_MS).unwrap());
        let by_hand = stored(d.ingest_text("a mano", None, T0).unwrap());
        d.set_expiry(by_hand, Expiry::At(T0 + HOUR), T0).unwrap();
        assert_eq!(visible(&d, T0), vec![by_hand], "past the category rule");
        assert_eq!(visible(&d, T0 + HOUR), Vec::<i64>::new(), "past its own instant");
        assert_eq!(d.query("", Tab::All, 0, 50, T0 + HOUR, 0).unwrap().total, 0);
        assert_eq!(d.count().unwrap(), 2, "still stored until purge");
        assert_eq!(d.purge(T0 + HOUR).unwrap(), 2);
        assert!(d.content(by_rule).is_err() && d.content(by_hand).is_err());
    }

    #[test]
    fn list_reports_when_an_item_will_go() {
        let mut d = db();
        let text = stored(d.ingest_text("testo", None, T0).unwrap());
        let image = stored(d.ingest_image(&dib(2, 2, [1, 1, 1]), ImageFormat::Dib, None, T0).unwrap());
        let note = d.upsert_note(None, "", "nota", T0).unwrap();
        assert_eq!(summary(&d, text, T0).expires_ms, Some(T0 + 30 * DAY_MS));
        assert_eq!(summary(&d, image, T0).expires_ms, Some(T0 + 7 * DAY_MS));
        assert_eq!(summary(&d, note, T0).expires_ms, None);
        d.set_expiry(text, Expiry::At(T0 + HOUR), T0).unwrap();
        let s = summary(&d, text, T0);
        assert_eq!((s.expires_ms, s.expiry_set), (Some(T0 + HOUR), true));
    }

    /// Taking the protection off something old must not delete it on the spot.
    #[test]
    fn an_old_item_that_loses_its_pin_starts_its_days_over() {
        let mut d = db();
        let long_ago = T0 - 40 * DAY_MS;
        let unpinned = stored(d.ingest_text("fissata", None, long_ago).unwrap());
        let by_rule = stored(d.ingest_text("a regola", None, long_ago).unwrap());
        let recent = stored(d.ingest_text("recente", None, T0 - DAY_MS).unwrap());
        for id in [unpinned, by_rule, recent] {
            d.set_pinned(id, true, long_ago).unwrap();
        }
        d.set_pinned(unpinned, false, T0).unwrap();
        d.set_expiry(by_rule, Expiry::Rule, T0).unwrap();
        d.set_pinned(recent, false, T0).unwrap();
        assert_eq!(d.purge(T0).unwrap(), 0);
        assert_eq!(summary(&d, unpinned, T0).expires_ms, Some(T0 + 30 * DAY_MS));
        assert_eq!(summary(&d, by_rule, T0).expires_ms, Some(T0 + 30 * DAY_MS));
        assert_eq!(summary(&d, recent, T0).expires_ms, Some(T0 + 29 * DAY_MS), "a live item keeps its age");
    }

    #[test]
    fn a_note_saved_after_its_deadline_is_kept() {
        let mut d = db();
        let note = d.upsert_note(None, "", "bozza", T0).unwrap();
        d.set_expiry(note, Expiry::At(T0 + HOUR), T0).unwrap();
        d.upsert_note(Some(note), "", "prima della scadenza", T0 + 1).unwrap();
        assert_eq!(summary(&d, note, T0 + 1).expires_ms, Some(T0 + HOUR), "a deadline still ahead stays");
        d.upsert_note(Some(note), "", "scritta dopo", T0 + 2 * HOUR).unwrap();
        assert_eq!(summary(&d, note, T0 + 2 * HOUR).expires_ms, None);
        assert_eq!(d.purge(T0 + 2 * HOUR).unwrap(), 0);
    }

    #[test]
    fn own_expiry_choices_and_pins() {
        let mut d = db();
        let id = stored(d.ingest_text("voce", None, T0).unwrap());
        d.set_expiry(id, Expiry::Never, T0).unwrap();
        let s = summary(&d, id, T0);
        assert_eq!((s.pinned, s.expires_ms, s.expiry_set), (true, None, false), "never is a pin");
        d.set_expiry(id, Expiry::At(T0 + HOUR), T0).unwrap();
        assert!(!summary(&d, id, T0).pinned, "a deadline removes the pin");
        d.set_pinned(id, true, T0).unwrap();
        d.set_pinned(id, false, T0).unwrap();
        assert!(!summary(&d, id, T0).expiry_set, "pinning forgets the deadline");
        d.set_expiry(id, Expiry::At(T0 + HOUR), T0).unwrap();
        d.set_expiry(id, Expiry::Rule, T0).unwrap();
        assert_eq!(summary(&d, id, T0).expires_ms, Some(T0 + 30 * DAY_MS));
        assert_eq!(d.set_expiry(9999, Expiry::Rule, T0), Err(DbError::NotFound));
    }

    #[test]
    fn own_expiry_also_removes_notes() {
        let mut d = db();
        let note = d.upsert_note(None, "", "temporanea", T0).unwrap();
        d.set_expiry(note, Expiry::At(T0 + HOUR), T0).unwrap();
        assert_eq!(d.purge(T0 + 2 * HOUR).unwrap(), 1);
        assert!(d.content(note).is_err());
    }

    #[test]
    fn copying_again_revives_an_expired_item() {
        let mut d = db();
        let id = stored(d.ingest_text("di nuovo", None, T0).unwrap());
        d.set_expiry(id, Expiry::At(T0 + 5 * HOUR), T0).unwrap();
        d.ingest_text("di nuovo", None, T0 + HOUR).unwrap();
        assert!(summary(&d, id, T0 + HOUR).expiry_set, "a deadline still ahead is kept");
        assert_eq!(d.ingest_text("di nuovo", None, T0 + 6 * HOUR).unwrap(), IngestOutcome::Duplicate(id));
        assert!(!summary(&d, id, T0 + 6 * HOUR).expiry_set);
    }

    #[test]
    fn expired_items_do_not_push_out_live_ones() {
        let mut d = db();
        let mut s = d.settings().clone();
        s.retention.max_items = 2;
        d.set_settings(s).unwrap();
        let live = stored(d.ingest_text("viva", None, T0).unwrap());
        let gone = stored(d.ingest_text("scaduta", None, T0 + 1).unwrap());
        d.set_expiry(gone, Expiry::At(T0 + 2), T0).unwrap();
        let newest = stored(d.ingest_text("nuova", None, T0 + 3).unwrap());
        assert_eq!(visible(&d, T0 + 3), vec![newest, live]);
    }

    #[test]
    fn preview_counts_exactly_what_the_change_deletes() {
        let seeded = || {
            let mut d = db();
            for age in [20, 10, 5, 3, 2, 1] {
                d.ingest_text(&format!("voce numero {age}"), None, T0 - age * DAY_MS).unwrap();
            }
            d.upsert_note(None, "", "nota", T0 - 100 * DAY_MS).unwrap();
            d
        };
        for (days, max_items, max_bytes, expected) in [(15, 0, 0, 1), (0, 2, 0, 4), (0, 0, 29, 5), (4, 2, 0, 4), (365, 0, 0, 0)] {
            let mut d = seeded();
            let r = RetentionConfig { text_days: days, max_items, max_bytes, ..RetentionConfig::default() };
            assert_eq!(d.preview_retention(&r, T0).unwrap(), expected, "days {days} items {max_items} bytes {max_bytes}");
            assert_eq!(d.count().unwrap(), 7, "a preview never deletes");
            let mut s = d.settings().clone();
            s.retention = r;
            d.set_settings(s).unwrap();
            assert_eq!(d.purge(T0).unwrap(), expected, "the purge does what the preview said");
        }
    }

    #[test]
    fn preview_ignores_items_that_are_already_expired() {
        let mut d = db();
        d.ingest_text("già scaduta", None, T0 - 40 * DAY_MS).unwrap();
        d.ingest_text("viva", None, T0).unwrap();
        let current = d.settings().retention.clone();
        assert_eq!(d.preview_retention(&current, T0).unwrap(), 0);
    }

    #[test]
    fn stats_count_only_what_is_still_there() {
        let mut d = db();
        d.ingest_text("scaduta", None, T0 - 31 * DAY_MS).unwrap();
        d.ingest_text("abc", None, T0).unwrap();
        let p = stored(d.ingest_text("fissa", None, T0).unwrap());
        d.set_pinned(p, true, T0).unwrap();
        d.upsert_note(None, "", "nota", T0).unwrap();
        let s = d.stats(T0).unwrap();
        assert_eq!((s.items, s.counted, s.bytes), (3, 1, 3 + 5 + 4));
    }

    #[test]
    fn sensitive_apps_are_left_out_until_switched_off() {
        let mut d = db();
        assert_eq!(d.ingest_text("a", Some("KeePassXC.exe"), T0).unwrap(), IngestOutcome::ExcludedApp);
        assert_eq!(d.ingest_files(&[r"C:\x.txt"], Some("bitwarden.exe"), T0).unwrap(), IngestOutcome::ExcludedApp);
        assert_eq!(d.ingest_image(&dib(2, 2, [0, 0, 0]), ImageFormat::Dib, Some("trezor suite.exe"), T0).unwrap(), IngestOutcome::ExcludedApp);
        assert_eq!(d.ingest_text("b", Some("electrum-4.5.5.exe"), T0).unwrap(), IngestOutcome::ExcludedApp);
        assert!(matches!(d.ingest_text("c", Some("notepad.exe"), T0).unwrap(), IngestOutcome::Stored(_)));

        let mut s = d.settings().clone();
        s.sensitive.wallets = false;
        d.set_settings(s).unwrap();
        assert!(matches!(d.ingest_text("d", Some("electrum-4.5.5.exe"), T0).unwrap(), IngestOutcome::Stored(_)));
        assert_eq!(d.ingest_text("e", Some("keepass.exe"), T0).unwrap(), IngestOutcome::ExcludedApp);

        let mut s = d.settings().clone();
        s.sensitive.enabled = false;
        d.set_settings(s).unwrap();
        assert!(matches!(d.ingest_text("f", Some("keepass.exe"), T0).unwrap(), IngestOutcome::Stored(_)));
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

    #[test]
    fn settings_stay_saved_when_the_purge_after_them_fails() {
        let mut d = db();
        d.ingest_text("old text", None, T0 - 31 * DAY_MS).unwrap();
        d.conn
            .execute_batch("CREATE TRIGGER stuck BEFORE DELETE ON items BEGIN SELECT RAISE(ABORT, 'stuck'); END")
            .unwrap();
        let wanted = Settings { paused: true, ..d.settings().clone() };
        d.apply_settings(wanted, T0).unwrap();
        assert!(d.settings().paused);
        assert!(d.purge(T0).is_err(), "the trigger must make the purge fail");
    }
}
