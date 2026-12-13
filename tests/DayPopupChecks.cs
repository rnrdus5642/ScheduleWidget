using System;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Newtonsoft.Json;

namespace ScheduleWidget.Checks
{
    internal static partial class Checks
    {
        private static void DayEditorLimitedHeight()
        {
            var data = new AppData { MiniCharacterVisible = false, MiniPlayerVisible = false };
            var item = new ScheduleItem { Title = "연구실 사람들 약속", Period = "2026-12-12", EndPeriod = "2026-12-13" };
            data.Schedules.Add(item);
            var mini = new MiniWindow(data, () => true, () => { }, calendarWorkArea: () => new Rect(0, 0, 1920, 1040));
            try
            {
                DayDetails(mini, new DateTime(2026, 12, 12));
                Call(mini, "EditMiniSchedule_Click", new Button { DataContext = item }, ClickArgs());
                var bubble = Control<FrameworkElement>(mini, "DayBubble");
                var save = VisualDescendants<Button>(bubble).Single(b => Equals(b.Content, "저장"));
                var scroll = Control<ScrollViewer>(mini, "DayContentScroll");
                foreach (double height in new[] { 200.0, 320, 470, 760 })
                {
                    LayoutLimitedDayBubble(bubble, height);
                    var bottom = save.TranslatePoint(new Point(0, save.ActualHeight), bubble).Y;
                    Require(bottom <= height && save.ActualHeight >= 28,
                        "The save button is clipped below the available popup height: " + bottom);
                    Require(Control<Button>(mini, "CloseDayBubble").TranslatePoint(new Point(), bubble).Y >= 0 && scroll.ViewportHeight >= 40,
                        "The close button or scroll viewport disappeared in a short popup.");
                    var end = Control<DatePicker>(mini, "MiniEndDateInput");
                    end.BringIntoView(); bubble.UpdateLayout();
                    Point endTop = end.TranslatePoint(new Point(), scroll);
                    Require(endTop.Y >= -1 && endTop.Y + end.ActualHeight <= scroll.ViewportHeight + 1,
                        "The range end date cannot be reached by scrolling.");
                    Require(Math.Abs(save.TranslatePoint(new Point(0, save.ActualHeight), bubble).Y - bottom) < .01,
                        "Scrolling moved the fixed save button.");
                    if (height == 320) SaveDayBubbleImage(bubble, "day-editor-short.png");
                }
                Require(!mini.IsVisible && !Control<Popup>(mini, "DayPopup").IsOpen,
                    "The layout check displayed a live window.");
            }
            finally { mini.Close(); }
        }

        private static void LayoutLimitedDayBubble(FrameworkElement bubble, double height)
        {
            bubble.Measure(new Size(380, height));
            bubble.Arrange(new Rect(0, 0, 380, height));
            bubble.UpdateLayout();
        }

        private static void SaveDayBubbleImage(FrameworkElement bubble, string name)
        {
            var bitmap = new RenderTargetBitmap((int)Math.Ceiling(bubble.ActualWidth * 1.25), (int)Math.Ceiling(bubble.ActualHeight * 1.25),
                120, 120, PixelFormats.Pbgra32);
            bitmap.Render(bubble);
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(bitmap));
            using (var stream = File.Create(Path.Combine(root, name))) encoder.Save(stream);
        }

        private static void DayEditorLongContent()
        {
            var date = new DateTime(2026, 12, 12);
            var data = new AppData { MiniCharacterVisible = false, MiniPlayerVisible = false,
                Appearance = new AppearanceSettings { TitleFontSize = 24, DDayFontSize = 24 } };
            for (int i = 0; i < 20; i++) data.Schedules.Add(new ScheduleItem { Title = "긴 일정 제목 " + i, Period = "2026-12-12" });
            int saves = 0;
            var mini = new MiniWindow(data, () => { saves++; return true; }, () => { }, calendarWorkArea: () => new Rect(0, 0, 1920, 1040));
            try
            {
                var bubble = Control<FrameworkElement>(mini, "DayBubble");
                foreach (bool month in new[] { false, true })
                {
                    mini.SetMonthViewOpen(month);
                    PrepareNewSchedule(mini, date);
                    var title = Control<TextBox>(mini, "MiniTitleInput");
                    title.Text = "새 일정 " + new string('가', 100);
                    Control<CheckBox>(mini, "MiniRangeToggle").IsChecked = true;
                    Control<CheckBox>(mini, "MiniTimeToggle").IsChecked = true;
                    Control<TextBox>(mini, "MiniTimeInput").Text = "09:25";
                    LayoutLimitedDayBubble(bubble, 320);
                    var scroll = Control<ScrollViewer>(mini, "DayContentScroll");
                    Require(scroll.ScrollableHeight > 0 && scroll.ViewportHeight > 40, "Long details did not gain a usable scrollbar.");
                    title.BringIntoView(); bubble.UpdateLayout();
                    double titleTop = title.TranslatePoint(new Point(), scroll).Y;
                    Require(titleTop >= -1 && titleTop + title.ActualHeight <= scroll.ViewportHeight + 1,
                        "The title editor is unreachable below a long schedule list.");
                    Control<DatePicker>(mini, "MiniEndDateInput").BringIntoView(); bubble.UpdateLayout();
                    string expectedTitle = title.Text;
                    int before = data.Schedules.Count;
                    Control<Button>(mini, "MiniSaveButton").RaiseEvent(ClickArgs());
                    LayoutLimitedDayBubble(bubble, 320);
                    Require(data.Schedules.Count == before + 1 && data.Schedules.Last().Title == expectedTitle &&
                        data.Schedules.Last().EndPeriod == "2026-12-13" && data.Schedules.Last().Time == "09:25",
                        "Scrolling or the relocated save button lost schedule input.");
                    Require(Control<FrameworkElement>(mini, "MiniEditorActions").Visibility == Visibility.Collapsed,
                        "Save actions remained visible after the editor closed.");
                    PrepareNewSchedule(mini, date);
                    title.Text = "취소할 일정";
                    Control<Button>(mini, "MiniCancelButton").RaiseEvent(ClickArgs());
                    LayoutLimitedDayBubble(bubble, 320);
                    Require(data.Schedules.Count == before + 1 && Control<FrameworkElement>(mini, "MiniEditorActions").Visibility == Visibility.Collapsed,
                        "Cancel committed an input or left stale editor actions.");
                }
                Require(saves == 2 && !mini.IsVisible && !Control<Popup>(mini, "DayPopup").IsOpen, "The layout check touched a live popup or saved twice.");
            }
            finally { mini.Close(); }
        }

