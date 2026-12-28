use chrono::{DateTime, Duration, Utc};

use super::contracts::{GradePreviewResult, VocabItem};

pub const MAX_INTERVAL_DAYS: i32 = 36_500;

pub fn preview(before: &VocabItem, q: i32, now: DateTime<Utc>) -> Result<VocabItem, String> {
    if !matches!(q, 1 | 3 | 5) {
        return Err(format!("Grade must be 1, 3 or 5. (got {q})"));
    }
    preview_inner(before, q, now)
}

pub fn preview_grades(
    before: &VocabItem,
    now: DateTime<Utc>,
) -> Result<GradePreviewResult, String> {
    Ok(GradePreviewResult {
        hard_days: preview_inner(before, 1, now)?.interval,
        good_days: preview_inner(before, 3, now)?.interval,
        easy_days: preview_inner(before, 5, now)?.interval,
    })
}

fn preview_inner(before: &VocabItem, q: i32, now: DateTime<Utc>) -> Result<VocabItem, String> {
    let mut item = before.clone();
    let old_ef = item.ease;

    if q < 3 {
        item.interval = 1;
        item.reps = 0;
        item.lapses = item.lapses.saturating_add(1);
    } else {
        let next = if item.reps == 0 {
            1
        } else if item.reps == 1 {
            6
        } else {
            (item.interval as f64 * old_ef + 0.5).floor() as i32
        };
        item.interval = next.clamp(1, MAX_INTERVAL_DAYS);
        item.reps = item.reps.saturating_add(1);
    }

    let miss = (5 - q) as f64;
    item.ease = (old_ef + 0.1 - miss * (0.08 + miss * 0.02)).max(1.3);
    let days = Duration::try_days(item.interval as i64)
        .ok_or_else(|| format!("复习间隔无效: {}", item.interval))?;
    item.due = now
        .checked_add_signed(days)
        .ok_or_else(|| "复习时间计算出界".to_string())?;
    item.has_been_graded = true;
    Ok(item)
}

#[cfg(test)]
mod tests {
    use super::*;

    fn base() -> (VocabItem, DateTime<Utc>) {
        let now = DateTime::parse_from_rfc3339("2026-01-01T12:00:00Z")
            .unwrap()
            .with_timezone(&Utc);
        (VocabItem::new("cat", now), now)
    }

    #[test]
    fn rejects_invalid_grades() {
        let (item, now) = base();
        assert!(preview(&item, 2, now).is_err());
        assert!(preview(&item, 4, now).is_err());
        assert!(preview(&item, 0, now).is_err());
    }

    #[test]
    fn first_good_grade_then_six_days_then_ease_growth() {
        let (item, now) = base();
        assert_eq!(item.reps, 0);

        let first = preview(&item, 3, now).unwrap();
        assert_eq!(first.interval, 1);
        assert_eq!(first.reps, 1);
        assert_eq!(first.lapses, 0);
        assert!((first.ease - 2.36).abs() < 1e-9);
        assert_eq!(first.due, now + Duration::days(1));
        assert!(first.has_been_graded);

        let second = preview(&first, 3, now).unwrap();
        assert_eq!(second.interval, 6);
        assert_eq!(second.reps, 2);
        assert!((second.ease - 2.22).abs() < 1e-9);

        let third = preview(&second, 3, now).unwrap();
        assert_eq!(third.interval, 13); // floor(6 * 2.22 + 0.5)
        assert_eq!(third.reps, 3);
    }

    #[test]
    fn ease_changes_by_grade_and_floor_holds() {
        let (item, now) = base();
        let hard = preview(&item, 1, now).unwrap();
        assert!((hard.ease - 1.96).abs() < 1e-9); // 2.5 + 0.1 - 4*(0.08+0.08)
        assert_eq!(hard.interval, 1);
        assert_eq!(hard.reps, 0);
        assert_eq!(hard.lapses, 1);

        let easy = preview(&item, 5, now).unwrap();
        assert!((easy.ease - 2.6).abs() < 1e-9);
        assert_eq!(easy.interval, 1);
        assert_eq!(easy.reps, 1);
        assert_eq!(easy.lapses, 0);

        let mut low = item.clone();
        low.ease = 1.3;
        let floored = preview(&low, 1, now).unwrap();
        assert_eq!(floored.ease, 1.3);
    }

    #[test]
    fn preview_grades_lists_all_three_intervals() {
        let (item, now) = base();
        let grades = preview_grades(&item, now).unwrap();
        assert_eq!(grades.hard_days, 1);
        assert_eq!(grades.good_days, 1);
        assert_eq!(grades.easy_days, 1);

        let mut learned = preview(&item, 3, now).unwrap();
        learned.reps = 2;
        learned.interval = 6;
        learned.ease = 2.5;
        let grades = preview_grades(&learned, now).unwrap();
        assert_eq!(grades.hard_days, 1);
        assert_eq!(grades.good_days, 15); // floor(6 * 2.5 + 0.5)
        assert_eq!(grades.easy_days, 15); // each preview starts from the same item
    }

    #[test]
    fn clamps_absurd_intervals_and_saturates_counts() {
        let (mut item, now) = base();
        item.reps = i32::MAX;
        item.interval = 40_000_000;
        item.lapses = i32::MAX;

        let good = preview(&item, 3, now).unwrap();
        assert_eq!(good.interval, MAX_INTERVAL_DAYS);
        assert_eq!(good.reps, i32::MAX);
        assert_eq!(good.due, now + Duration::days(MAX_INTERVAL_DAYS as i64));

        let hard = preview(&item, 1, now).unwrap();
        assert_eq!(hard.interval, 1);
        assert_eq!(hard.lapses, i32::MAX);
    }

    #[test]
    fn returns_error_when_due_date_overflows() {
        let (mut item, _) = base();
        item.reps = 2;
        item.interval = 6;
        let near_max = DateTime::<Utc>::MAX_UTC;
        assert!(preview(&item, 3, near_max).is_err());
    }
}
