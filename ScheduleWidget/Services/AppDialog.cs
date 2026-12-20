using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;

namespace ScheduleWidget
{
    /// <summary>
    /// The app's own replacement for MessageBox.Show: same arguments and results, but drawn like the other extra windows
    /// (theme colors, rounded corners, no grey Windows frame). Enter picks the main action, Esc the safe one, Ctrl+C copies.
    /// Crash paths (App.DispatcherUnhandledException, RenderRecovery) keep the system box because WPF may be broken there.
    /// </summary>
    public static class AppDialog
    {
        public static MessageBoxResult Show(string message, string title, MessageBoxButton buttons = MessageBoxButton.OK,
            MessageBoxImage image = MessageBoxImage.None) => Show(null, message, title, buttons, image);

        public static MessageBoxResult Show(Window owner, string message, string title, MessageBoxButton buttons = MessageBoxButton.OK,
            MessageBoxImage image = MessageBoxImage.None)
        {
            var dispatcher = Application.Current?.Dispatcher;
            if (dispatcher != null && !dispatcher.CheckAccess())
                return dispatcher.Invoke(() => Show(owner, message, title, buttons, image));
            try { return Build(owner, message ?? "", title ?? "", buttons, image); }
            catch (Exception ex) when (ex is InvalidOperationException || ex is System.ComponentModel.Win32Exception)
            {
                // Mid-shutdown or without a usable window station: the system box still gets the message across.
                return MessageBox.Show(message ?? "", title ?? "", buttons, image);
            }
        }

        /// <summary>Checks only: answers <see cref="Choose"/> instead of the window (the choices → the index picked, -1 = 취소).</summary>
        internal static Func<string[], int> ChooseOverride { get; set; }

        /// <summary>
        /// A question with its own answers (반복 일정: 이 일정만 / 이후 모든 일정 …), plus 취소 first. Returns the index of the
        /// answer picked, or -1 (취소, Esc, closed). The last answer is the main one (Enter).
        /// </summary>
        public static int Choose(Window owner, string message, string title, params string[] choices) =>
            ChooseWith(owner, message, title, choices.Length - 1, choices);

        /// <summary>
        /// <see cref="Choose"/> with the main answer (Enter, focused) given: the safe one where the others reach further
        /// (반복 일정 삭제: 이 일정만, never 모든 반복 일정).
        /// </summary>
        public static int ChooseWith(Window owner, string message, string title, int main, params string[] choices)
        {
            if (ChooseOverride != null) return ChooseOverride(choices);
            var dispatcher = Application.Current?.Dispatcher;
            if (dispatcher != null && !dispatcher.CheckAccess())
                return dispatcher.Invoke(() => ChooseWith(owner, message, title, main, choices));
            var actions = new List<(string, MessageBoxResult, bool)> { ("취소", MessageBoxResult.Cancel, false) };
            for (int i = 0; i < choices.Length; i++) actions.Add((choices[i], (MessageBoxResult)(100 + i), i == main));
            MessageBoxResult picked;
            try { picked = Build(owner, message ?? "", title ?? "", MessageBoxButton.OKCancel, MessageBoxImage.Question, actions, choices.Length > 2 ? 520 : 420); }
            catch (Exception ex) when (ex is InvalidOperationException || ex is System.ComponentModel.Win32Exception) { return -1; }
            int index = (int)picked - 100;
            return index >= 0 && index < choices.Length ? index : -1;
        }

