//! Reading the timestamps the host writes, so the core can compare them with now.
//!
//! Every store the host keeps writes ISO-8601 with an offset - `2026-12-31T09:00:00+02:00`, sometimes with a fraction and
//! sometimes with `Z`. Comparing those as strings is wrong the moment two offsets differ, and an expiry compared wrongly
//! is either a phone session that works for an hour after it should not or one that stops working early. So the parse is
//! here, once, with tests, and the stores use it instead of inventing a comparison.
//!
//! No dependency for this: a date-time crate would be a large addition for one function, and the format the host writes is
//! one format. What is not supported is said plainly rather than guessed at.

/// Seconds since the epoch for an ISO-8601 timestamp with an offset, or None when the text is not one.
pub fn parse_iso8601(text: &str) -> Option<i64> {
    let text = text.trim();
    if text.len() < 19 {
        return None;
    }
    let bytes = text.as_bytes();
    if bytes[4] != b'-' || bytes[7] != b'-' || (bytes[10] != b'T' && bytes[10] != b't' && bytes[10] != b' ') {
        return None;
    }
    let year: i64 = text.get(0..4)?.parse().ok()?;
    let month: i64 = text.get(5..7)?.parse().ok()?;
    let day: i64 = text.get(8..10)?.parse().ok()?;
    let hour: i64 = text.get(11..13)?.parse().ok()?;
    let minute: i64 = text.get(14..16)?.parse().ok()?;
    let second: i64 = text.get(17..19)?.parse().ok()?;
    if !(1..=12).contains(&month) || !(1..=31).contains(&day) || hour > 23 || minute > 59 || second > 60 {
        return None;
    }

    // What comes after the seconds: a fraction, then an offset, then nothing.
    let mut rest = &text[19..];
    if let Some(stripped) = rest.strip_prefix('.') {
        let digits = stripped.chars().take_while(|character| character.is_ascii_digit()).count();
        if digits == 0 {
            return None;
        }
        rest = &stripped[digits..];
    }
    let offset_seconds = if rest.is_empty() {
        // No offset at all is read as UTC rather than refused: the host always writes one, and a store that lost it is
        // better read as UTC than as nothing.
        0
    } else if rest == "Z" || rest == "z" {
        0
    } else if rest.len() == 6 && (rest.starts_with('+') || rest.starts_with('-')) {
        let sign = if rest.starts_with('-') { -1 } else { 1 };
        let hours: i64 = rest.get(1..3)?.parse().ok()?;
        let minutes: i64 = rest.get(4..6)?.parse().ok()?;
        if rest.as_bytes()[3] != b':' || hours > 23 || minutes > 59 {
            return None;
        }
        sign * (hours * 3600 + minutes * 60)
    } else {
        return None;
    };

    let days = days_from_civil(year, month, day);
    Some(days * 86_400 + hour * 3600 + minute * 60 + second - offset_seconds)
}

/// Days since the epoch for a civil date, the way a calendar counts them.
fn days_from_civil(year: i64, month: i64, day: i64) -> i64 {
    let year = if month <= 2 { year - 1 } else { year };
    let era = if year >= 0 { year } else { year - 399 } / 400;
    let year_of_era = year - era * 400;
    let day_of_year = (153 * (if month > 2 { month - 3 } else { month + 9 }) + 2) / 5 + day - 1;
    let day_of_era = year_of_era * 365 + year_of_era / 4 - year_of_era / 100 + day_of_year;
    era * 146_097 + day_of_era - 719_468
}

/// Now, in the same seconds the parse answers with.
pub fn now() -> i64 {
    std::time::SystemTime::now()
        .duration_since(std::time::UNIX_EPOCH)
        .map(|duration| duration.as_secs() as i64)
        .unwrap_or(0)
}

/// Whether a stored timestamp has passed, read the way the host means it. A timestamp this cannot read is treated as
/// passed: an unreadable expiry is not evidence that something is still valid.
pub fn has_passed(text: &str, at: i64) -> bool {
    match parse_iso8601(text) {
        Some(when) => at >= when,
        None => true,
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn an_offset_is_part_of_the_moment() {
        let utc = parse_iso8601("2026-12-31T09:00:00Z").expect("a timestamp");
        let cairo = parse_iso8601("2026-12-31T11:00:00+02:00").expect("a timestamp");
        assert_eq!(utc, cairo, "the same moment written two ways");
        assert_eq!(parse_iso8601("2026-12-31T09:00:00+00:00"), Some(utc));
    }

    #[test]
    fn a_fraction_is_allowed_and_does_not_change_the_second() {
        assert_eq!(
            parse_iso8601("2026-12-31T09:00:00.1234567Z"),
            parse_iso8601("2026-12-31T09:00:00Z")
        );
    }

    #[test]
    fn the_epoch_itself_is_zero_and_a_known_day_matches() {
        assert_eq!(parse_iso8601("1970-01-01T00:00:00Z"), Some(0));
        // 2026-12-31 is 20,818 days after the epoch - checked against a calendar, not against this code's own arithmetic,
        // which is the only way this test means anything.
        assert_eq!(parse_iso8601("2026-12-31T00:00:00Z"), Some(20_818 * 86_400));
    }

    #[test]
    fn what_is_not_a_timestamp_is_not_read_as_one() {
        assert_eq!(parse_iso8601(""), None);
        assert_eq!(parse_iso8601("yesterday"), None);
        assert_eq!(parse_iso8601("2026-13-31T09:00:00Z"), None);
        assert_eq!(parse_iso8601("2026-12-31 09:00:00"), Some(parse_iso8601("2026-12-31T09:00:00Z").unwrap()));
    }

    #[test]
    fn an_expiry_that_cannot_be_read_counts_as_passed() {
        let now = parse_iso8601("2026-12-31T09:00:00Z").expect("a timestamp");
        assert!(has_passed("2026-12-31T08:59:59Z", now));
        assert!(!has_passed("2026-12-31T09:00:01Z", now));
        assert!(has_passed("not a date", now), "an unreadable expiry is not evidence of anything");
    }
}
