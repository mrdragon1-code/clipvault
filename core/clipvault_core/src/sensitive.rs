//! Apps whose clipboard is never recorded: a list shipped with the program, nothing is downloaded.
//!
//! File names in `data/sensitive-apps.json` are lowercase; one `*` stands for a version number. Wallet and
//! authenticator names come from the projects' own build files or documentation, password manager names from
//! a published blocklist. Browser extensions cannot be told apart from their browser and are not covered.

use crate::settings::SensitiveConfig;
use serde::{Deserialize, Serialize};
use std::sync::OnceLock;

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct Category {
    pub category: String,
    pub apps: Vec<String>,
}

/// The categories of the shipped list. A malformed file fails the tests, so it never reaches a user.
pub fn categories() -> &'static [Category] {
    static LIST: OnceLock<Vec<Category>> = OnceLock::new();
    LIST.get_or_init(|| serde_json::from_str(include_str!("../data/sensitive-apps.json")).unwrap_or_default())
}

/// True when `app` (an executable name) is in a category the user left switched on.
pub fn matches(config: &SensitiveConfig, app: &str) -> bool {
    if !config.enabled {
        return false;
    }
    let app = app.to_lowercase();
    categories().iter().filter(|c| config.includes(&c.category)).any(|c| c.apps.iter().any(|e| name_matches(e, &app)))
}

fn name_matches(entry: &str, app: &str) -> bool {
    match entry.split_once('*') {
        Some((start, end)) => app.len() > start.len() + end.len() && app.starts_with(start) && app.ends_with(end),
        None => entry == app,
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn the_shipped_list_is_well_formed() {
        let all = categories();
        assert_eq!(all.iter().map(|c| c.category.as_str()).collect::<Vec<_>>(), ["passwordManagers", "authenticators", "wallets"]);
        let mut seen = std::collections::HashSet::new();
        for c in all {
            assert!(!c.apps.is_empty(), "{}", c.category);
            for a in &c.apps {
                assert!(a.ends_with(".exe") && *a == a.to_lowercase() && a.trim() == a, "{a}");
                assert!(a.matches('*').count() <= 1, "{a}");
                assert!(seen.insert(a.clone()), "listed twice: {a}");
            }
        }
    }

    #[test]
    fn a_star_matches_any_version_and_nothing_else() {
        assert!(name_matches("electrum-*.exe", "electrum-4.5.5.exe"));
        assert!(!name_matches("electrum-*.exe", "electrum.exe"));
        assert!(!name_matches("electrum-*.exe", "electrumx.exe"));
        assert!(name_matches("keepass.exe", "keepass.exe"));
        assert!(!name_matches("keepass.exe", "notkeepass.exe"));
    }
}
