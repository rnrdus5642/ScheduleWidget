using System;
using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json;

namespace ScheduleWidget
{
    // Keep live schedules (and therefore Google sync/reminders) free of rejected drafts.
    // Save callbacks must not enter a modal message loop before rollback; callers report errors afterwards.
    internal static class ScheduleChanges
    {
        private static bool Commit(Action apply, Action undo, Func<bool> save)
        {
            bool saved = false;
            try { apply(); saved = save == null || save(); return saved; }
            finally { if (!saved) undo(); }
        }

        internal static bool Add(IList<ScheduleItem> schedules, ScheduleItem item, Func<bool> save) =>
            Commit(() => schedules.Add(item), () => schedules.Remove(item), save);

        internal static bool Remove(IList<ScheduleItem> schedules, ScheduleItem item, Func<bool> save)
        {
            int index = schedules.IndexOf(item);
            if (index < 0) return false;
            return Commit(() => schedules.Remove(item), () =>
            {
                if (!schedules.Contains(item)) schedules.Insert(Math.Min(index, schedules.Count), item);
            }, save);
        }

        internal static bool Update(ScheduleItem item, Action apply, Func<bool> save)
        {
            string title = item.Title, period = item.Period, end = item.EndPeriod, time = item.Time, color = item.Color;
            bool complete = item.IsCompleted;
            return Commit(apply, () =>
            {
                item.Title = title; item.Period = period; item.EndPeriod = end; item.Time = time;
                item.IsCompleted = complete; item.Color = color;
            }, save);
        }

        /// <summary>
        /// A change to 반복 일정 (rules and their dates, several schedules at once): undone as a whole when it cannot be
        /// saved. The very schedules are put back (their fields as they were, the lists in their order): a sync holding
        /// one of them while it waits for Google keeps working on the one in the list.
        /// </summary>
        private static readonly System.Reflection.PropertyInfo[] Fields = typeof(ScheduleItem).GetProperties()
            .Where(p => p.CanRead && p.CanWrite && p.GetIndexParameters().Length == 0).ToArray();

        internal static bool Repeat(AppData data, Action apply, Func<bool> save)
        {
            List<ScheduleItem> schedules = data.Schedules.ToList(), rules = data.RepeatingSchedules.ToList();
            var fields = schedules.Concat(rules).Distinct().Select(item => (item, JsonConvert.SerializeObject(item))).ToList();
            return Commit(apply, () =>
            {
                // Every field back (a null one too, which the JSON leaves out), from a copy taken before.
                foreach (var (item, json) in fields)
                {
                    var before = JsonConvert.DeserializeObject<ScheduleItem>(json);
                    foreach (var property in Fields) property.SetValue(item, property.GetValue(before));
                }
                data.Schedules.Clear();
                data.Schedules.AddRange(schedules);
                data.RepeatingSchedules.Clear();
                data.RepeatingSchedules.AddRange(rules);
            }, save);
        }

        /// <summary>삭제 of a date of a 반복 일정: 0 = 이 일정만, 1 = 이후 모든 일정, 2 = 모든 반복 일정.</summary>
        internal static bool RemoveRepeating(AppData data, ScheduleItem item, int scope, Func<bool> save) =>
            Repeat(data, () =>
            {
                var rule = RepeatRules.RuleOf(data.RepeatingSchedules, item);
                if (rule == null || scope == 0) RepeatRules.RemoveOne(data.Schedules, data.RepeatingSchedules, item);
                else if (scope == 1) RepeatRules.RemoveFollowing(data.Schedules, data.RepeatingSchedules, item);
                else RepeatRules.RemoveAll(data.Schedules, data.RepeatingSchedules, rule);
            }, save);

        /// <summary>
        /// 저장 from an editor (TODO window or mini window) of <paramref name="item"/> (null: a new schedule) with what it holds
        /// (<paramref name="edited"/>) and the 반복 picked. <paramref name="scope"/> for a date of a rule: 0 = 이 일정만,
        /// 1 = 이후 모든 일정. Returns the schedule that stands for it afterwards (null when not saved).
        /// </summary>
        internal static ScheduleItem SaveEdited(AppData data, ScheduleItem item, ScheduleItem edited, string repeat, int scope, Func<bool> save)
        {
            DateTime today = DateTime.Today;
            ScheduleItem result = null;
            bool repeating = item != null && RepeatRules.RuleOf(data.RepeatingSchedules, item) != null;
            if (!repeating && !RepeatRules.IsRule(repeat))
            {
                if (item == null)
                {
                    item = new ScheduleItem { Title = edited.Title, Period = edited.Period, EndPeriod = edited.EndPeriod, Time = edited.Time };
                    return Add(data.Schedules, item, save) ? item : null;
                }
                return Update(item, () => { item.Title = edited.Title; item.Period = edited.Period; item.EndPeriod = edited.EndPeriod; item.Time = edited.Time; }, save) ? item : null;
            }
            if (repeating && scope == 0)
                return Update(item, () => { item.Title = edited.Title; item.Period = edited.Period; item.EndPeriod = edited.EndPeriod; item.Time = edited.Time; }, save) ? item : null;
            bool saved = Repeat(data, () =>
            {
                if (repeating) result = RepeatRules.ChangeFollowing(data.Schedules, data.RepeatingSchedules, item, edited, repeat, today);
                else
                {
                    var rule = RepeatRules.StartRepeating(data.Schedules, data.RepeatingSchedules, item, edited, repeat, today);
                    result = data.Schedules.FirstOrDefault(s => s.SeriesId == rule.Id && s.SeriesDate == rule.Period) ??
                        data.Schedules.FirstOrDefault(s => s.SeriesId == rule.Id);
                }
            }, save);
            return saved ? (result ?? edited) : null;
        }

        /// <summary>A color for a schedule: for a date of a 반복 일정, the rule and its dates take it (RepeatRules.SetColor).</summary>
        internal static bool SetColor(AppData data, ScheduleItem item, string color, Func<bool> save) =>
            item.IsRepeating && RepeatRules.RuleOf(data.RepeatingSchedules, item) != null
                ? Repeat(data, () => RepeatRules.SetColor(data.Schedules, data.RepeatingSchedules, item, color), save)
                : Update(item, () => item.Color = color, save);
    }
}
