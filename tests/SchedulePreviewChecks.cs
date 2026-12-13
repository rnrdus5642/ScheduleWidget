using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Newtonsoft.Json;

namespace ScheduleWidget.Checks
{
    internal static partial class Checks
    {
        private static ScheduleItem PreviewItem(string date, string title, string time = null, bool done = false) =>
            new ScheduleItem { Period = date, Title = title, Time = time, IsCompleted = done };

        private static void SchedulePreviewSummaries()
        {
            var today = new DateTime(2026, 12, 12);
            var early = PreviewItem("2026-12-10", "이전 오전", "09:00");
            var late = PreviewItem("2026-12-10", "이전 오후", "15:00");
            var untimed = PreviewItem("2026-12-10", "이전 시간 없음", "");
            var older = PreviewItem("2026-11-01", "오래된 미완료");
            var next = PreviewItem("2026-12-14", "다음 일정");
            var far = PreviewItem("2027-02-01", "나중 일정");
            next.EndPeriod = "2026-12-16";
            var data = new List<ScheduleItem> { late, older, untimed, early, next, far,
                PreviewItem("2026-12-11", "완료된 과거", done: true), PreviewItem("2026-12-15", "완료된 미래", done: true),
                PreviewItem("2026-12-12", "현재 화면"), PreviewItem("invalid", "잘못된 날짜"), null };
            var past = MiniWindow.BuildPreviousSummary(data, new DateTime(2026, 12, 11), today);
            Require(past.IsPrevious && past.Count == 3 && past.More == 1 && past.Days.Single().Date == new DateTime(2026, 12, 10),
                "Previous preview included completed/current schedules or counted them as more items.");
            Require(past.Days.Single().Lines.Select(l => l.Item).SequenceEqual(new[] { early, late, untimed }),
                "Same-day previous schedules are not ordered by time with untimed items last.");
            var future = MiniWindow.BuildUpcomingSummary(data, new DateTime(2026, 12, 13), today);
            Require(!future.IsPrevious && future.Count == 1 && future.More == 1 && future.Days.Single().Lines.Single().Item == next &&
                future.Days.Single().Lines.Single().Range == "12.14~12.16", "Future preview lost its completion filter or multi-day label.");
            var allPast = MiniWindow.BuildPreviousSummary(data, new DateTime(2026, 12, 11), today, int.MaxValue, int.MaxValue);
            Require(allPast.More == 0 && allPast.Count == 4 && allPast.Days.Select(d => d.Date).SequenceEqual(new[] { new DateTime(2026, 12, 10), new DateTime(2026, 11, 1) }),
                "Expanding the previous preview did not show all pending dates newest first.");
            var nearest = MiniWindow.BuildPreviousSummary(new[] { older, PreviewItem("2026-10-01", "더 오래된 일정") }, today, today);
            Require(nearest.Days.Single().Lines.Single().Item == older && nearest.More == 1, "An empty recent window did not fall back to the closest older date.");
            var onlyDone = new[] { PreviewItem("2026-01-01", "완료", done: true) };
            Require(MiniWindow.BuildPreviousSummary(onlyDone, today, today).IsEmpty &&
                MiniWindow.BuildUpcomingSummary(onlyDone, DateTime.MinValue, today).IsEmpty, "Completed schedules are visible in an otherwise empty preview.");
            foreach (bool previous in new[] { false, true })
            {
                var extreme = new[] { PreviewItem("0001-01-01", "first"), PreviewItem("9999-12-31", "last") };
                var summary = previous ? MiniWindow.BuildPreviousSummary(extreme, DateTime.MaxValue, today, int.MaxValue, int.MaxValue)
                    : MiniWindow.BuildUpcomingSummary(extreme, DateTime.MinValue, today, int.MaxValue, int.MaxValue);
                Require(summary.Count == 2 && summary.More == 0, "Expanded previews overflowed the DateTime range.");
            }
            var many = Enumerable.Range(0, 30).Select(i => PreviewItem(today.AddDays(-i - 1).ToString("yyyy-MM-dd"), "pending " + i)).ToList();
            var limited = MiniWindow.BuildPreviousSummary(many, today.AddDays(-1), today);
            Require(limited.Count == MiniWindow.UpcomingMaxItems && limited.More == 18, "Previous preview limit or remaining count is wrong.");
        }

        private static void SchedulePreviewPageBoundaries()
        {
            var data = new AppData { MiniCharacterVisible = false, MiniPlayerVisible = false };
            var mini = new MiniWindow(data, () => true, () => { }, calendarWorkArea: () => new Rect(0, 0, 1920, 1040));
            try
            {
                foreach (int days in new[] { 1, 3, 7 })
                {
                    data.MiniDayCount = days;
                    mini.ShowRangeFrom(new DateTime(2026, 12, 10));
                    Call(mini, "SelectUpcomingDirection", true);
                    Require(mini.CurrentUpcomingSummary().From == new DateTime(2026, 12, days == 7 ? 6 : 9), "Previous preview includes a visible day.");
                    Call(mini, "SelectUpcomingDirection", false);
                    Require(mini.CurrentUpcomingSummary().From == new DateTime(2026, 12, days == 7 ? 14 : 10 + days), "Future preview starts inside the displayed range.");
                }
                mini.SetMonthViewOpen(true);
                mini.ShowRangeFrom(new DateTime(2026, 12, 10));
                Call(mini, "SelectUpcomingDirection", true);
                Require(mini.CurrentUpcomingSummary().From == new DateTime(2026, 11, 30), "Monthly previous preview used a hidden week's boundary.");
                Call(mini, "SelectUpcomingDirection", false);
                Require(mini.CurrentUpcomingSummary().From == new DateTime(2027, 1, 1), "Monthly future preview did not advance to the next month.");
                foreach (bool month in new[] { false, true })
                {
                    mini.SetMonthViewOpen(month);
                    mini.ShowRangeFrom(DateTime.MaxValue.Date);
                    Require(mini.CurrentUpcomingSummary(true).IsEmpty, "There are no schedules beyond DateTime.MaxValue.");
                    mini.ShowRangeFrom(DateTime.MinValue.Date);
                    Call(mini, "SelectUpcomingDirection", true);
                    Require(mini.CurrentUpcomingSummary(true).IsEmpty, "There are no schedules before DateTime.MinValue.");
                    Call(mini, "SelectUpcomingDirection", false);
                }
            }
            finally { mini.Close(); }
        }

