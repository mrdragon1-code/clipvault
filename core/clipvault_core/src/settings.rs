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

/// Built-in exclusion of password managers, authenticators and crypto wallets (see `sensitive`).
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(default, rename_all = "camelCase")]
pub struct SensitiveConfig {
    pub enabled: bool,
    pub password_managers: bool,
    pub authenticators: bool,
    pub wallets: bool,
}

impl Default for SensitiveConfig {
    fn default() -> Self {
        Self { enabled: true, password_managers: true, authenticators: true, wallets: true }
    }
}

impl SensitiveConfig {
    pub fn includes(&self, category: &str) -> bool {
        match category {
            "passwordManagers" => self.password_managers,
            "authenticators" => self.authenticators,
            "wallets" => self.wallets,
            _ => false,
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
    pub sensitive: SensitiveConfig,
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
    /// BCP-47 tag chosen by the user; empty follows Windows.
    pub language: String,
    /// Colour preset name.
    pub preset: String,
    /// "#RRGGBB"; empty uses the preset's own accent.
    pub accent: String,
    /// "auto" | "mica" | "acrylic" | "solid"
    pub backdrop: String,
    /// "comfortable" | "compact"
    pub density: String,
}

impl Default for Settings {
    fn default() -> Self {
        Self {
            capture: CaptureConfig::default(),
            filters: FilterConfig::default(),
            retention: RetentionConfig::default(),
            excluded_apps: Vec::new(),
            sensitive: SensitiveConfig::default(),
            max_image_bytes: 20 * 1024 * 1024,
            start_with_windows: true,
            theme: "system".into(),
            hotkey: "Win+V".into(),
            paused: false,
            disable_windows_history: true,
            language: String::new(),
            preset: "windows".into(),
            accent: String::new(),
            backdrop: "auto".into(),
            density: "comfortable".into(),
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
        let tag = self.language.trim();
        self.language = if tag.len() <= 16 && tag.chars().all(|c| c.is_ascii_alphanumeric() || c == '-') {
            tag.to_string()
        } else {
            String::new()
        };
        let preset = self.preset.trim().to_lowercase();
        self.preset = if !preset.is_empty() && preset.len() <= 24 && preset.chars().all(|c| c.is_ascii_alphanumeric()) {
            preset
        } else {
            "windows".into()
        };
        let accent = self.accent.trim();
        self.accent = match accent.strip_prefix('#') {
            Some(hex) if hex.len() == 6 && hex.chars().all(|c| c.is_ascii_hexdigit()) => accent.to_ascii_uppercase(),
            _ => String::new(),
        };
        if !matches!(self.backdrop.as_str(), "auto" | "mica" | "acrylic" | "solid") {
            self.backdrop = "auto".into();
        }
        if !matches!(self.density.as_str(), "comfortable" | "compact") {
            self.density = "comfortable".into();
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
    fn settings_written_by_1_1_0_get_the_new_defaults() {
        let old = r#"{"capture":{"text":true},"filters":{},"retention":{"textDays":30},"excludedApps":[],"maxImageBytes":20971520,"startWithWindows":true,"theme":"dark","hotkey":"Win+V","paused":false,"disableWindowsHistory":true}"#;
        let s = serde_json::from_str::<Settings>(old).unwrap().normalized();
        assert_eq!(s.theme, "dark");
        assert!(s.sensitive.enabled && s.sensitive.password_managers && s.sensitive.authenticators && s.sensitive.wallets);
        assert_eq!((s.language.as_str(), s.preset.as_str(), s.accent.as_str()), ("", "windows", ""));
        assert_eq!((s.backdrop.as_str(), s.density.as_str()), ("auto", "comfortable"));
    }

    #[test]
    fn appearance_and_language_values_are_cleaned() {
        let s = Settings {
            language: " pt-BR ".into(),
            preset: "Carta".into(),
            accent: "#3b82a0".into(),
            backdrop: "mica".into(),
            density: "compact".into(),
            ..Settings::default()
        }
        .normalized();
        assert_eq!((s.language.as_str(), s.preset.as_str(), s.accent.as_str()), ("pt-BR", "carta", "#3B82A0"));
        assert_eq!((s.backdrop.as_str(), s.density.as_str()), ("mica", "compact"));
        let bad = Settings {
            language: "..\\x".into(),
            preset: "a b".into(),
            accent: "#12345é".into(),
            backdrop: "glass".into(),
            density: "tiny".into(),
            ..Settings::default()
        }
        .normalized();
        assert_eq!((bad.language.as_str(), bad.preset.as_str(), bad.accent.as_str()), ("", "windows", ""));
        assert_eq!((bad.backdrop.as_str(), bad.density.as_str()), ("auto", "comfortable"));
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