        private static void DayPopupScreenPlacement()
        {
            foreach (double dpi in new[] { 1.0, 1.25, 1.5, 2.0 })
            foreach (double left in new[] { 0.0, -1920.0, 1920.0 })
            {
                var area = new Rect(left / dpi, -120 / dpi, 1920 / dpi, 1040 / dpi);
                double x = area.Left + 20, y = area.Top + 20;
                var almostFull = new Rect(x, y, area.Width - 40, area.Height - 40);
                foreach (double anchor in new[] { almostFull.Left, almostFull.Left + almostFull.Width / 2, almostFull.Right })
                {
                    var bounds = MiniWindow.DayPopupBounds(almostFull, area, new Size(380, 2000), anchor);
                    Require(area.Contains(bounds) && bounds.Height >= area.Height - 17,
                        "A tall calendar confined the popup to an unusable gap or placed it outside its monitor.");
                    var moved = MiniWindow.DayPopupBounds(almostFull, area, new Size(380, 320), anchor, new Point(-100000, 100000));
                    Require(area.Contains(moved) && Near(moved.Left, area.Left + 8) && Near(moved.Bottom, area.Bottom - 8),
                        "A dragged popup escaped the monitor after a DPI or screen-size change.");
                }
                var size = new Size(380, 150);
                var high = new Rect(x, y, 400, 50);
                var low = new Rect(x, area.Bottom - 70, 400, 50);
                Require(MiniWindow.DayPopupBounds(high, area, size, x + 200).Top == high.Bottom,
                    "The popup did not use available space below the calendar.");
                Require(MiniWindow.DayPopupBounds(low, area, size, x + 200).Bottom == low.Top,
                    "The popup did not prefer available space above the calendar.");
            }
        }