        private static Button FillPreviewButton(MiniWindow mini, ScheduleItem item)
        {
            Call(mini, "EnsureUpcomingBubble");
            Call(mini, "FillCurrentUpcomingPreview");
            var bubble = (FrameworkElement)Field(mini, "upcomingBubble");
            bubble.Measure(new Size(252, 480)); bubble.Arrange(new Rect(new Point(), bubble.DesiredSize)); bubble.UpdateLayout();
            return ((StackPanel)Field(mini, "upcomingList")).Children.OfType<Button>().Single(b => ReferenceEquals(b.Tag, item));
        }

        private static void SchedulePreviewNavigation()
        {
            var before = PreviewItem("2026-11-13", "이전 일정");
            var after = PreviewItem("2027-01-11", "다음 일정");
            var data = new AppData { MiniCharacterVisible = false, MiniPlayerVisible = false };
            data.Schedules.Add(before); data.Schedules.Add(after);
            var mini = new MiniWindow(data, () => true, () => { }, calendarWorkArea: () => new Rect(0, 0, 1920, 1040));
            try
            {
                foreach (bool month in new[] { false, true })
                foreach (bool previous in new[] { false, true })
                {
                    mini.SetMonthViewOpen(month); mini.ShowRangeFrom(new DateTime(2026, 12, 10));
                    Call(mini, "SelectUpcomingDirection", previous);
                    var item = previous ? before : after;
                    var button = FillPreviewButton(mini, item);
                    string schedules = JsonConvert.SerializeObject(data.Schedules);
                    var args = ClickArgs(); button.RaiseEvent(args);
                    DateTime target = item.StartDate.Value;
                    bool visible = month ? (DateTime)Field(mini, "displayedMonth") == new DateTime(target.Year, target.Month, 1)
                        : Control<ItemsControl>(mini, "WeekDays").Items.Cast<MiniWindow.DayCell>().Any(d => d.Date == target);
                    Require(args.Handled && visible && !mini.UpcomingPreviewOpen && !mini.UpcomingPreviewPending &&
                        schedules == JsonConvert.SerializeObject(data.Schedules), "Clicking a preview did not navigate cleanly or changed schedule data.");
                }
                mini.SetMonthViewOpen(false); mini.ShowRangeFrom(new DateTime(2026, 12, 10));
                Call(mini, "SelectUpcomingDirection", false);
                var completed = FillPreviewButton(mini, after);
                var original = (DateTime)Field(mini, "weekStart");
                after.IsCompleted = true; completed.RaiseEvent(ClickArgs());
                Require((DateTime)Field(mini, "weekStart") == original && mini.CurrentUpcomingSummary().IsEmpty, "A newly completed preview row still navigates or remains listed.");
                after.IsCompleted = false;
                var edited = FillPreviewButton(mini, after);
                after.Period = "2027-01-29";
                edited.RaiseEvent(ClickArgs());
                Require(Control<ItemsControl>(mini, "WeekDays").Items.Cast<MiniWindow.DayCell>().Any(d => d.Date == new DateTime(2027, 1, 29)),
                    "An edited preview navigated to its stale date.");
                mini.ShowRangeFrom(new DateTime(2026, 12, 10));
                var deleted = FillPreviewButton(mini, after);
                data.Schedules.Remove(after); deleted.RaiseEvent(ClickArgs());
                Require((DateTime)Field(mini, "weekStart") == original, "A deleted preview row still navigates.");
                Require(!mini.IsVisible && !mini.UpcomingPreviewOpen, "The preview navigation checks opened live windows.");
            }
            finally { mini.Close(); }
        }

        private static void SchedulePreviewHoverDirections()
        {
            var data = new AppData { MiniCharacterVisible = false, MiniPlayerVisible = false };
            var mini = new MiniWindow(data, () => true, () => { });
            try
            {
                mini.upcomingArrowHoverOverride = true;
                foreach (bool previous in new[] { false, true, false, true })
                {
                    if ((bool)Field(mini, "upcomingPrevious") != previous) SetField(mini, "upcomingExpanded", true);
                    var arrow = Control<Button>(mini, previous ? "PreviousWeek" : "NextWeek");
                    arrow.RaiseEvent(new MouseEventArgs(Mouse.PrimaryDevice, Environment.TickCount) { RoutedEvent = Mouse.MouseEnterEvent });
                    Require((bool)Field(mini, "upcomingPrevious") == previous && mini.UpcomingPreviewPending && !(bool)Field(mini, "upcomingExpanded"),
                        "Hovering an arrow did not select that direction or inherited an expanded list.");
                }
                mini.upcomingArrowHoverOverride = false;
                Control<Button>(mini, "PreviousWeek").RaiseEvent(new MouseEventArgs(Mouse.PrimaryDevice, Environment.TickCount) { RoutedEvent = Mouse.MouseLeaveEvent });
                Require(!mini.UpcomingPreviewPending && !mini.UpcomingPreviewOpen && !mini.IsVisible, "Leaving an arrow left a pending preview or opened a live popup.");
            }
            finally { mini.Close(); }
        }
    }
}