        private static MessageBoxResult Build(Window owner, string message, string title, MessageBoxButton buttons, MessageBoxImage image,
            IList<(string, MessageBoxResult, bool)> custom = null, double width = 420)
        {
            MessageBoxResult safe = custom != null ? MessageBoxResult.Cancel : buttons == MessageBoxButton.OK ? MessageBoxResult.OK
                : buttons == MessageBoxButton.YesNo ? MessageBoxResult.No : MessageBoxResult.Cancel;
            MessageBoxResult result = safe;

            var window = new Window
            {
                Title = title.Length == 0 ? "ScheduleWidget" : title,
                Width = width, SizeToContent = SizeToContent.Height, ResizeMode = ResizeMode.NoResize,
                FontFamily = new FontFamily("Segoe UI, Malgun Gothic"), FontSize = 13,
                Language = System.Windows.Markup.XmlLanguage.GetLanguage("ko-KR"), UseLayoutRounding = true
            };
            TextOptions.SetTextFormattingMode(window, TextFormattingMode.Display);
            window.Resources.MergedDictionaries.Add(new ResourceDictionary
                { Source = new Uri("/ScheduleWidget;component/Styles/AuxiliaryStyles.xaml", UriKind.Relative) });
            window.Resources["AuxButtonCorners"] = new CornerRadius(8);
            window.SetResourceReference(Control.BackgroundProperty, "AuxSurfaceBrush");
            window.SetResourceReference(Control.ForegroundProperty, "AuxInkBrush");

            // Icon, title and message.
            var head = new Grid { Margin = new Thickness(26, 26, 26, 22) };
            head.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            head.ColumnDefinitions.Add(new ColumnDefinition());
            var badge = Badge(image);
            if (badge != null) head.Children.Add(badge);
            var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            Grid.SetColumn(text, 1);
            if (title.Length != 0)
                text.Children.Add(new TextBlock { Text = title, FontSize = 17, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap,
                    Margin = new Thickness(0, badge == null ? 0 : 9, 0, 8) });
            var body = new TextBlock { Text = message, FontSize = 13.5, LineHeight = 22, TextWrapping = TextWrapping.Wrap };
            body.SetResourceReference(TextBlock.ForegroundProperty, title.Length == 0 ? "AuxInkBrush" : "AuxMutedBrush");
            text.Children.Add(body);
            head.Children.Add(text);

            // Actions, main one last (right), as in the update window.
            var row = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
            Button first = null;
            foreach (var (label, value, main) in custom ?? Actions(buttons).ToList())
            {
                var button = new Button { Content = label, MinWidth = 88, Padding = new Thickness(12, 0, 12, 0), Height = 40, Margin = new Thickness(8, 0, 0, 0),
                    IsDefault = main, IsCancel = value == safe && buttons != MessageBoxButton.OK };
                if (window.TryFindResource(main ? "AuxPrimaryButton" : "AuxUtilityButton") is Style style) button.Style = style;
                if (!main) button.Resources["AuxButtonCorners"] = new CornerRadius(8);
                if (main) { button.FontWeight = FontWeights.SemiBold; first = button; }
                button.Click += (s, e) => { result = value; window.DialogResult = true; };
                row.Children.Add(button);
            }
            var footer = new Border { Padding = new Thickness(26, 14, 26, 16), BorderThickness = new Thickness(0, 1, 0, 0), Child = row };
            footer.SetResourceReference(Border.BackgroundProperty, "AuxCanvasBrush");
            footer.SetResourceReference(Border.BorderBrushProperty, "AuxHairlineBrush");

            var layout = new DockPanel();
            DockPanel.SetDock(footer, Dock.Bottom);
            layout.Children.Add(footer);
            layout.Children.Add(head);
            window.Content = layout;
            ChromelessWindow.Apply(window, addCloseButton: false);

            window.PreviewKeyDown += (s, e) =>
            {
                if (e.Key == Key.Escape) { result = safe; window.DialogResult = false; e.Handled = true; }
                else if (e.Key == Key.C && Keyboard.Modifiers == ModifierKeys.Control)
                {
                    try { Clipboard.SetText((title.Length == 0 ? "" : title + Environment.NewLine) + message); } catch (Exception) { }
                    e.Handled = true;
                }
            };
            window.ContentRendered += (s, e) => first?.Focus();

            if (owner != null && owner != window && owner.IsVisible)
            {
                window.Owner = owner;
                window.Topmost = owner.Topmost;
                window.WindowStartupLocation = WindowStartupLocation.CenterOwner;
            }
            else
            {
                // No visible window to sit on (tray only, start-up): stay in front of the desktop widget.
                window.Topmost = true;
                window.ShowInTaskbar = true;
                window.WindowStartupLocation = WindowStartupLocation.CenterScreen;
            }
            System.Windows.Automation.AutomationProperties.SetName(window, title.Length == 0 ? message : title);
            window.ShowDialog();
            return result;
        }

        private static IEnumerable<(string, MessageBoxResult, bool)> Actions(MessageBoxButton buttons)
        {
            switch (buttons)
            {
                case MessageBoxButton.OKCancel:
                    yield return ("취소", MessageBoxResult.Cancel, false);
                    yield return ("확인", MessageBoxResult.OK, true);
                    break;
                case MessageBoxButton.YesNo:
                    yield return ("아니요", MessageBoxResult.No, false);
                    yield return ("예", MessageBoxResult.Yes, true);
                    break;
                case MessageBoxButton.YesNoCancel:
                    yield return ("취소", MessageBoxResult.Cancel, false);
                    yield return ("아니요", MessageBoxResult.No, false);
                    yield return ("예", MessageBoxResult.Yes, true);
                    break;
                default:
                    yield return ("확인", MessageBoxResult.OK, true);
                    break;
            }
        }

        // A tinted circle with a line symbol; tints read on every theme because the fill is the symbol color at low alpha.
        private static FrameworkElement Badge(MessageBoxImage image)
        {
            string color, data;
            switch (image)
            {
                case MessageBoxImage.Error: color = "#D14B5A"; data = "M8,8 L16,16 M16,8 L8,16"; break;
                case MessageBoxImage.Warning: color = "#D08A14"; data = "M12,6 L12,13 M12,17.5 L12,17.6"; break;
                case MessageBoxImage.Question: color = "#6459DF"; data = "M9,9.5 C9,7.5 10.4,6.5 12,6.5 C13.7,6.5 15,7.6 15,9.2 C15,11.5 12,11.6 12,14 M12,17.5 L12,17.6"; break;
                case MessageBoxImage.Information: color = "#6459DF"; data = "M12,11 L12,17.5 M12,6.5 L12,6.6"; break;
                default: return null;
            }
            var tone = (Color)ColorConverter.ConvertFromString(color);
            var circle = new Border
            {
                Width = 44, Height = 44, CornerRadius = new CornerRadius(22), Margin = new Thickness(0, 0, 16, 0), VerticalAlignment = VerticalAlignment.Top,
                Background = new SolidColorBrush(Color.FromArgb(0x26, tone.R, tone.G, tone.B)),
                Child = new Path
                {
                    Data = Geometry.Parse(data), Width = 24, Height = 24, Stretch = Stretch.None, Stroke = new SolidColorBrush(tone),
                    StrokeThickness = 2.4, StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round, StrokeLineJoin = PenLineJoin.Round,
                    HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center
                }
            };
            return circle;
        }
    }
}
