//! Secret detection. Returns only a category, never the matched content.

use regex::Regex;
use serde::{Deserialize, Serialize};
use std::sync::LazyLock;

#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
#[repr(i32)]
pub enum SecretKind {
    Password = 1,
    Token = 2,
    ApiKey = 3,
    Card = 4,
    Iban = 5,
}

/// Which detectors are active. `true` means "detect and do not save".
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(default, rename_all = "camelCase")]
pub struct FilterConfig {
    pub passwords: bool,
    pub tokens: bool,
    pub api_keys: bool,
    pub cards: bool,
    pub ibans: bool,
}

impl Default for FilterConfig {
    fn default() -> Self {
        Self { passwords: true, tokens: true, api_keys: true, cards: true, ibans: true }
    }
}

/// Texts longer than this are only scanned for structured secrets, not passwords.
const PASSWORD_MAX_LEN: usize = 64;
const PASSWORD_MIN_LEN: usize = 8;
/// Upper bound of scanned bytes; secrets past this point are not looked for.
const SCAN_LIMIT: usize = 256 * 1024;

static API_KEY_RES: LazyLock<Vec<Regex>> = LazyLock::new(|| {
    [
        r"\b(?:AKIA|ASIA|ABIA|ACCA)[0-9A-Z]{16}\b",               // AWS access key id
        r"\bgh[pousr]_[A-Za-z0-9]{36,255}\b",                     // GitHub tokens
        r"\bgithub_pat_[A-Za-z0-9_]{60,255}\b",                   // GitHub fine-grained
        r"\bglpat-[0-9A-Za-z_\-]{20,}\b",                         // GitLab
        r"\bxox[baprs]-[A-Za-z0-9\-]{10,}\b",                     // Slack
        r"https://hooks\.slack\.com/services/[A-Za-z0-9/_\-]{20,}", // Slack webhook
        r"\bsk-ant-[A-Za-z0-9_\-]{20,}\b",                        // Anthropic
        r"\bsk-(?:proj-|svcacct-)?[A-Za-z0-9_\-]{20,}\b",         // OpenAI style
        r"\bAIza[0-9A-Za-z_\-]{35}\b",                            // Google API key
        r"\b[rs]k_(?:live|test)_[0-9A-Za-z]{16,}\b",              // Stripe
        r"\bnpm_[A-Za-z0-9]{36}\b",                               // npm
        r"\bhf_[A-Za-z0-9]{30,}\b",                               // Hugging Face
        r"\bSG\.[A-Za-z0-9_\-]{16,}\.[A-Za-z0-9_\-]{16,}\b",      // SendGrid
        r"(?i)\bAccountKey=[A-Za-z0-9+/=]{40,}",                  // Azure storage
        r"-----BEGIN (?:[A-Z]+ )*PRIVATE KEY(?: BLOCK)?-----",    // PEM / PGP private keys
        r#"(?i)\b(?:api[_\-]?key|secret|client[_\-]?secret|access[_\-]?key|auth[_\-]?token|password|passwd|pwd)\b["']?\s*[:=]\s*["']?[^\s"']{8,}"#,
    ]
    .iter()
    .map(|p| Regex::new(p).expect("valid api key regex"))
    .collect()
});

static TOKEN_RES: LazyLock<Vec<Regex>> = LazyLock::new(|| {
    [
        r"\beyJ[A-Za-z0-9_\-]{8,}\.eyJ[A-Za-z0-9_\-]{8,}\.[A-Za-z0-9_\-]{8,}", // JWT
        r"(?i)\bbearer\s+[A-Za-z0-9._~+/\-]{20,}=*",                          // Bearer header
        r"\b[A-Za-z0-9_\-]{24}\.[A-Za-z0-9_\-]{6}\.[A-Za-z0-9_\-]{27,}\b",    // Discord bot
    ]
    .iter()
    .map(|p| Regex::new(p).expect("valid token regex"))
    .collect()
});

/// 13-19 digits, optionally grouped by single spaces or dashes.
/// ASCII classes only: `(?i)[A-Z]` would also match Unicode letters such as U+212A (Kelvin sign).
static IBAN_RE: LazyLock<Regex> =
    LazyLock::new(|| Regex::new(r"\b([A-Za-z]{2}[0-9]{2}(?:[ ]?[A-Za-z0-9]){11,30})\b").unwrap());

pub fn detect(text: &str, cfg: &FilterConfig) -> Option<SecretKind> {
    let text = truncate_at_char(text, SCAN_LIMIT);
    if cfg.api_keys && API_KEY_RES.iter().any(|r| r.is_match(text)) {
        return Some(SecretKind::ApiKey);
    }
    if cfg.tokens && TOKEN_RES.iter().any(|r| r.is_match(text)) {
        return Some(SecretKind::Token);
    }
    if cfg.cards && contains_card(text) {
        return Some(SecretKind::Card);
    }
    if cfg.ibans && contains_iban(text) {
        return Some(SecretKind::Iban);
    }
    if cfg.passwords && looks_like_password(text) {
        return Some(SecretKind::Password);
    }
    None
}

