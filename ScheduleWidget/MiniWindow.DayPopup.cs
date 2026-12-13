using System;
using System.Windows;
using System.Windows.Controls.Primitives;
using System.Windows.Media;

namespace ScheduleWidget
{
    public partial class MiniWindow
    {
        private double dayPopupAnchorCenter;
        private Point? dayPopupPosition, dayPopupDragPointer;
        private Point dayPopupDragOrigin;
        private Size dayPopupDragSize;
        private bool dayPopupDragMoved;
        private const double DayPopupScreenMargin = 8;

        private void ConstrainDayPopup()
        {
            var area = CalendarWorkArea();
            DayBubble.MaxWidth = Math.Max(1, area.Width - 2 * DayPopupScreenMargin);
            DayBubble.MaxHeight = Math.Max(1, area.Height - 2 * DayPopupScreenMargin);
        }

        private void RepositionDayPopup()
        {
            if (DayPopup?.IsOpen != true) return;
            ConstrainDayPopup();
            // WPF does not follow a placement target when its containing window moves.
            double offset = DayPopup.HorizontalOffset;
            DayPopup.HorizontalOffset = offset + 1;
            DayPopup.HorizontalOffset = offset;
            UpdateDayPopupTail();
        }

        // All coordinates are screen DIPs. Prefer outside the calendar; if neither side fits, overlap
        // the calendar within the work area. PlacementMode.Top otherwise restricts the popup's height
        // to the larger of the two gaps, even when the screen has ample room for the editor.
        internal static Rect DayPopupBounds(Rect calendar, Rect workArea, Size popup, double dayCenter, Point? position = null)
        {
            double edge = DayPopupScreenMargin;
            double width = Math.Min(popup.Width, Math.Max(1, workArea.Width - 2 * edge));
            double height = Math.Min(popup.Height, Math.Max(1, workArea.Height - 2 * edge));
            double left = Math.Max(workArea.Left + edge, Math.Min(position?.X ?? dayCenter - width / 2, workArea.Right - edge - width));
            double top = position?.Y ?? calendar.Top - height;
            if (!position.HasValue && top < workArea.Top + edge)
            {
                top = calendar.Bottom + height <= workArea.Bottom - edge ? calendar.Bottom
                    : Math.Max(workArea.Top + edge, Math.Min(top, workArea.Bottom - edge - height));
            }
            top = Math.Max(workArea.Top + edge, Math.Min(top, workArea.Bottom - edge - height));
            return new Rect(left, top, width, height);
        }

        private CustomPopupPlacement[] PlaceDayPopup(Size popupSize, Size targetSize, Point offset)
        {
            if (PresentationSource.FromVisual(WeekCalendar) == null || WeekCalendar.ActualWidth <= 0 || WeekCalendar.ActualHeight <= 0)
                return new[] { new CustomPopupPlacement(new Point(0, -popupSize.Height), PopupPrimaryAxis.None) };

            var dpi = VisualTreeHelper.GetDpi(WeekCalendar);
            Point origin = WeekCalendar.PointToScreen(new Point());
            var calendar = new Rect(origin.X / dpi.DpiScaleX, origin.Y / dpi.DpiScaleY, WeekCalendar.ActualWidth, WeekCalendar.ActualHeight);
            // WPF passes screen-space sizes to this callback. Convert back to the target's DIPs
            // before applying the work-area policy, then return an offset in the callback's units.
            double sx = targetSize.Width / WeekCalendar.ActualWidth, sy = targetSize.Height / WeekCalendar.ActualHeight;
            if (sx <= 0) sx = dpi.DpiScaleX;
            if (sy <= 0) sy = dpi.DpiScaleY;
            Rect bounds = DayPopupBounds(calendar, CalendarWorkArea(), new Size(popupSize.Width / sx, popupSize.Height / sy),
                calendar.Left + Math.Max(0, Math.Min(dayPopupAnchorCenter, calendar.Width)), dayPopupPosition);
            return new[] { new CustomPopupPlacement(new Point((bounds.Left - calendar.Left) * sx, (bounds.Top - calendar.Top) * sy), PopupPrimaryAxis.None) };
        }

