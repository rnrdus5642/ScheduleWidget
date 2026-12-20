using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace ScheduleWidget
{
    /// <summary>
    /// 반복 일정 (매일 · 매주 · 매월 · 매년). A rule lives in <see cref="AppData.RepeatingSchedules"/> (title, first date, time, length,
    /// color, rule, end, dates taken out) and each of its dates is an ordinary schedule in <see cref="AppData.Schedules"/>
    /// (<see cref="ScheduleItem.SeriesId"/>, <see cref="ScheduleItem.SeriesDate"/>), so the lists, the calendar, 완료, 알림 and
    /// D-day work on one date like on any schedule. Dates are made from the rule as they come near (8 weeks ahead, at least
    /// the next one, and whatever page the calendar shows). Like Google Calendar: a date that does not exist that month or
    /// year (31일, 2월 29일) is skipped.
    /// </summary>
    public static class RepeatRules
    {
        public const string Daily = "daily";
        public const string Weekly = "weekly";
        public const string Monthly = "monthly";
        public const string Yearly = "yearly";

        // How far ahead the dates are made (also how far Google's repeating dates are read).
        public const int AheadDays = 56;

        // A daily rule's dates are made from 30 days back only (not a year: that would be 365 schedules at once).
        private const int DailyBackDays = 30;

        // A calendar page far ahead makes its rules' dates this many days back from its last day (a month page and the
        // preview after it), not every date from now on.
        private const int FarPageDays = 100;

        // A date as its rule made it: never linked, edited or completed (dropping it loses nothing; it is made again).
        private static bool Untouched(ScheduleItem item) =>
            string.IsNullOrEmpty(item.GoogleEventId) && !item.IsCompleted && item.GoogleSyncedHash != null && !GoogleCalendarSync.Changed(item);

        // At most this many dates made for one rule at once (a weekly rule over two years is ~105).
        private const int MaxPerRule = 800;

        private static readonly CultureInfo Korean = CultureInfo.GetCultureInfo("ko-KR");

        public static bool IsRule(string repeat) => repeat == Daily || repeat == Weekly || repeat == Monthly || repeat == Yearly;

        /// <summary>The choice after <paramref name="repeat"/> (반복 안 함 → 매일 → 매주 → 매월 → 매년 → 반복 안 함).</summary>
        public static string Next(string repeat) =>
            repeat == null ? Daily : repeat == Daily ? Weekly : repeat == Weekly ? Monthly : repeat == Monthly ? Yearly : null;

        /// <summary>"반복 안 함", "매주 목요일", "매월 19일", "매년 12월 19일" for a rule starting on <paramref name="start"/>.</summary>
        public static string Label(string repeat, DateTime start)
        {
            switch (repeat)
            {
                case Daily: return "매일";
                case Weekly: return "매주 " + start.ToString("dddd", Korean);
                case Monthly: return "매월 " + start.Day + "일";
                case Yearly: return "매년 " + start.Month + "월 " + start.Day + "일";
                default: return "반복 안 함";
            }
        }

        /// <summary>"매일" … "매년" for a rule's kind, null for none (or one this app does not know).</summary>
        public static string ShortLabelOrNull(string repeat) => IsRule(repeat) ? ShortLabel(repeat) : null;

        /// <summary>The button's text: "반복 안 함", "매주", "매월", "매년".</summary>
        public static string ShortLabel(string repeat) =>
            repeat == Daily ? "매일" : repeat == Weekly ? "매주" : repeat == Monthly ? "매월" : repeat == Yearly ? "매년" : "반복 안 함";

        /// <summary>
        /// Why a 여러 날 schedule cannot repeat like that (it must end before its next date, as on Google), or null when it can.
        /// </summary>
        public static string CheckLength(string repeat, DateTime start, string endPeriod)
        {
            if (!IsRule(repeat) || !TryDay(endPeriod, out DateTime end)) return null;
            int days = (end - start.Date).Days + 1, most = repeat == Daily ? 1 : repeat == Weekly ? 7 : repeat == Monthly ? 28 : 365;
            return days <= most ? null : "여러 날 일정은 반복 간격보다 짧아야 합니다. (" + ShortLabel(repeat) + " 반복: 최대 " + most + "일)";
        }

        /// <summary>The rule's own label (with its end, if any): "매주 목요일 · 2027. 3. 1.까지".</summary>
        public static string Describe(ScheduleItem rule)
        {
            if (rule == null || !rule.StartDate.HasValue) return string.Empty;
            string text = Label(rule.Repeat, rule.StartDate.Value);
            if (TryDay(rule.RepeatUntil, out DateTime until)) text += " · " + until.ToString("yyyy. M. d.", Korean) + "까지";
            return text;
        }

        private static bool TryDay(string text, out DateTime day) =>
            DateTime.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out day);

        private static string Day(DateTime day) => day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

        /// <summary>Days after its first one a date of the rule lasts (0: one day).</summary>
        public static int LengthDays(ScheduleItem rule) =>
            rule.StartDate.HasValue && rule.EndDate.HasValue ? (rule.EndDate.Value - rule.StartDate.Value).Days : 0;

        private static bool Usable(ScheduleItem rule) => rule != null && IsRule(rule.Repeat) && rule.StartDate.HasValue;

        /// <summary>Whether the rule (its start, kind and end — not the dates taken out) gives <paramref name="day"/>.</summary>
        public static bool Gives(ScheduleItem rule, DateTime day)
        {
            if (!Usable(rule)) return false;
            DateTime start = rule.StartDate.Value;
            day = day.Date;
            if (day < start || (TryDay(rule.RepeatUntil, out DateTime until) && day > until)) return false;
            switch (rule.Repeat)
            {
                case Daily: return true;
                case Weekly: return (day - start).Days % 7 == 0;
                case Monthly: return day.Day == start.Day;
                default: return day.Month == start.Month && day.Day == start.Day;
            }
        }

        /// <summary>The rule's dates from <paramref name="from"/> through <paramref name="to"/>, without the ones taken out.</summary>
        public static IEnumerable<DateTime> Dates(ScheduleItem rule, DateTime from, DateTime to)
        {
            if (!Usable(rule)) yield break;
            DateTime start = rule.StartDate.Value;
            if (TryDay(rule.RepeatUntil, out DateTime until) && until < to) to = until;
            from = from.Date < start ? start : from.Date;
            if (to < from) yield break;
            var skips = new HashSet<string>(rule.RepeatSkips ?? new List<string>(), StringComparer.Ordinal);
            if (rule.Repeat == Weekly || rule.Repeat == Daily)
            {
                int gap = rule.Repeat == Daily ? 1 : 7;
                int steps = ((from - start).Days + gap - 1) / gap;
                for (DateTime day = start.AddDays(steps * (double)gap); day <= to; day = day.AddDays(gap))
                {
                    if (!skips.Contains(Day(day))) yield return day;
                    if (day > DateTime.MaxValue.Date.AddDays(-7)) yield break;
                }
                yield break;
            }
            bool monthly = rule.Repeat == Monthly;
            int step = monthly ? 1 : 12;
            // From the month (year) of `from`, every month (year) that has the start's day.
            int index = monthly ? (from.Year - start.Year) * 12 + from.Month - start.Month : from.Year - start.Year;
            if (!monthly && (from.Month > start.Month || (from.Month == start.Month && from.Day > start.Day))) index++;
            for (int i = Math.Max(0, monthly ? index : index * 12); ; i += step)
            {
                int months = start.Month - 1 + i;
                int year = start.Year + months / 12, month = months % 12 + 1;
                if (year > to.Year || year > 9999) yield break;
                if (start.Day > DateTime.DaysInMonth(year, month)) continue; // 31일 · 2월 29일: not that month / year
                var day = new DateTime(year, month, start.Day);
                if (day > to) yield break;
                if (day >= from && !skips.Contains(Day(day))) yield return day;
            }
        }

        /// <summary>The first date of the rule on or after <paramref name="from"/> (within 10 years), or null.</summary>
        public static DateTime? NextDate(ScheduleItem rule, DateTime from)
        {
            if (from.Year > 9989) return null;
            foreach (DateTime day in Dates(rule, from, from.AddYears(10))) return day;
            return null;
        }

        /// <summary>
        /// One date of the rule as a schedule. It starts "as the rule made it" (GoogleSyncedHash / Color set to what it shows,
        /// no event yet): until it is edited here, the Google calendar's own copy of that date wins when the two are linked.
        /// </summary>
        public static ScheduleItem Occurrence(ScheduleItem rule, DateTime day)
        {
            int length = LengthDays(rule);
            var item = new ScheduleItem
            {
                Title = rule.Title,
                Period = Day(day),
                EndPeriod = length > 0 && day <= DateTime.MaxValue.Date.AddDays(-length) ? Day(day.AddDays(length)) : null,
                Time = rule.Time,
                Color = rule.Color,
                SeriesId = rule.Id,
                SeriesDate = Day(day)
            };
            Fresh(item);
            return item;
        }

        /// <summary>No Google event linked (yet): the next read links it to its date there, which then wins unless it is edited.</summary>
        public static void Fresh(ScheduleItem item)
        {
            item.GoogleEventId = null;
            item.GoogleSyncedHash = GoogleCalendarSync.Hash(item);
            item.GoogleSyncedColor = GoogleCalendarSync.ColorOf(item);
            item.GoogleSyncedPeriod = null;
            item.GoogleEndMinutes = null;
            item.GoogleRefusedHash = null;
        }

        /// <summary>
        /// Makes the dates of every rule that are not here yet: from its first date (at most a year back) through 8 weeks
        /// ahead, at least its next date, and through <paramref name="through"/> (the last day the calendar shows). A date
        /// already here (also one moved to another day, or completed) is never made twice. A date whose rule is gone becomes
        /// an ordinary schedule. Returns whether anything changed.
        /// </summary>
        /// <param name="trimFar">Drop a daily rule's untouched dates beyond 8 weeks (made for a calendar page once looked at).
        /// Only at start and when the day changes: trimmed on every sync, a page showing them would make them again at once
        /// (a save, so another sync) over and over.</param>
        public static bool Materialize(List<ScheduleItem> schedules, List<ScheduleItem> rules, DateTime today, DateTime? through = null, bool trimFar = false)
        {
            if (schedules == null || rules == null) return false;
            bool changed = false;
            today = today.Date;
            var ids = new HashSet<Guid>(rules.Where(r => r != null).Select(r => r.Id));
            var have = new HashSet<string>(StringComparer.Ordinal);
            foreach (var item in schedules)
            {
                if (!item.SeriesId.HasValue) continue;
                if (!ids.Contains(item.SeriesId.Value))
                {
                    item.SeriesId = null; // its rule was deleted (another version's file, a restored backup): kept as one schedule
                    item.SeriesDate = null;
                    changed = true;
                    continue;
                }
                have.Add(item.SeriesId.Value.ToString("N") + "|" + item.SeriesDate);
            }
            DateTime back = today.AddYears(-1), ahead = today.AddDays(AheadDays);
            // Dates taken out before the oldest one ever made again are not needed any more.
            string oldest = Day(back);
            foreach (var rule in rules)
                if (rule?.RepeatSkips != null && rule.RepeatSkips.RemoveAll(skip => string.CompareOrdinal(skip, oldest) < 0) > 0) changed = true;
            DateTime? far = null; // the calendar page asked for beyond the dates kept anyway: made on its own
            if (through.HasValue && through.Value.Date > ahead) far = through.Value.Date > today.AddYears(10) ? today.AddYears(10) : through.Value.Date;
            foreach (var rule in rules)
            {
                if (!Usable(rule)) continue;
                DateTime from = rule.Repeat == Daily ? today.AddDays(-DailyBackDays) : back;
                if (TryDay(rule.RepeatMadeFrom, out DateTime madeFrom) && madeFrom > from)
                {
                    from = madeFrom;
                    // Made before this rule had its floor (an earlier build): its past dates nobody touched go.
                    if (schedules.RemoveAll(s => s.SeriesId == rule.Id && Untouched(s) && string.CompareOrdinal(s.SeriesDate, rule.RepeatMadeFrom) < 0) > 0) changed = true;
                }
                DateTime to = ahead;
                DateTime? next = NextDate(rule, today.AddDays(1));
                if (next.HasValue && next.Value > to) to = next.Value;
                if (rule.Repeat == Daily && trimFar && !through.HasValue)
                {
                    // A daily rule's dates beyond 8 weeks were made for a calendar page once looked at: not kept (they are
                    // made again when it shows), or every page looked at would add two months of schedules for good.
                    string last = Day(to);
                    if (schedules.RemoveAll(s => s.SeriesId == rule.Id && Untouched(s) && string.CompareOrdinal(s.SeriesDate, last) > 0) > 0) changed = true;
                }
                var spans = new List<(DateTime, DateTime)> { (from, to) };
                if (far.HasValue && far.Value > to)
                {
                    // Only the page's own weeks (and the preview after it), not every date from now on.
                    DateTime start = far.Value.AddDays(-FarPageDays);
                    spans.Add((start > to ? start : to.AddDays(1), far.Value));
                }
                int made = 0;
                foreach (var (spanFrom, spanTo) in spans)
                    foreach (DateTime day in Dates(rule, spanFrom, spanTo))
                    {
                        if (made >= MaxPerRule) break;
                        if (!have.Add(rule.Id.ToString("N") + "|" + Day(day))) continue;
                        schedules.Add(Occurrence(rule, day));
                        changed = true;
                        made++;
                    }
            }
            return changed;
        }

        public static ScheduleItem RuleOf(IEnumerable<ScheduleItem> rules, ScheduleItem item) =>
            item?.SeriesId == null || rules == null ? null : rules.FirstOrDefault(r => r != null && r.Id == item.SeriesId.Value);

        /// <summary>A new rule from what the editor holds (its first date is the schedule's date).</summary>
        public static ScheduleItem NewRule(string title, string period, string endPeriod, string time, string color, string repeat) =>
            new ScheduleItem { Title = title, Period = period, EndPeriod = endPeriod, Time = time, Color = color, Repeat = repeat };

        // ---- edits (used by the TODO window and the mini window) ----

        /// <summary>삭제 → 이 일정만: this date goes, and the rule never makes it again (on Google too).</summary>
        public static void RemoveOne(List<ScheduleItem> schedules, List<ScheduleItem> rules, ScheduleItem item)
        {
            schedules.Remove(item);
            var rule = RuleOf(rules, item);
            if (rule == null || string.IsNullOrEmpty(item.SeriesDate)) return;
            if (rule.RepeatSkips == null) rule.RepeatSkips = new List<string>();
            if (!rule.RepeatSkips.Contains(item.SeriesDate)) rule.RepeatSkips.Add(item.SeriesDate);
            rule.RepeatSkips.Sort(StringComparer.Ordinal);
        }

        /// <summary>
        /// 삭제 → 이후 모든 일정: the rule ends the day before this date and this date and the later ones go. From its first
        /// date that is the whole rule (<see cref="RemoveAll"/>).
        /// </summary>
        public static void RemoveFollowing(List<ScheduleItem> schedules, List<ScheduleItem> rules, ScheduleItem item)
        {
            var rule = RuleOf(rules, item);
            if (rule == null || !TryDay(item.SeriesDate, out DateTime day)) { schedules.Remove(item); return; }
            if (!rule.StartDate.HasValue || day <= rule.StartDate.Value) { RemoveAll(schedules, rules, rule); return; }
            EndBefore(schedules, rule, day);
            schedules.Remove(item);
        }

        /// <summary>삭제 → 모든 반복 일정: the rule and every date of it.</summary>
        public static void RemoveAll(List<ScheduleItem> schedules, List<ScheduleItem> rules, ScheduleItem rule)
        {
            if (rule == null) return;
            rules.Remove(rule);
            schedules.RemoveAll(s => s.SeriesId == rule.Id);
        }

        // The rule's last date becomes the one before `day`; its dates from `day` on leave the list.
        private static void EndBefore(List<ScheduleItem> schedules, ScheduleItem rule, DateTime day)
        {
            rule.RepeatUntil = Day(day.AddDays(-1));
            schedules.RemoveAll(s => s.SeriesId == rule.Id && (!TryDay(s.SeriesDate, out DateTime date) || date >= day));
            rule.RepeatSkips?.RemoveAll(skip => !TryDay(skip, out DateTime date) || date >= day);
        }

        /// <summary>
        /// 수정 → 이 일정 및 이후 일정, with what the editor holds (<paramref name="edited"/>: title, date, range, time; color
        /// from the rule) and the rule picked (<paramref name="repeat"/>, null = 반복 안 함). From this date on, the old rule
        /// ends and a new one starts on the new date; from the rule's first date the rule is replaced as a whole (its past
        /// dates already completed stay as single schedules). With 반복 안 함 the rule ends before this date and this date
        /// stays as a single schedule. Returns the schedule now standing for this date (null when the new rule makes it).
        /// </summary>
        public static ScheduleItem ChangeFollowing(List<ScheduleItem> schedules, List<ScheduleItem> rules, ScheduleItem item,
            ScheduleItem edited, string repeat, DateTime today)
        {
            var rule = RuleOf(rules, item);
            if (rule == null || !TryDay(item.SeriesDate, out DateTime day)) return item;
            bool fromStart = !rule.StartDate.HasValue || day <= rule.StartDate.Value;
            var kept = new List<ScheduleItem>();
            if (fromStart)
            {
                rules.Remove(rule);
                foreach (var old in schedules.Where(s => s.SeriesId == rule.Id).ToList())
                {
                    // Already completed and over: kept (history); everything else is made again. Its old repeating event
                    // goes, so it is unlinked: it links to the new rule's date, or goes up as a single schedule.
                    if (old != item && old.IsCompleted && (old.LastDate ?? today) < today.Date)
                    {
                        old.SeriesId = null;
                        old.SeriesDate = old.SeriesDate ?? old.Period;
                        old.GoogleEventId = null;
                        old.GoogleSyncedHash = null;
                        old.GoogleSyncedColor = null;
                        old.GoogleSyncedPeriod = null;
                        kept.Add(old);
                    }
                    else schedules.Remove(old);
                }
            }
            else
            {
                EndBefore(schedules, rule, day);
                schedules.Remove(item);
            }
            foreach (var old in kept) old.SeriesDate = null;
            if (!IsRule(repeat))
            {
                // 반복 안 함: this date alone, as a new schedule (it goes to Google as a single event).
                var single = new ScheduleItem
                {
                    Title = edited.Title, Period = edited.Period, EndPeriod = edited.EndPeriod, Time = edited.Time,
                    Color = item.Color, IsCompleted = item.IsCompleted
                };
                schedules.Add(single);
                return single;
            }
            var next = NewRule(edited.Title, edited.Period, edited.EndPeriod, edited.Time, rule.Color, repeat);
            next.RepeatMadeFrom = rule.RepeatMadeFrom;
            rules.Add(next);
            // A completed date the new rule gives again stays as that date of it (not made a second time).
            foreach (var old in kept)
                if (old.StartDate.HasValue && Gives(next, old.StartDate.Value)) { old.SeriesId = next.Id; old.SeriesDate = Day(old.StartDate.Value); }
            Materialize(schedules, rules, today);
            if (item.IsCompleted)
            {
                // This date was completed: its new date is too (like a single schedule made repeating).
                var made = schedules.FirstOrDefault(s => s.SeriesId == next.Id && s.SeriesDate == next.Period);
                if (made != null) made.IsCompleted = true;
            }
            return schedules.FirstOrDefault(s => s.SeriesId == next.Id && s.SeriesDate == next.Period);
        }

        /// <summary>
        /// 수정 with 반복 picked for a single schedule: it becomes the first date of a new rule (made again from the rule, so
        /// its Google event — if any — is replaced by the repeating one). Returns the rule.
        /// </summary>
        public static ScheduleItem StartRepeating(List<ScheduleItem> schedules, List<ScheduleItem> rules, ScheduleItem item,
            ScheduleItem edited, string repeat, DateTime today)
        {
            var rule = NewRule(edited.Title, edited.Period, edited.EndPeriod, edited.Time, item?.Color, repeat);
            if (item != null) schedules.Remove(item);
            rules.Add(rule);
            Materialize(schedules, rules, today);
            if (item != null && item.IsCompleted)
            {
                var first = schedules.FirstOrDefault(s => s.SeriesId == rule.Id && s.SeriesDate == rule.Period);
                if (first != null) first.IsCompleted = true;
            }
            return rule;
        }

        /// <summary>
        /// A color picked for one date of a rule: the rule and its dates that had the same color as the rule take it (the
        /// Google event of the rule carries it; those dates link to it again).
        /// </summary>
        public static void SetColor(List<ScheduleItem> schedules, List<ScheduleItem> rules, ScheduleItem item, string color)
        {
            var rule = RuleOf(rules, item);
            if (rule == null) { item.Color = color; return; }
            string before = GoogleCalendarSync.ColorOf(rule);
            foreach (var date in schedules.Where(s => s.SeriesId == rule.Id && (s == item || GoogleCalendarSync.ColorOf(s) == before)))
            {
                // Edited here (완료 too) and not sent yet: stays edited, linked or not (it goes up and wins).
                bool untouched = !GoogleCalendarSync.Changed(date);
                date.Color = color;
                if (untouched) Fresh(date);
            }
            rule.Color = color;
        }
    }
}