fn truncate_at_char(s: &str, max: usize) -> &str {
    if s.len() <= max {
        return s;
    }
    let mut end = max;
    while !s.is_char_boundary(end) {
        end -= 1;
    }
    &s[..end]
}

pub fn luhn_valid(digits: &[u8]) -> bool {
    if digits.len() < 13 || digits.len() > 19 {
        return false;
    }
    let mut sum = 0u32;
    for (i, &d) in digits.iter().rev().enumerate() {
        let mut v = u32::from(d);
        if i % 2 == 1 {
            v *= 2;
            if v > 9 {
                v -= 9;
            }
        }
        sum += v;
    }
    sum % 10 == 0
}

/// Known issuer prefixes, so random Luhn-valid numbers (order ids...) pass less often.
fn card_prefix_plausible(d: &[u8]) -> bool {
    let n = |k: usize| d.iter().take(k).fold(0u32, |a, &x| a * 10 + u32::from(x));
    match d[0] {
        4 => true,                                         // Visa
        5 => (51..=55).contains(&n(2)),                    // Mastercard
        2 => (2221..=2720).contains(&n(4)),                // Mastercard 2-series
        3 => matches!(n(2), 34 | 37 | 36 | 38 | 30 | 35),  // Amex, Diners, JCB
        6 => n(4) == 6011 || n(2) == 65 || (644..=649).contains(&n(3)) || n(2) == 62, // Discover, UnionPay
        _ => false,
    }
}

/// Scans digit runs where single spaces or dashes may separate digit groups. Any other character ends a
/// run. Inside a run every span of consecutive groups with 13-19 digits is checked, so a card next to
/// another number ("1234567890123 4111 1111 1111 1111") is still found.
fn contains_card(text: &str) -> bool {
    let b = text.as_bytes();
    let mut i = 0;
    while i < b.len() {
        if !b[i].is_ascii_digit() {
            i += 1;
            continue;
        }
        let mut groups: Vec<Vec<u8>> = vec![Vec::new()];
        while i < b.len() {
            if b[i].is_ascii_digit() {
                groups.last_mut().unwrap().push(b[i] - b'0');
                i += 1;
            } else if (b[i] == b' ' || b[i] == b'-') && i + 1 < b.len() && b[i + 1].is_ascii_digit() {
                groups.push(Vec::new());
                i += 1;
            } else {
                break;
            }
        }
        for start in 0..groups.len() {
            let mut digits: Vec<u8> = Vec::with_capacity(19);
            for g in &groups[start..] {
                digits.extend_from_slice(g);
                if digits.len() > 19 {
                    break;
                }
                if digits.len() >= 13 && card_prefix_plausible(&digits) && luhn_valid(&digits) {
                    return true;
                }
            }
        }
    }
    false
}

/// IBAN lengths per country (ISO 13616 registry).
fn iban_length(country: &str) -> Option<usize> {
    Some(match country {
        "AD" => 24, "AE" => 23, "AL" => 28, "AT" => 20, "AZ" => 28, "BA" => 20, "BE" => 16,
        "BG" => 22, "BH" => 22, "BI" => 27, "BR" => 29, "BY" => 28, "CH" => 21, "CR" => 22,
        "CY" => 28, "CZ" => 24, "DE" => 22, "DJ" => 27, "DK" => 18, "DO" => 28, "EE" => 20,
        "EG" => 29, "ES" => 24, "FI" => 18, "FK" => 18, "FO" => 18, "FR" => 27, "GB" => 22,
        "GE" => 22, "GI" => 23, "GL" => 18, "GR" => 27, "GT" => 28, "HR" => 21, "HU" => 28,
        "IE" => 22, "IL" => 23, "IQ" => 23, "IS" => 26, "IT" => 27, "JO" => 30, "KW" => 30,
        "KZ" => 20, "LB" => 28, "LC" => 32, "LI" => 21, "LT" => 20, "LU" => 20, "LV" => 21,
        "LY" => 25, "MC" => 27, "MD" => 24, "ME" => 22, "MK" => 19, "MN" => 20, "MR" => 27,
        "MT" => 31, "MU" => 30, "NI" => 28, "NL" => 18, "NO" => 15, "OM" => 23, "PK" => 24,
        "PL" => 28, "PS" => 29, "PT" => 25, "QA" => 29, "RO" => 24, "RS" => 22, "RU" => 33,
        "SA" => 24, "SC" => 31, "SD" => 18, "SE" => 24, "SI" => 19, "SK" => 24, "SM" => 27,
        "SO" => 23, "ST" => 25, "SV" => 28, "TL" => 23, "TN" => 24, "TR" => 26, "UA" => 29,
        "VA" => 22, "VG" => 24, "XK" => 20, "YE" => 30,
        _ => return None,
    })
}

