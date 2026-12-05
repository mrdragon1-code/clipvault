use serde::Serialize;

/// Serialized as its integer value so the C# side can map it to an enum directly.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
#[repr(i32)]
pub enum Kind {
    Text = 1,
    Link = 2,
    Image = 3,
    File = 4,
    Video = 5,
    Note = 6,
}

impl Serialize for Kind {
    fn serialize<S: serde::Serializer>(&self, s: S) -> Result<S::Ok, S::Error> {
        s.serialize_i32(*self as i32)
    }
}

impl Kind {
    pub fn from_i32(v: i32) -> Option<Self> {
        Some(match v {
            1 => Self::Text,
            2 => Self::Link,
            3 => Self::Image,
            4 => Self::File,
            5 => Self::Video,
            6 => Self::Note,
            _ => return None,
        })
    }

    pub fn from_name(s: &str) -> Option<Self> {
        Some(match s {
            "testo" | "text" => Self::Text,
            "link" | "url" => Self::Link,
            "immagine" | "immagini" | "image" | "img" => Self::Image,
            "file" | "files" => Self::File,
            "video" | "videos" => Self::Video,
            "nota" | "note" | "notes" => Self::Note,
            _ => return None,
        })
    }
}

/// Popup tabs. `Text` also shows links.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
#[repr(i32)]
pub enum Tab {
    All = 0,
    Text = 1,
    Images = 2,
    Videos = 3,
    Files = 4,
    Notes = 5,
}

impl Tab {
    pub fn from_i32(v: i32) -> Option<Self> {
        Some(match v {
            0 => Self::All,
            1 => Self::Text,
            2 => Self::Images,
            3 => Self::Videos,
            4 => Self::Files,
            5 => Self::Notes,
            _ => return None,
        })
    }

    pub fn kinds(self) -> &'static [Kind] {
        match self {
            Self::All => &[],
            Self::Text => &[Kind::Text, Kind::Link],
            Self::Images => &[Kind::Image],
            Self::Videos => &[Kind::Video],
            Self::Files => &[Kind::File],
            Self::Notes => &[Kind::Note],
        }
    }
}

/// What the user chose for how long one item stays.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum Expiry {
    /// Follow the rule of its category.
    Rule,
    /// Keep until deleted: the same as pinning.
    Never,
    /// Delete at this instant (Unix ms).
    At(i64),
}

impl Expiry {
    /// ABI form: -1 rule, 0 never, positive an instant.
    pub fn from_i64(v: i64) -> Option<Self> {
        Some(match v {
            -1 => Self::Rule,
            0 => Self::Never,
            t if t > 0 => Self::At(t),
            _ => return None,
        })
    }
}

/// What is stored and visible right now.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct Stats {
    pub items: u64,
    /// Items that count toward the item limit: neither pinned nor notes.
    pub counted: u64,
    pub bytes: u64,
}

/// Metadata row for the list. Never contains full content or blobs.
#[derive(Debug, Clone, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct ItemSummary {
    pub id: i64,
    pub kind: Kind,
    pub created_ms: i64,
    pub last_used_ms: i64,
    pub pinned: bool,
    pub source_app: Option<String>,
    pub title: Option<String>,
    /// First characters on one line (text, url, file names, note body).
    pub preview: String,
    pub has_thumb: bool,
    pub width: u32,
    pub height: u32,
    pub size_bytes: u64,
    pub file_count: u32,
    /// When it will be deleted because of its age (Unix ms); `None` if it will not.
    pub expires_ms: Option<i64>,
    /// That instant was chosen for this item instead of coming from its category.
    pub expiry_set: bool,
}

#[derive(Debug, Clone, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct Page {
    pub items: Vec<ItemSummary>,
    /// Matches ignoring paging, for "x results".
    pub total: u64,
}

/// What happened to a clipboard capture. Never carries content.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum IngestOutcome {
    Stored(i64),
    /// Same content already present; it moved to the top.
    Duplicate(i64),
    Filtered(crate::filters::SecretKind),
    ExcludedApp,
    CategoryDisabled,
    TooLarge,
    Empty,
}

const VIDEO_EXTS: &[&str] = &[
    // No "ts": far more often TypeScript than MPEG transport stream.
    "mp4", "m4v", "mkv", "mov", "avi", "wmv", "webm", "flv", "mpg", "mpeg", "3gp", "mts", "m2ts",
];

pub fn is_video_path(p: &str) -> bool {
    std::path::Path::new(p)
        .extension()
        .and_then(|e| e.to_str())
        .is_some_and(|e| VIDEO_EXTS.contains(&e.to_ascii_lowercase().as_str()))
}

/// A single-line http(s)/www string.
pub fn is_link(text: &str) -> bool {
    let t = text.trim();
    let lower = t.get(..8).unwrap_or(t).to_ascii_lowercase();
    t.len() <= 4096
        && !t.chars().any(char::is_whitespace)
        && (lower.starts_with("https://") || lower.starts_with("http://") || lower.starts_with("www."))
        && t.len() > 8
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn link_detection() {
        assert!(is_link("https://example.com/a?b=c"));
        assert!(is_link("  www.example.com  "));
        assert!(is_link("HTTP://EXAMPLE.COM"));
        assert!(!is_link("see https://example.com"));
        assert!(!is_link("ftp://x.y"));
        assert!(!is_link("https://"));
    }

    #[test]
    fn video_detection() {
        assert!(is_video_path(r"C:\v\clip.MP4"));
        assert!(!is_video_path(r"C:\v\doc.pdf"));
        assert!(!is_video_path(r"C:\v\noext"));
        assert!(!is_video_path(r"C:\src\app.ts"));
    }
}
