//! Search query parsing. Free text plus optional filters:
//! `app:chrome`, `tipo:immagine` / `type:image`, `data:2026-11-28`, `dal:2026-11-01`, `al:2026-11-30`,
//! `oggi` / `today`, `ieri` / `yesterday`.

use crate::model::Kind;
use crate::settings::DAY_MS;

#[derive(Debug, Default, Clone, PartialEq, Eq)]
pub struct ParsedQuery {
    /// Lowercased free-text terms, all must match.
    pub terms: Vec<String>,
    pub app: Option<String>,
    pub kind: Option<Kind>,
    /// Inclusive start, exclusive end, unix ms.
    pub from_ms: Option<i64>,
    pub to_ms: Option<i64>,
}

/// `tz_offset_min` is local time minus UTC in minutes (e.g. +60 for CET), so dates follow the user's calendar.
pub fn parse(raw: &str, now_ms: i64, tz_offset_min: i32) -> ParsedQuery {
    let tz_ms = i64::from(tz_offset_min) * 60_000;
    let local_day_start = |ms: i64| (ms + tz_ms).div_euclid(DAY_MS) * DAY_MS - tz_ms;
    let mut q = ParsedQuery::default();

    for token in tokenize(raw) {
        let lower = token.to_lowercase();
        if let Some((key, value)) = lower.split_once(':').filter(|(k, v)| !v.is_empty() && is_key(k)) {
            match key {
                "app" => q.app = Some(value.to_string()),
                "tipo" | "type" => match Kind::from_name(value) {
                    Some(k) => q.kind = Some(k),
                    None => q.terms.push(lower.clone()),
                },
                "data" | "date" | "dal" | "from" | "al" | "to" => match parse_date(value) {
                    Some(day) => {
                        let start = day * DAY_MS - tz_ms;
                        match key {
                            "dal" | "from" => q.from_ms = Some(start),
                            "al" | "to" => q.to_ms = Some(start + DAY_MS),
                            _ => {
                                q.from_ms = Some(start);
                                q.to_ms = Some(start + DAY_MS);
                            }
                        }
                    }
                    None => q.terms.push(lower.clone()),
                },
                _ => unreachable!(),
            }
            continue;
        }
        match lower.as_str() {
            "oggi" | "today" => {
                let s = local_day_start(now_ms);
                q.from_ms = Some(s);
                q.to_ms = Some(s + DAY_MS);
            }
            "ieri" | "yesterday" => {
                let s = local_day_start(now_ms) - DAY_MS;
                q.from_ms = Some(s);
                q.to_ms = Some(s + DAY_MS);
            }
            _ => q.terms.push(lower),
        }
    }
    q
}

fn is_key(k: &str) -> bool {
    matches!(k, "app" | "tipo" | "type" | "data" | "date" | "dal" | "from" | "al" | "to")
}

/// Whitespace split, with "double quoted phrases" kept together.
fn tokenize(raw: &str) -> Vec<String> {
    let mut out = Vec::new();
    let mut cur = String::new();
    let mut quoted = false;
    for c in raw.chars() {
        match c {
            '"' => {
                if quoted && !cur.is_empty() {
                    out.push(std::mem::take(&mut cur));
                }
                quoted = !quoted;
            }
            c if c.is_whitespace() && !quoted => {
                if !cur.is_empty() {
                    out.push(std::mem::take(&mut cur));
                }
            }
            c => cur.push(c),
        }
    }
    if !cur.is_empty() {
        out.push(cur);
    }
    out
}

/// "YYYY-MM-DD" or "DD/MM/YYYY" to days since the Unix epoch.
fn parse_date(s: &str) -> Option<i64> {
    let (y, m, d) = if let Some((y, rest)) = s.split_once('-') {
        let (m, d) = rest.split_once('-')?;
        (y.parse().ok()?, m.parse().ok()?, d.parse().ok()?)
    } else {
        let mut it = s.split('/');
        let d = it.next()?.parse().ok()?;
        let m = it.next()?.parse().ok()?;
        let y = it.next()?.parse().ok()?;
        (y, m, d)
    };
    if !(1970..=9999).contains(&y) || !(1..=12).contains(&m) || !(1..=days_in_month(y, m)).contains(&d) {
        return None;
    }
    Some(days_from_civil(y, m, d))
}

fn days_in_month(y: i64, m: u32) -> u32 {
    match m {
        2 if (y % 4 == 0 && y % 100 != 0) || y % 400 == 0 => 29,
        2 => 28,
        4 | 6 | 9 | 11 => 30,
        _ => 31,
    }
}

/// Howard Hinnant's algorithm.
fn days_from_civil(y: i64, m: u32, d: u32) -> i64 {
    let y = if m <= 2 { y - 1 } else { y };
    let era = y.div_euclid(400);
    let yoe = y - era * 400;
    let m = i64::from(m);
    let doy = (153 * (if m > 2 { m - 3 } else { m + 9 }) + 2) / 5 + i64::from(d) - 1;
    let doe = yoe * 365 + yoe / 4 - yoe / 100 + doy;
    era * 146_097 + doe - 719_468
}

#[cfg(test)]
mod tests {
    use super::*;

    const NOV_28_2026_NOON_UTC: i64 = 1_795_867_200_000;

    #[test]
    fn epoch_math() {
        assert_eq!(days_from_civil(1970, 1, 1), 0);
        assert_eq!(days_from_civil(2026, 11, 28) * DAY_MS + DAY_MS / 2, NOV_28_2026_NOON_UTC);
        assert_eq!(parse_date("2024-02-29"), Some(days_from_civil(2024, 2, 29)));
        assert_eq!(parse_date("2026-02-29"), None);
        assert_eq!(parse_date("28/11/2026"), parse_date("2026-11-28"));
    }

    #[test]
    fn filters_and_terms() {
        let q = parse(r#"app:Chrome tipo:immagine "hello world" Foo"#, 0, 0);
        assert_eq!(q.app.as_deref(), Some("chrome"));
        assert_eq!(q.kind, Some(Kind::Image));
        assert_eq!(q.terms, vec!["hello world", "foo"]);
    }

    #[test]
    fn unknown_filter_values_become_terms() {
        let q = parse("tipo:boh data:ieri http://x", 0, 0);
        assert_eq!(q.kind, None);
        assert_eq!(q.from_ms, None);
        assert_eq!(q.terms, vec!["tipo:boh", "data:ieri", "http://x"]);
    }

    #[test]
    fn dates_respect_timezone() {
        let q = parse("oggi", NOV_28_2026_NOON_UTC, 60);
        let day_utc = days_from_civil(2026, 11, 28) * DAY_MS;
        assert_eq!(q.from_ms, Some(day_utc - 3_600_000));
        assert_eq!(q.to_ms, Some(day_utc - 3_600_000 + DAY_MS));
        let y = parse("ieri", NOV_28_2026_NOON_UTC, 0);
        assert_eq!(y.from_ms, Some(day_utc - DAY_MS));
        let r = parse("dal:2026-11-01 al:2026-11-02", 0, 0);
        assert_eq!(r.from_ms, Some(days_from_civil(2026, 11, 1) * DAY_MS));
        assert_eq!(r.to_ms, Some(days_from_civil(2026, 11, 3) * DAY_MS));
    }
}