pub fn iban_valid(candidate: &str) -> bool {
    let s: String = candidate.chars().filter(|c| !c.is_whitespace()).collect::<String>().to_ascii_uppercase();
    if s.len() < 15 || !s.is_ascii() {
        return false;
    }
    match iban_length(&s[..2]) {
        Some(len) if len == s.len() => {}
        _ => return false,
    }
    let rearranged = s[4..].bytes().chain(s[..4].bytes());
    let mut rem: u32 = 0;
    for b in rearranged {
        let v = match b {
            b'0'..=b'9' => u32::from(b - b'0'),
            b'A'..=b'Z' => u32::from(b - b'A') + 10,
            _ => return false,
        };
        rem = if v >= 10 { (rem * 100 + v) % 97 } else { (rem * 10 + v) % 97 };
    }
    rem == 1
}

fn contains_iban(text: &str) -> bool {
    // Candidates may overlap ("Rif RM12 IT60 X054..."): after each one, search again from the next
    // character instead of from the end of the match.
    let mut pos = 0;
    while let Some(c) = IBAN_RE.captures_at(text, pos) {
        let m = c.get(1).unwrap();
        let compact: String = m.as_str().chars().filter(|c| !c.is_whitespace()).collect();
        let upper = compact.to_ascii_uppercase();
        // `get` instead of slicing: never panics on a non-character boundary.
        if iban_length(upper.get(..2).unwrap_or("")).is_some_and(|len| upper.get(..len).is_some_and(iban_valid)) {
            return true;
        }
        pos = m.start() + text[m.start()..].chars().next().map_or(1, char::len_utf8);
    }
    false
}

/// Strict heuristic: a single short token mixing character classes with high entropy.
pub fn looks_like_password(text: &str) -> bool {
    let t = text.trim();
    let len = t.chars().count();
    if !(PASSWORD_MIN_LEN..=PASSWORD_MAX_LEN).contains(&len) || t.chars().any(char::is_whitespace) {
        return false;
    }
    let url = t.contains("://") || t.starts_with("www.");
    let path = t.contains('\\') || (t.matches('/').count() >= 2);
    let email = t.contains('@') && t.rsplit('@').next().is_some_and(|d| d.contains('.'));
    if url || path || email {
        return false;
    }
    let has_lower = t.chars().any(|c| c.is_lowercase());
    let has_upper = t.chars().any(|c| c.is_uppercase());
    let has_digit = t.chars().any(|c| c.is_ascii_digit());
    let has_symbol = t.chars().any(|c| !c.is_alphanumeric());
    let classes = [has_lower, has_upper, has_digit, has_symbol].iter().filter(|&&b| b).count();
    if classes < 3 {
        return false;
    }
    // Identifiers like "getUserById2" or "Hello_World1" are common in code; require entropy.
    shannon_bits(t) >= 3.0 && !looks_like_identifier(t)
}

fn looks_like_identifier(t: &str) -> bool {
    // camelCase / snake_case words with at most a trailing number: letters, '_' and digits at end only.
    let core = t.trim_end_matches(|c: char| c.is_ascii_digit());
    !core.is_empty()
        && core.chars().all(|c| c.is_ascii_alphabetic() || c == '_' || c == '.' || c == '-')
        && core.chars().filter(|c| !c.is_ascii_alphabetic()).count() <= 2
}

fn shannon_bits(s: &str) -> f64 {
    let mut counts = std::collections::HashMap::new();
    let mut n = 0f64;
    for c in s.chars() {
        *counts.entry(c).or_insert(0u32) += 1;
        n += 1.0;
    }
    counts.values().map(|&c| {
        let p = f64::from(c) / n;
        -p * p.log2()
    }).sum()
}

#[cfg(test)]
mod tests {
    use super::*;

    fn d(s: &str) -> Option<SecretKind> {
        detect(s, &FilterConfig::default())
    }

    #[test]
    fn luhn() {
        assert!(luhn_valid(&[4, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1]));
        assert!(!luhn_valid(&[4, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 2]));
    }

    #[test]
    fn cards() {
        assert_eq!(d("4111 1111 1111 1111"), Some(SecretKind::Card));
        assert_eq!(d("carta: 5555-5555-5555-4444 scad 12/29"), Some(SecretKind::Card));
        assert_eq!(d("378282246310005"), Some(SecretKind::Card)); // Amex
        assert_eq!(d("4111 1111 1111 1112"), None); // bad Luhn
        assert_eq!(d("ordine 9999999999999995"), None); // Luhn ok, no issuer
        assert_eq!(d("tel 3331234567"), None);
    }

