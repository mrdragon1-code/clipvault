//! User settings, stored as one JSON document inside the encrypted database.

use crate::filters::FilterConfig;
use serde::{Deserialize, Serialize};

pub const DAY_MS: i64 = 24 * 60 * 60 * 1000;

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(default, rename_all = "camelCase")]
pub struct CaptureConfig {
    pub text: bool,
    pub links: bool,
    pub images: bool,
    pub files: bool,
    pub videos: bool,
}

impl Default for CaptureConfig {
    fn default() -> Self {
        Self { text: true, links: true, images: true, files: true, videos: true }
    }
}

/// Expiry in days per category (0 = never) plus global limits (0 = unlimited).
/// Pinned items and notes never expire and are never evicted.
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(default, rename_all = "camelCase")]
pub struct RetentionConfig {
    pub text_days: u32,
    pub link_days: u32,
    pub image_days: u32,
    pub file_days: u32,
    pub video_days: u32,
    pub max_items: u32,
    pub max_bytes: u64,
}

impl Default for RetentionConfig {
    fn default() -> Self {
        Self {
            text_days: 30,
            link_days: 30,
            image_days: 7,
            file_days: 30,
            video_days: 30,
            max_items: 10_000,
            max_bytes: 1024 * 1024 * 1024,
        }
    }
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(default, rename_all = "camelCase")]
pub struct Settings {
    pub capture: CaptureConfig,
    pub filters: FilterConfig,
    pub retention: RetentionConfig,
    /// Executable names (e.g. "keepass.exe"), compared case-insensitively.
    pub excluded_apps: Vec<String>,
    pub max_image_bytes: u64,
    // Values below are only used by the Windows shell side; kept here so all settings live in one encrypted place.
    pub start_with_windows: bool,
    /// "system" | "light" | "dark"
    pub theme: String,
    /// Global shortcut, e.g. "Win+V" or "Ctrl+Shift+V".
    pub hotkey: String,
    pub paused: bool,
    /// Turn off the built-in Windows clipboard history while ClipVault runs.
    pub disable_windows_history: bool,
}

impl Default for Settings {
    fn default() -> Self {
        Self {
            capture: CaptureConfig::default(),
            filters: FilterConfig::default(),
            retention: RetentionConfig::default(),
            excluded_apps: Vec::new(),
            max_image_bytes: 20 * 1024 * 1024,
            start_with_windows: true,
            theme: "system".into(),
            hotkey: "Win+V".into(),
            paused: false,
            disable_windows_history: true,
        }
    }
}

impl Settings {
    /// Clamp values into safe ranges and normalise lists.
    pub fn normalized(mut self) -> Self {
        let r = &mut self.retention;
        for d in [&mut r.text_days, &mut r.link_days, &mut r.image_days, &mut r.file_days, &mut r.video_days] {
            *d = (*d).min(3650);
        }
        r.max_items = r.max_items.min(1_000_000);
        self.max_image_bytes = self.max_image_bytes.clamp(1024 * 1024, 200 * 1024 * 1024);
        self.excluded_apps = self
            .excluded_apps
            .iter()
            .map(|a| a.trim().to_lowercase())
            .filter(|a| !a.is_empty())
            .collect();
        self.excluded_apps.sort();
        self.excluded_apps.dedup();
        if !matches!(self.theme.as_str(), "system" | "light" | "dark") {
            self.theme = "system".into();
        }
        if self.hotkey.trim().is_empty() {
            self.hotkey = "Win+V".into();
        }
        self
    }

    pub fn is_app_excluded(&self, app: &str) -> bool {
        let app = app.to_lowercase();
        self.excluded_apps.iter().any(|a| *a == app)
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn defaults_match_agreed_values() {
        let s = Settings::default();
        assert_eq!(s.retention.text_days, 30);
        assert_eq!(s.retention.image_days, 7);
        assert_eq!(s.retention.max_items, 10_000);
        assert_eq!(s.retention.max_bytes, 1 << 30);
        assert_eq!(s.max_image_bytes, 20 << 20);
        assert!(s.filters.passwords && s.filters.cards && s.filters.ibans);
    }

    #[test]
    fn partial_json_uses_defaults() {
        let s: Settings = serde_json::from_str(r#"{"theme":"dark","retention":{"textDays":3}}"#).unwrap();
        assert_eq!(s.theme, "dark");
        assert_eq!(s.retention.text_days, 3);
        assert_eq!(s.retention.image_days, 7);
    }

    #[test]
    fn normalize_cleans_values() {
        let s = Settings {
            excluded_apps: vec![" KeePass.exe ".into(), "keepass.exe".into(), "".into()],
            theme: "neon".into(),
            max_image_bytes: 1,
            ..Settings::default()
        }
        .normalized();
        assert_eq!(s.excluded_apps, vec!["keepass.exe"]);
        assert_eq!(s.theme, "system");
        assert_eq!(s.max_image_bytes, 1024 * 1024);
        assert!(s.is_app_excluded("KEEPASS.EXE"));
    }
}