        private void UpdateDayPopupTail()
        {
            if (PresentationSource.FromVisual(DayBubble) == null || PresentationSource.FromVisual(WeekCalendar) == null) return;
            Point top = DayBubble.PointToScreen(new Point());
            Point bottom = DayBubble.PointToScreen(new Point(0, DayBubble.ActualHeight));
            Point calendarTop = WeekCalendar.PointToScreen(new Point());
            Point calendarBottom = WeekCalendar.PointToScreen(new Point(0, WeekCalendar.ActualHeight));
            bool below = top.Y >= calendarBottom.Y - 1;
            bool above = bottom.Y <= calendarTop.Y + 1;
            DayBubbleTail.Visibility = !dayPopupPosition.HasValue && (above || below) ? Visibility.Visible : Visibility.Collapsed;
            // Reserve the same height when the tail is hidden, preventing a fit/overlap layout loop.
            DayBubbleFace.Margin = below ? new Thickness(0, 10, 0, 0) : new Thickness(0, 0, 0, 10);
            DayBubbleTail.VerticalAlignment = below ? VerticalAlignment.Top : VerticalAlignment.Bottom;
            DayBubbleTail.Data = Geometry.Parse(below ? "M0,11 L12,0 L24,11" : "M0,0 L12,11 L24,0");
            double anchorPixels = calendarTop.X + dayPopupAnchorCenter * VisualTreeHelper.GetDpi(WeekCalendar).DpiScaleX;
            double tail = (anchorPixels - top.X) / VisualTreeHelper.GetDpi(DayBubble).DpiScaleX - 12;
            DayBubbleTail.Margin = new Thickness(Math.Max(16, Math.Min(tail, DayBubble.ActualWidth - 40)), 0, 0, 0);
        }

        private Point DayPopupPointer()
        {
            var cursor = NativeMethods.CursorPosition();
            var dpi = VisualTreeHelper.GetDpi(WeekCalendar);
            return new Point(cursor.X / dpi.DpiScaleX, cursor.Y / dpi.DpiScaleY);
        }

        private void DayPopupDrag_Started(object sender, DragStartedEventArgs e)
        {
            e.Handled = true;
            if (!DayPopup.IsOpen || PresentationSource.FromVisual(DayBubble) == null)
            {
                DayPopupDragHandle.CancelDrag();
                return;
            }
            var dpi = VisualTreeHelper.GetDpi(WeekCalendar);
            Point origin = DayBubble.PointToScreen(new Point());
            Point bottom = DayBubble.PointToScreen(new Point(DayBubble.ActualWidth, DayBubble.ActualHeight));
            BeginDayPopupDrag(DayPopupPointer(), new Rect(origin.X / dpi.DpiScaleX, origin.Y / dpi.DpiScaleY,
                (bottom.X - origin.X) / dpi.DpiScaleX, (bottom.Y - origin.Y) / dpi.DpiScaleY));
        }

        // Screen DIPs keep the pointer offset stable as the popup HWND moves under the captured Thumb.
        // The position belongs to this open editor only; moving never persists or edits schedule data.
        internal void BeginDayPopupDrag(Point pointer, Rect bounds)
        {
            if (closed) return;
            dayPopupDragPointer = pointer;
            dayPopupDragOrigin = bounds.TopLeft;
            dayPopupDragSize = bounds.Size;
            dayPopupDragMoved = false;
            DayPopup.StaysOpen = true;
        }

        private void DayPopupDrag_Delta(object sender, DragDeltaEventArgs e)
        {
            MoveDayPopupDrag(DayPopupPointer());
            e.Handled = true;
        }

        internal void MoveDayPopupDrag(Point pointer)
        {
            if (!dayPopupDragPointer.HasValue || closed) return;
            Vector movement = pointer - dayPopupDragPointer.Value;
            if (!dayPopupDragMoved && Math.Abs(movement.X) < SystemParameters.MinimumHorizontalDragDistance &&
                Math.Abs(movement.Y) < SystemParameters.MinimumVerticalDragDistance) return;
            dayPopupDragMoved = true;
            dayPopupPosition = DayPopupBounds(new Rect(), CalendarWorkArea(), dayPopupDragSize, 0, dayPopupDragOrigin + movement).TopLeft;
            RepositionDayPopup();
        }

        private void DayPopupDrag_Completed(object sender, DragCompletedEventArgs e)
        {
            EndDayPopupDrag();
            e.Handled = true;
        }

        internal void EndDayPopupDrag()
        {
            if (!dayPopupDragPointer.HasValue) return;
            dayPopupDragPointer = null;
            dayPopupDragMoved = false;
            if (DayPopupDragHandle.IsDragging) DayPopupDragHandle.CancelDrag();
            DayPopup.StaysOpen = MiniDateInput.IsDropDownOpen || MiniEndDateInput.IsDropDownOpen;
        }

        private void ResetDayPopupPosition()
        {
            EndDayPopupDrag();
            dayPopupPosition = null;
        }
    }
}