    #[test]
    fn ibans() {
        assert_eq!(d("IT60X0542811101000000123456"), Some(SecretKind::Iban));
        assert_eq!(d("IBAN: IT60 X054 2811 1010 0000 0123 456 grazie"), Some(SecretKind::Iban));
        assert_eq!(d("GB82WEST12345698765432"), Some(SecretKind::Iban));
        assert_eq!(d("DE89370400440532013000"), Some(SecretKind::Iban));
        assert_eq!(d("IT60X0542811101000000123457"), None); // bad checksum
        assert_eq!(d("XX60X0542811101000000123456"), None); // unknown country
    }

    #[test]
    fn api_keys() {
        assert_eq!(d("AKIAIOSFODNN7EXAMPLE"), Some(SecretKind::ApiKey));
        assert_eq!(d("ghp_abcdefghijklmnopqrstuvwxyzABCDEFGHIJ"), Some(SecretKind::ApiKey));
        assert_eq!(d("export OPENAI=sk-proj-abcDEF1234567890abcdefXYZ"), Some(SecretKind::ApiKey));
        assert_eq!(d("sk-ant-api03-abcdefghijklmnopqrstuvwxyz"), Some(SecretKind::ApiKey));
        assert_eq!(d("AIzaSyA1234567890abcdefghijklmnopqrstuv"), Some(SecretKind::ApiKey));
        assert_eq!(d("-----BEGIN OPENSSH PRIVATE KEY-----\nabc"), Some(SecretKind::ApiKey));
        assert_eq!(d("-----BEGIN PRIVATE KEY-----"), Some(SecretKind::ApiKey));
        assert_eq!(d("api_key = \"q8Zr2LmN0pXc\""), Some(SecretKind::ApiKey));
        assert_eq!(d("password: hunter22hunter"), Some(SecretKind::ApiKey));
        assert_eq!(d("-----BEGIN PUBLIC KEY-----"), None);
        assert_eq!(d("the secret of success"), None);
    }

    #[test]
    fn tokens() {
        let jwt = "eyJhbGciOiJIUzI1NiJ9.eyJzdWIiOiIxMjM0NTY3ODkwIn0.dozjgNryP4J3jVmNHl0w5N_XgL0n3I9PlFUP0THsR8U";
        assert_eq!(d(jwt), Some(SecretKind::Token));
        assert_eq!(d("Authorization: Bearer abcdefghijklmnopqrstuvwxyz012345"), Some(SecretKind::Token));
    }

    #[test]
    fn passwords() {
        assert_eq!(d("Tr0ub4dor&3"), Some(SecretKind::Password));
        assert_eq!(d("x7#Kp9!vQ2"), Some(SecretKind::Password));
        assert_eq!(d("ciao come stai"), None);
        assert_eq!(d("https://Example.com/A1"), None);
        assert_eq!(d("mario.rossi@Mail1.it"), None);
        assert_eq!(d("getUserById2"), None);
        assert_eq!(d("C:\\Users\\Me1"), None);
        assert_eq!(d("12345678"), None);
        assert_eq!(d("Hello"), None);
    }

    #[test]
    fn neighbouring_numbers_and_unicode() {
        assert_eq!(d("1234567890123,4111111111111111"), Some(SecretKind::Card));
        assert_eq!(d("ordini 1234567890123 4111 1111 1111 1111"), Some(SecretKind::Card));
        assert_eq!(d("ordine 9999999999999995 9999999999999995"), None);
        assert_eq!(d("\u{212A}T60X0542811101000000123456"), None, "Kelvin sign is not K");
        assert_eq!(d("Rif RM12 IT60 X054 2811 1010 0000 0123 456"), Some(SecretKind::Iban), "overlapping candidate");
        assert_ne!(d("IT60X054281110100000012345\u{e9}"), Some(SecretKind::Iban), "no panic, no false IBAN");
    }

    #[test]
    fn config_disables_detectors() {
        let off = FilterConfig { passwords: false, tokens: false, api_keys: false, cards: false, ibans: false };
        assert_eq!(detect("4111 1111 1111 1111", &off), None);
        assert_eq!(detect("Tr0ub4dor&3", &off), None);
        let only_cards = FilterConfig { cards: true, ..off };
        assert_eq!(detect("4111 1111 1111 1111", &only_cards), Some(SecretKind::Card));
    }

    #[test]
    fn long_and_unicode_input_does_not_panic() {
        let s = "è".repeat(SCAN_LIMIT);
        assert_eq!(d(&s), None);
    }
}