        private static void DayPopupDragging()
        {
            var data = new AppData { MiniCharacterVisible = false, MiniPlayerVisible = false };
            var day = new DateTime(2026, 12, 12);
            var area = new Rect(0, 0, 1920, 1040);
            int saves = 0;
            var mini = new MiniWindow(data, () => { saves++; return true; }, () => { }, calendarWorkArea: () => area);
            try
            {
                PrepareNewSchedule(mini, day);
                Control<TextBox>(mini, "MiniTitleInput").Text = "이동 중인 입력 내용";
                Control<CheckBox>(mini, "MiniRangeToggle").IsChecked = true;
                Control<CheckBox>(mini, "MiniTimeToggle").IsChecked = true;
                Control<TextBox>(mini, "MiniTimeInput").Text = "10:30";
                var bubble = Control<FrameworkElement>(mini, "DayBubble");
                LayoutLimitedDayBubble(bubble, 250);
                var scroll = Control<ScrollViewer>(mini, "DayContentScroll");
                scroll.ScrollToEnd(); bubble.UpdateLayout();
                double scrollBefore = scroll.VerticalOffset;
                string before = JsonConvert.SerializeObject(data);
                var popup = Control<Popup>(mini, "DayPopup");
                var handle = Control<Thumb>(mini, "DayPopupDragHandle");
                var close = Control<Button>(mini, "CloseDayBubble");
                Require(!handle.Focusable && handle.Cursor == Cursors.SizeAll && handle.ActualWidth > 100 && handle.ActualHeight >= 28,
                    "The title does not provide a usable drag handle without stealing editor focus.");
                Rect handleBounds = handle.TransformToAncestor(bubble).TransformBounds(new Rect(handle.RenderSize));
                Rect closeBounds = close.TransformToAncestor(bubble).TransformBounds(new Rect(close.RenderSize));
                Require(!handleBounds.IntersectsWith(closeBounds), "The drag handle overlaps the close button.");

                var origin = new Rect(400, 200, 380, 250);
                mini.BeginDayPopupDrag(new Point(430, 220), origin);
                mini.MoveDayPopupDrag(new Point(431, 221));
                Require(Field(mini, "dayPopupPosition") == null, "A simple title click detached the popup.");
                mini.MoveDayPopupDrag(new Point(530, 260));
                Require((Point)Field(mini, "dayPopupPosition") == new Point(500, 240) && popup.StaysOpen,
                    "Dragging did not preserve the grab offset or allowed outside-click dismissal mid-drag.");
                mini.MoveDayPopupDrag(new Point(540, 270));
                Require((Point)Field(mini, "dayPopupPosition") == new Point(510, 250), "Movement accumulated relative Thumb deltas and drifted.");
                mini.MoveDayPopupDrag(new Point(100000, 100000));
                Require((Point)Field(mini, "dayPopupPosition") == new Point(area.Right - 388, area.Bottom - 258),
                    "Dragging can push the editor beyond the work area.");
                var completed = new DragCompletedEventArgs(0, 0, false);
                handle.RaiseEvent(completed);
                Require(completed.Handled && Field(mini, "dayPopupDragPointer") == null && !popup.StaysOpen,
                    "The completed drag did not restore outside-click dismissal.");
                Require(Control<TextBox>(mini, "MiniTitleInput").Text == "이동 중인 입력 내용" &&
                    Control<DatePicker>(mini, "MiniEndDateInput").SelectedDate == day.AddDays(1) &&
                    Control<TextBox>(mini, "MiniTimeInput").Text == "10:30" && Near(scroll.VerticalOffset, scrollBefore) &&
                    before == JsonConvert.SerializeObject(data) && saves == 0,
                    "Dragging changed the draft, scroll position or saved data.");
                Point position = (Point)Field(mini, "dayPopupPosition");
                Control<Button>(mini, "MiniSaveButton").RaiseEvent(ClickArgs());
                Require(saves == 1 && data.Schedules.Single().Title == "이동 중인 입력 내용" &&
                    data.Schedules.Single().EndPeriod == "2026-12-13" && (Point)Field(mini, "dayPopupPosition") == position,
                    "Saving a dragged editor lost input or reset its position while still open.");
                Call(mini, "PrepareDayDetails", day.AddDays(1));
                Require(Field(mini, "dayPopupPosition") == null, "A new date inherited another date's dragged position.");
            }
            finally { mini.Close(); }
        }

        private static void DayPopupDragInterruption()
        {
            var data = new AppData { MiniCharacterVisible = false, MiniPlayerVisible = false };
            int saves = 0;
            var mini = new MiniWindow(data, () => { saves++; return true; }, () => { }, calendarWorkArea: () => new Rect(-1920, 0, 1920, 1040));
            try
            {
                PrepareNewSchedule(mini, new DateTime(2026, 12, 12));
                var title = Control<TextBox>(mini, "MiniTitleInput");
                title.Text = "중단 후에도 남는 내용";
                var popup = Control<Popup>(mini, "DayPopup");
                var handle = Control<Thumb>(mini, "DayPopupDragHandle");
                void Begin()
                {
                    mini.BeginDayPopupDrag(new Point(-1000, 220), new Rect(-1030, 200, 380, 320));
                    mini.MoveDayPopupDrag(new Point(-950, 260));
                }
                Begin();
                Call(mini, "MiniDateInput_CalendarClosed", mini, new RoutedEventArgs());
                Require(popup.StaysOpen, "Closing a date picker interrupted the captured title drag.");
                handle.RaiseEvent(new DragCompletedEventArgs(0, 0, true));
                Require(Field(mini, "dayPopupDragPointer") == null && !popup.StaysOpen, "Cancelled capture left the popup latched open.");
                Begin();
                mini.ResetPointerForScreenChange();
                Require(Field(mini, "dayPopupDragPointer") == null && !popup.StaysOpen, "Display changes left a title drag active.");
                Begin();
                Require(ScheduleKey(title, Key.Escape).Handled && Field(mini, "dayPopupDragPointer") == null && title.Text == "중단 후에도 남는 내용",
                    "Escape did not stop dragging while preserving the draft.");
                Begin();
                SetField(mini, "keepDayPopupState", true);
                Call(mini, "DayPopup_Closed", mini, EventArgs.Empty);
                SetField(mini, "keepDayPopupState", false);
                Require(Field(mini, "dayPopupPosition") != null && title.Text == "중단 후에도 남는 내용",
                    "Temporarily lowering the widget discarded the dragged editor state.");
                Begin();
                Call(mini, "CloseDayPopup");
                mini.MoveDayPopupDrag(new Point(10000, 10000));
                Require(Field(mini, "dayPopupPosition") == null && Field(mini, "dayPopupDragPointer") == null && !popup.StaysOpen && saves == 0,
                    "A closed popup accepted stale movement or wrote schedule data.");
                Require(!mini.IsVisible && !popup.IsOpen, "The drag checks opened live windows.");
            }
            finally { mini.Close(); }
        }
    }
}
