using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace ScheduleWidget.Checks
{
    internal static partial class Checks
    {
        // A calendar in memory that repeats: a repeating event (RRULE FREQ=WEEKLY/MONTHLY/YEARLY, UNTIL) is listed date by date
        // with singleEvents=true (ids "<event>_yyyyMMdd" all-day, "<event>_yyyyMMddTHHmmssZ" timed), as itself otherwise. A
        // date patched or deleted becomes an exception, like on Google.
        private sealed class RepeatCalendarHandler : HttpMessageHandler
        {
            internal readonly Dictionary<string, JObject> Events = new Dictionary<string, JObject>();
            internal readonly Dictionary<string, JObject> Exceptions = new Dictionary<string, JObject>(); // date id → event (or cancelled)
            internal readonly List<string> Requests = new List<string>();
            internal readonly Dictionary<string, JObject> Deleted = new Dictionary<string, JObject>(); // whole events deleted
            internal readonly HashSet<string> RefuseDelete = new HashSet<string>(); // Google answers 400 to deleting these

            // What the Google Calendar app does: one date deleted, or the whole repeating event.
            internal void DeleteDateThere(string dateId)
            {
                var date = Exceptions.TryGetValue(dateId, out JObject ex) ? ex : Instance(dateId);
                date["status"] = "cancelled";
                Exceptions[dateId] = date;
            }

            internal void DeleteEventThere(string id)
            {
                Events.Remove(id);
                Deleted[id] = new JObject { ["id"] = id, ["status"] = "cancelled" };
            }

            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellation)
            {
                string path = request.RequestUri.AbsolutePath;
                string id = path.EndsWith("/events") ? null : Uri.UnescapeDataString(path.Substring(path.LastIndexOf('/') + 1));
                string method = request.Method.Method;
                Requests.Add(method + " " + (id ?? "events"));
                JObject body = request.Content == null ? null : JObject.Parse(await request.Content.ReadAsStringAsync());
                if (method == "GET" && id == null)
                {
                    var query = request.RequestUri.Query;
                    bool single = query.Contains("singleEvents=true"), withDeleted = query.Contains("showDeleted=true");
                    DateTime from = DateTimeOffset.Parse(Uri.UnescapeDataString(Between(query, "timeMin=", "&"))).LocalDateTime.Date;
                    DateTime to = DateTimeOffset.Parse(Uri.UnescapeDataString(Between(query, "timeMax=", "&"))).LocalDateTime.Date;
                    var items = new JArray();
                    foreach (var e in Events.Values)
                    {
                        if (e["recurrence"] == null) { items.Add(e.DeepClone()); continue; }
                        if (!single) { items.Add(e.DeepClone()); continue; }
                        foreach (var date in Expand(e, from, to, withDeleted)) items.Add(date);
                    }
                    if (withDeleted) foreach (var e in Deleted.Values) items.Add(e.DeepClone());
                    return Json(new JObject { ["items"] = items, ["timeZone"] = "Asia/Seoul" });
                }
                if (method == "GET")
                {
                    if (Deleted.TryGetValue(id, out JObject del)) return Json(del);
                    if (Exceptions.TryGetValue(id, out JObject ex)) return Json(ex);
                    return Events.TryGetValue(id, out JObject e) ? Json(e) : new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("{}") };
                }
                if (method == "POST")
                {
                    string newId = (string)body["id"];
                    if (Events.ContainsKey(newId)) return new HttpResponseMessage(HttpStatusCode.Conflict) { Content = new StringContent("{}") };
                    body["status"] = "confirmed";
                    Events[newId] = body;
                    return Json(body);
                }
                if (method == "PATCH")
                {
                    JObject there;
                    if (Events.TryGetValue(id, out there))
                    {
                        there.Merge(body, new JsonMergeSettings { MergeArrayHandling = MergeArrayHandling.Replace });
                        return Json(there);
                    }
                    if (!Exceptions.TryGetValue(id, out there)) there = Instance(id);
                    if (there == null) return new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("{}") };
                    there.Merge(body, new JsonMergeSettings { MergeArrayHandling = MergeArrayHandling.Replace });
                    Exceptions[id] = there;
                    return Json(there);
                }
                if (method == "DELETE")
                {
                    if (RefuseDelete.Contains(id)) return new HttpResponseMessage(HttpStatusCode.BadRequest) { Content = new StringContent("{}") };
                    if (Events.ContainsKey(id))
                    {
                        DeleteEventThere(id);
                        foreach (string key in Exceptions.Keys.Where(k => k.StartsWith(id + "_", StringComparison.Ordinal)).ToList()) Exceptions.Remove(key);
                        return new HttpResponseMessage(HttpStatusCode.NoContent) { Content = new StringContent("") };
                    }
                    var date = Exceptions.TryGetValue(id, out JObject ex) ? ex : Instance(id);
                    if (date == null) return new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("{}") };
                    date["status"] = "cancelled";
                    Exceptions[id] = date;
                    return new HttpResponseMessage(HttpStatusCode.NoContent) { Content = new StringContent("") };
                }
                throw new InvalidOperationException("Unexpected repeat request: " + method + " " + path);
            }

            private static string Between(string text, string start, string end)
            {
                int a = text.IndexOf(start, StringComparison.Ordinal) + start.Length, b = text.IndexOf(end, a, StringComparison.Ordinal);
                return b < 0 ? text.Substring(a) : text.Substring(a, b - a);
            }

            // The date of a repeating event an id names, as the event makes it (null when it makes none there).
            private JObject Instance(string id)
            {
                int cut = id.LastIndexOf('_');
                if (cut <= 0 || !Events.TryGetValue(id.Substring(0, cut), out JObject master)) return null;
                return Expand(master, DateTime.MinValue.AddYears(1), DateTime.MaxValue.AddYears(-1), withCancelled: true).FirstOrDefault(d => (string)d["id"] == id);
            }

            internal IEnumerable<JObject> Expand(JObject master, DateTime from, DateTime to, bool withCancelled = false)
            {
                string rule = (string)((JArray)master["recurrence"])[0];
                string freq = rule.Split(';')[0].Substring("RRULE:FREQ=".Length);
                string untilText = rule.Contains("UNTIL=") ? rule.Substring(rule.IndexOf("UNTIL=") + 6) : null;
                bool timed = master["start"]["dateTime"] != null;
                DateTime start = timed ? DateTimeOffset.Parse((string)master["start"]["dateTime"]).LocalDateTime : DateTime.ParseExact((string)master["start"]["date"], "yyyy-MM-dd", CultureInfo.InvariantCulture);
                DateTime end = timed ? DateTimeOffset.Parse((string)master["end"]["dateTime"]).LocalDateTime : DateTime.ParseExact((string)master["end"]["date"], "yyyy-MM-dd", CultureInfo.InvariantCulture);
                DateTime? until = null;
                if (untilText != null)
                    until = untilText.Contains("T")
                        ? DateTime.ParseExact(untilText, "yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal).ToLocalTime()
                        : DateTime.ParseExact(untilText, "yyyyMMdd", CultureInfo.InvariantCulture).AddDays(1).AddTicks(-1);
                for (int i = 0; i < 2000; i++)
                {
                    DateTime day;
                    if (freq == "DAILY") day = start.AddDays(i);
                    else if (freq == "WEEKLY") day = start.AddDays(7 * i);
                    else
                    {
                        int months = freq == "MONTHLY" ? i : i * 12;
                        var first = new DateTime(start.Year, start.Month, 1).AddMonths(months);
                        if (start.Day > DateTime.DaysInMonth(first.Year, first.Month)) continue;
                        day = new DateTime(first.Year, first.Month, start.Day) + start.TimeOfDay;
                    }
                    if ((until.HasValue && day > until.Value) || day.Date > to) yield break;
                    if (day.Date < from) continue;
                    string date = (string)master["id"] + "_" + (timed ? day.ToUniversalTime().ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture) : day.ToString("yyyyMMdd", CultureInfo.InvariantCulture));
                    JObject copy;
                    if (Exceptions.TryGetValue(date, out JObject ex))
                    {
                        if ((string)ex["status"] == "cancelled" && !withCancelled) continue;
                        copy = (JObject)ex.DeepClone();
                    }
                    else
                    {
                        copy = (JObject)master.DeepClone();
                        copy.Remove("recurrence");
                        copy["id"] = date;
                        copy["recurringEventId"] = master["id"];
                        TimeSpan length = end - start;
                        if (timed)
                        {
                            copy["start"] = new JObject { ["dateTime"] = new DateTimeOffset(day).ToString("yyyy-MM-dd'T'HH:mm:sszzz"), ["timeZone"] = "Asia/Seoul" };
                            copy["end"] = new JObject { ["dateTime"] = new DateTimeOffset(day + length).ToString("yyyy-MM-dd'T'HH:mm:sszzz"), ["timeZone"] = "Asia/Seoul" };
                            copy["originalStartTime"] = new JObject { ["dateTime"] = new DateTimeOffset(day).ToString("yyyy-MM-dd'T'HH:mm:sszzz") };
                        }
                        else
                        {
                            copy["start"] = new JObject { ["date"] = day.ToString("yyyy-MM-dd") };
                            copy["end"] = new JObject { ["date"] = (day + length).ToString("yyyy-MM-dd") };
                            copy["originalStartTime"] = new JObject { ["date"] = day.ToString("yyyy-MM-dd") };
                        }
                    }
                    yield return copy;
                }
            }

            private static HttpResponseMessage Json(JObject body) =>
                new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body.ToString()) };
        }

        private static GoogleCalendarService RepeatCalendar(RepeatCalendarHandler handler)
        {
            var service = new GoogleCalendarService(new HttpClient(handler)) { InsertPacing = TimeSpan.Zero };
            SetField(service, "accessToken", "checks-access");
            SetField(service, "accessTokenExpires", DateTime.UtcNow.AddHours(1));
            return service;
        }

        private static string D(DateTime day) => day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

        private static void RepeatChecks()
        {
            Run("Repeating rules give the right dates (weekly, monthly 31st, yearly Feb 29, end, skips)", RepeatDates);
            Run("Repeating dates are made near now, once, and follow edits and deletes", RepeatMaterializeAndEdits);
            Run("A repeating schedule goes to Google as one repeating event and its dates link", RepeatGoogleRoundTrip);
            Run("A repeating schedule made on another PC is kept here with its dates", RepeatGoogleOtherPc);
            Run("A weekly event made in Google Calendar is kept as a rule (its far dates show); shared or odd ones stay date by date", RepeatGoogleMadeThere);
            Run("A timed repeating schedule carries the calendar's time zone and its end", RepeatGoogleTimed);
            Run("Dates and repeating schedules deleted in Google Calendar go here too", RepeatGoogleDeletedThere);
            Run("One-off schedules deleted in Google Calendar go here too (edited here: kept)", OneOffGoogleDeletedThere);
            Run("Deleting here deletes any event without guests on Google (shared ones stay there)", OwnershipWithoutGuests);
            Run("Review fixes: edits survive deletions and color changes, no doubled or piled-up dates, odd rules stay Google's", RepeatReviewFixes);
            Run("The arrow previews list a repeating schedule once, with its kind, even when its next date is months away", RepeatPreviewOnce);
            Run("The calendar and list editors make, edit and delete repeating schedules", RepeatEditors);
        }

        private static void RepeatEditors()
        {
            DateTime today = DateTime.Today;
            var data = new AppData { MiniCharacterVisible = false, MiniPlayerVisible = false };
            var store = Store("repeat-editors");
            var mini = new MiniWindow(data, () => { store.SaveData(data); return true; }, () => { });
            var asked = new List<string>();
            int answer = -1;
            AppDialog.ChooseOverride = choices => { asked.Add(string.Join("/", choices)); return answer; };
            try
            {
                PrepareNewSchedule(mini, today);
                Control<System.Windows.Controls.TextBox>(mini, "MiniTitleInput").Text = "운동";
                var repeat = Control<System.Windows.Controls.ComboBox>(mini, "MiniRepeatCombo");
                Require(repeat.Items.Count == 5 && string.Join("/", repeat.Items.Cast<System.Windows.Controls.ComboBoxItem>().Select(i => (string)i.Content)) == "반복 안 함/매일/매주/매월/매년" &&
                    repeat.SelectedIndex == 0, "The calendar's 반복 list is not 반복 안 함/매일/매주/매월/매년.");
                repeat.SelectedIndex = 2;
                Call(mini, "SaveMiniSchedule_Click", mini, ClickArgs());
                Require(data.RepeatingSchedules.Count == 1 && data.Schedules.Count(s => s.IsRepeating) == 9, "Saving with 매주 did not make the dates.");
                Require(store.LoadData().Data.RepeatingSchedules.Count == 1, "The rule was not saved.");

                // 수정 → 이 일정만.
                var second = data.Schedules.First(s => s.SeriesDate == D(today.AddDays(7)));
                Call(mini, "EditMiniSchedule_Click", new System.Windows.Controls.Button { DataContext = second }, ClickArgs());
                Require(repeat.SelectedIndex == 2, "The editor did not show the date's repeat.");
                Control<System.Windows.Controls.TextBox>(mini, "MiniTitleInput").Text = "운동 (짧게)";
                answer = 0;
                Call(mini, "SaveMiniSchedule_Click", mini, ClickArgs());
                Require(asked.Count == 1 && asked[0] == "이 일정만/이 일정 및 이후 일정", "Which dates was not asked: " + string.Join(";", asked));
                Require(second.Title == "운동 (짧게)" && data.Schedules.Count(s => s.Title == "운동 (짧게)") == 1 && data.RepeatingSchedules[0].Title == "운동",
                    "이 일정만 changed more than that date.");

                // 삭제 → 취소, then 모든 반복 일정.
                answer = -1;
                Call(mini, "DeleteMiniSchedule_Click", new System.Windows.Controls.Button { DataContext = second }, ClickArgs());
                Require(data.Schedules.Contains(second) && asked.Last() == "이 일정만/이 일정 및 이후 일정/모든 반복 일정", "취소 still deleted.");
                answer = 2;
                Call(mini, "DeleteMiniSchedule_Click", new System.Windows.Controls.Button { DataContext = second }, ClickArgs());
                Require(data.RepeatingSchedules.Count == 0 && !data.Schedules.Any(s => s.IsRepeating), "모든 반복 일정 left dates.");
                Require(store.LoadData().Data.RepeatingSchedules.Count == 0, "The deletion was not saved.");
            }
            finally { AppDialog.ChooseOverride = null; mini.Close(); }

            var main = new MainWindow();
            ((TrayService)Field(main, "trayService")).Dispose();
            var listData = new AppData { StartupEnabled = false, BringToFrontHotKeyEnabled = false, MiniCharacterVisible = false };
            var listStore = Store("repeat-list");
            SetField(main, "dataStore", listStore); SetField(main, "appData", listData);
            AppDialog.ChooseOverride = choices => throw new InvalidOperationException("A changed repeat should not ask: " + string.Join("/", choices));
            try
            {
                Call(main, "ResetDateToToday");
                // The add form's row fits at the narrowest window: 시간 지정 · 여러 날 · 반복 · the time box, nothing cut off.
                foreach (double width in new[] { 300.0, 360.0 })
                {
                    var root = (FrameworkElement)main.Content;
                    root.Measure(new Size(width, 500));
                    root.Arrange(new Rect(0, 0, width, 500));
                    root.UpdateLayout();
                    var button = Control<System.Windows.Controls.ComboBox>(main, "AddRepeatCombo");
                    var timeBox = Control<System.Windows.Controls.TextBox>(main, "AddTimeInput");
                    double right = button.TransformToAncestor(root).Transform(new Point(button.ActualWidth, 0)).X;
                    double timeLeft = timeBox.TransformToAncestor(root).Transform(new Point(0, 0)).X;
                    Require(button.ActualWidth > 30 && right <= timeLeft - 2, "The 반복 button runs into the time box at " + width + ": " + right + " vs " + timeLeft);
                }
                Control<System.Windows.Controls.TextBox>(main, "TitleInput").Text = "월간 보고";
                var add = Control<System.Windows.Controls.ComboBox>(main, "AddRepeatCombo");
                var placeholder = Control<System.Windows.Controls.TextBlock>(main, "AddRepeatPlaceholder");
                Require(add.SelectedIndex == -1 && placeholder.Visibility == Visibility.Visible, "The add row does not start at 반복.");
                add.SelectedIndex = 0; // 반복 안 함 → back to the empty "반복"
                main.Dispatcher.Invoke(new Action(() => { }), System.Windows.Threading.DispatcherPriority.ApplicationIdle);
                Require(add.SelectedIndex == -1 && placeholder.Visibility == Visibility.Visible, "반복 안 함 did not show 반복 again.");
                add.SelectedIndex = 3;
                Require(placeholder.Visibility == Visibility.Collapsed, "반복 stayed over 매월.");
                Call(main, "AddButton_Click", main, ClickArgs());
                Require(listData.RepeatingSchedules.Count == 1 && listData.RepeatingSchedules[0].Repeat == RepeatRules.Monthly &&
                    listData.Schedules.Count(s => s.IsRepeating) >= 2 && add.SelectedIndex == -1 && placeholder.Visibility == Visibility.Visible, "The list's add form did not make a monthly rule.");

                // 수정 with 매년 picked: always this and the later dates (not asked).
                var first = listData.Schedules.First(s => s.SeriesDate == D(today));
                Call(main, "OpenInlineEdit", first);
                var edit = Control<System.Windows.Controls.ComboBox>(main, "InlineEditRepeatCombo");
                Require(edit.SelectedIndex == 3, "The list editor did not show 매월.");
                edit.SelectedIndex = 4;
                Call(main, "InlineEditSaveButton_Click", main, ClickArgs());
                Require(listData.RepeatingSchedules.Count == 1 && listData.RepeatingSchedules[0].Repeat == RepeatRules.Yearly &&
                    listData.Schedules.Count(s => s.IsRepeating) == 2, "Picking 매년 in the list editor did not replace the rule.");
                Require(listStore.LoadData().Data.RepeatingSchedules.Single().Repeat == RepeatRules.Yearly, "The list edit was not saved.");
            }
            finally { AppDialog.ChooseOverride = null; SetField(main, "closingApp", true); main.Close(); }
        }

        private static void RepeatDates()
        {
            var weekly = RepeatRules.NewRule("주간", "2026-12-03", null, null, null, RepeatRules.Weekly);
            var days = RepeatRules.Dates(weekly, new DateTime(2026, 12, 1), new DateTime(2026, 12, 31)).Select(D).ToList();
            Require(string.Join(",", days) == "2026-12-03,2026-12-10,2026-12-17,2026-12-24,2026-12-31", "Weekly dates: " + string.Join(",", days));
            days = RepeatRules.Dates(weekly, new DateTime(2026, 12, 11), new DateTime(2026, 12, 24)).Select(D).ToList();
            Require(string.Join(",", days) == "2026-12-17,2026-12-24", "Weekly dates from the middle: " + string.Join(",", days));

            var daily = RepeatRules.NewRule("매일", "2026-12-03", null, null, null, RepeatRules.Daily);
            days = RepeatRules.Dates(daily, new DateTime(2026, 12, 1), new DateTime(2026, 12, 6)).Select(D).ToList();
            Require(string.Join(",", days) == "2026-12-03,2026-12-04,2026-12-05,2026-12-06", "Daily dates: " + string.Join(",", days));
            Require(RepeatRules.CheckLength(RepeatRules.Daily, new DateTime(2026, 12, 3), "2026-12-04") != null &&
                RepeatRules.CheckLength(RepeatRules.Daily, new DateTime(2026, 12, 3), "2026-12-03") == null, "A daily rule took a 여러 날 schedule.");
            var dailyDates = new List<ScheduleItem>();
            var oldDaily = RepeatRules.NewRule("오래된 매일", D(DateTime.Today.AddYears(-2)), null, null, null, RepeatRules.Daily);
            RepeatRules.Materialize(dailyDates, new List<ScheduleItem> { oldDaily }, DateTime.Today);
            Require(dailyDates.Count <= 30 + 57 + 1, "A daily rule made too many past dates: " + dailyDates.Count);

            var monthly = RepeatRules.NewRule("말일", "2026-01-31", null, null, null, RepeatRules.Monthly);
            days = RepeatRules.Dates(monthly, new DateTime(2026, 1, 1), new DateTime(2026, 7, 31)).Select(D).ToList();
            Require(string.Join(",", days) == "2026-01-31,2026-03-31,2026-05-31,2026-07-31", "Monthly 31st (months without it skipped): " + string.Join(",", days));

            var yearly = RepeatRules.NewRule("윤일", "2024-02-29", null, null, null, RepeatRules.Yearly);
            days = RepeatRules.Dates(yearly, new DateTime(2024, 1, 1), new DateTime(2032, 12, 31)).Select(D).ToList();
            Require(string.Join(",", days) == "2024-02-29,2028-02-29,2032-02-29", "Yearly Feb 29: " + string.Join(",", days));
            var birthday = RepeatRules.NewRule("생일", "2020-12-19", null, null, null, RepeatRules.Yearly);
            Require(D(RepeatRules.NextDate(birthday, new DateTime(2026, 12, 20)).Value) == "2027-12-19", "Next yearly date.");

            weekly.RepeatUntil = "2026-12-17";
            weekly.RepeatSkips = new List<string> { "2026-12-10" };
            days = RepeatRules.Dates(weekly, new DateTime(2026, 12, 1), new DateTime(2026, 12, 31)).Select(D).ToList();
            Require(string.Join(",", days) == "2026-12-03,2026-12-17", "End and skipped dates: " + string.Join(",", days));
            Require(RepeatRules.Gives(weekly, new DateTime(2026, 12, 10)) && !RepeatRules.Gives(weekly, new DateTime(2026, 12, 24)), "Gives ignores skips, keeps the end.");

            Require(RepeatRules.Label(RepeatRules.Weekly, new DateTime(2026, 12, 17)) == "매주 목요일", "Weekly label.");
            Require(RepeatRules.Label(RepeatRules.Monthly, new DateTime(2026, 12, 17)) == "매월 17일", "Monthly label.");
            Require(RepeatRules.Label(RepeatRules.Yearly, new DateTime(2026, 12, 17)) == "매년 12월 17일", "Yearly label.");
            Require(RepeatRules.CheckLength(RepeatRules.Weekly, new DateTime(2026, 12, 1), "2026-12-07") == null &&
                RepeatRules.CheckLength(RepeatRules.Weekly, new DateTime(2026, 12, 1), "2026-12-08") != null, "A weekly range longer than a week was allowed.");
        }

        private static void RepeatMaterializeAndEdits()
        {
            DateTime today = DateTime.Today;
            var schedules = new List<ScheduleItem>();
            var rules = new List<ScheduleItem>();
            var weekly = RepeatRules.NewRule("운동", D(today), null, "07:00", "#112233", RepeatRules.Weekly);
            rules.Add(weekly);
            Require(RepeatRules.Materialize(schedules, rules, today), "Nothing was made.");
            Require(schedules.Count == 9 && schedules.All(s => s.SeriesId == weekly.Id && s.Time == "07:00" && s.Color == "#112233"),
                "Eight weeks of a weekly rule: " + schedules.Count);
            Require(!RepeatRules.Materialize(schedules, rules, today), "A second pass made dates again.");
            Require(schedules.All(s => !GoogleCalendarSync.Changed(s) && GoogleCalendarSync.Pending(s, today) == false), "A made date looked edited or waiting.");

            // A date moved alone is never made again on its old day; the calendar page further ahead gets its dates.
            var moved = schedules[1];
            moved.Period = D(today.AddDays(8));
            Require(!RepeatRules.Materialize(schedules, rules, today), "A moved date came back.");
            Require(RepeatRules.Materialize(schedules, rules, today, today.AddDays(90)) && schedules.Count == 13, "A later page did not get its dates: " + schedules.Count);

            // A yearly rule: at least its next date, however far.
            var yearly = RepeatRules.NewRule("기념일", D(today.AddDays(200)), null, null, null, RepeatRules.Yearly);
            rules.Add(yearly);
            RepeatRules.Materialize(schedules, rules, today);
            Require(schedules.Count(s => s.SeriesId == yearly.Id) == 1, "A yearly rule did not show its next date.");

            // 삭제: this one / the later ones / all.
            var third = schedules.First(s => s.SeriesId == weekly.Id && s.SeriesDate == D(today.AddDays(14)));
            RepeatRules.RemoveOne(schedules, rules, third);
            RepeatRules.Materialize(schedules, rules, today, today.AddDays(90));
            Require(!schedules.Any(s => s.SeriesDate == D(today.AddDays(14)) && s.SeriesId == weekly.Id) && weekly.RepeatSkips.Contains(D(today.AddDays(14))),
                "A date deleted alone came back.");
            var fifth = schedules.First(s => s.SeriesId == weekly.Id && s.SeriesDate == D(today.AddDays(28)));
            RepeatRules.RemoveFollowing(schedules, rules, fifth);
            RepeatRules.Materialize(schedules, rules, today, today.AddDays(90));
            Require(weekly.RepeatUntil == D(today.AddDays(27)) && schedules.Where(s => s.SeriesId == weekly.Id).All(s => string.CompareOrdinal(s.SeriesDate, D(today.AddDays(28))) < 0),
                "The later dates did not go.");

            // 수정 → 이후: from the second date, the old rule ends and a new one starts; from the first, it is replaced.
            var second = schedules.First(s => s.SeriesId == weekly.Id && s.SeriesDate == D(today.AddDays(7)));
            second.IsCompleted = false;
            var edited = new ScheduleItem { Title = "수영", Period = D(today.AddDays(8)), Time = "08:00" };
            var now = RepeatRules.ChangeFollowing(schedules, rules, second, edited, RepeatRules.Weekly, today);
            var next = rules.Single(r => r.Title == "수영");
            Require(weekly.RepeatUntil == D(today.AddDays(6)) && next.Period == D(today.AddDays(8)) && next.Color == "#112233" && now != null && now.SeriesId == next.Id,
                "Splitting a rule went wrong.");
            Require(schedules.Count(s => s.SeriesId == weekly.Id) == 1 && schedules.Any(s => s.SeriesId == next.Id && s.Time == "08:00"), "The old and new dates are mixed.");
            var first = schedules.Single(s => s.SeriesId == weekly.Id);
            RepeatRules.ChangeFollowing(schedules, rules, first, new ScheduleItem { Title = "요가", Period = D(today), Time = null }, RepeatRules.Monthly, today);
            Require(!rules.Contains(weekly) && rules.Any(r => r.Title == "요가" && r.Repeat == RepeatRules.Monthly), "Editing from the first date did not replace the rule.");

            // 반복 안 함 from a date: the rule ends there and that date stays alone.
            var yoga = rules.Single(r => r.Title == "요가");
            var yogaFirst = schedules.Single(s => s.SeriesId == yoga.Id && s.SeriesDate == yoga.Period);
            var single = RepeatRules.ChangeFollowing(schedules, rules, yogaFirst, new ScheduleItem { Title = "요가 끝", Period = D(today) }, null, today);
            Require(!rules.Contains(yoga) && single.SeriesId == null && schedules.Contains(single) && !schedules.Any(s => s.SeriesId == yoga.Id),
                "Stopping a repeat did not leave one schedule.");

            // A single schedule starting to repeat; a color for the rule; all deleted.
            var plain = new ScheduleItem { Title = "회의", Period = D(today), GoogleEventId = "plainevent" };
            schedules.Add(plain);
            var meeting = RepeatRules.StartRepeating(schedules, rules, plain, new ScheduleItem { Title = "회의", Period = D(today) }, RepeatRules.Monthly, today);
            Require(!schedules.Contains(plain) && schedules.Count(s => s.SeriesId == meeting.Id) >= 2, "A schedule did not start repeating.");
            RepeatRules.SetColor(schedules, rules, schedules.First(s => s.SeriesId == meeting.Id), "#ABCDEF");
            Require(meeting.Color == "#ABCDEF" && schedules.Where(s => s.SeriesId == meeting.Id).All(s => s.Color == "#ABCDEF"), "The color did not go to the rule's dates.");
            RepeatRules.RemoveAll(schedules, rules, meeting);
            Require(!rules.Contains(meeting) && !schedules.Any(s => s.SeriesId == meeting.Id), "Deleting all left something.");

            // A date whose rule is gone becomes a single schedule.
            var orphan = new ScheduleItem { Title = "고아", Period = D(today), SeriesId = Guid.NewGuid(), SeriesDate = D(today) };
            schedules.Add(orphan);
            RepeatRules.Materialize(schedules, rules, today);
            Require(orphan.SeriesId == null && orphan.SeriesDate == null, "A date without its rule kept the link.");

            // Saved and read back: the rules and the dates' links stay.
            var data = new AppData();
            data.RepeatingSchedules.Add(RepeatRules.NewRule("저장", D(today), null, null, null, RepeatRules.Weekly));
            RepeatRules.Materialize(data.Schedules, data.RepeatingSchedules, today);
            var back = JsonConvert.DeserializeObject<AppData>(JsonConvert.SerializeObject(data));
            Require(back.RepeatingSchedules.Count == 1 && back.Schedules.All(s => s.SeriesId == back.RepeatingSchedules[0].Id) && back.Schedules.Count == data.Schedules.Count,
                "The repeat did not survive a save.");
        }

        private static void RepeatGoogleRoundTrip()
        {
            DateTime today = DateTime.Today;
            using (var handler = new RepeatCalendarHandler())
            {
                var service = RepeatCalendar(handler);
                var settings = new GoogleCalendarSettings { Enabled = true, OwnershipVersion = 1 };
                var schedules = new List<ScheduleItem>();
                var rules = new List<ScheduleItem> { RepeatRules.NewRule("주간 회의", D(today), null, null, "#6459DF", RepeatRules.Weekly) };
                var rule = rules[0];
                RepeatRules.Materialize(schedules, rules, today);
                int dates = schedules.Count;

                WithoutUiContext(() => service.SyncAsync(settings, schedules, null, rules));
                Require(handler.Events.Count == 1 && handler.Events.Values.Single()["recurrence"] != null, "The rule did not go up as one repeating event.");
                Require(handler.Requests.Count(r => r.StartsWith("POST")) == 1, "Dates were sent one by one: " + string.Join(", ", handler.Requests));
                Require((string)handler.Events.Values.Single()["recurrence"][0] == "RRULE:FREQ=WEEKLY", "Wrong RRULE: " + handler.Events.Values.Single()["recurrence"]);
                Require(rule.GoogleEventId != null && !GoogleCalendarSync.PendingRule(rule) && schedules.Count == dates, "The rule was not marked as sent.");
                Require(settings.SyncedSeriesIds.Contains(rule.GoogleEventId), "The repeating event was not remembered.");

                WithoutUiContext(() => service.SyncAsync(settings, schedules, null, rules));
                Require(schedules.Count == dates, "Linking the dates made copies: " + schedules.Count + " vs " + dates);
                var linked = schedules.Where(s => s.GoogleEventId != null).ToList();
                Require(linked.Count == 9 && linked.All(s => s.GoogleEventId.StartsWith(rule.GoogleEventId + "_")), "The dates did not link: " + linked.Count);
                Require(!handler.Requests.Any(r => r.StartsWith("PATCH")), "Linking sent patches: " + string.Join(", ", handler.Requests));

                // 완료 of one date: that date only.
                var done = schedules.First(s => s.SeriesDate == D(today.AddDays(7)));
                done.IsCompleted = true;
                handler.Requests.Clear();
                WithoutUiContext(() => service.SyncAsync(settings, schedules, null, rules));
                Require(handler.Requests.Count(r => r.StartsWith("PATCH")) == 1 && handler.Exceptions.ContainsKey(done.GoogleEventId) &&
                    (string)handler.Exceptions[done.GoogleEventId]["extendedProperties"]["private"]["scheduleWidgetCompleted"] == "1",
                    "완료 of one date did not reach that date: " + string.Join(", ", handler.Requests));

                // 삭제 → 이 일정만: that date goes on Google too.
                var gone = schedules.First(s => s.SeriesDate == D(today.AddDays(14)));
                string goneId = gone.GoogleEventId;
                RepeatRules.RemoveOne(schedules, rules, gone);
                handler.Requests.Clear();
                WithoutUiContext(() => service.SyncAsync(settings, schedules, null, rules));
                Require(handler.Requests.Contains("DELETE " + goneId) && (string)handler.Exceptions[goneId]["status"] == "cancelled", "The date was not deleted on Google.");
                handler.Requests.Clear();
                WithoutUiContext(() => service.SyncAsync(settings, schedules, null, rules));
                Require(!schedules.Any(s => s.SeriesDate == D(today.AddDays(14))) && !handler.Requests.Any(r => !r.StartsWith("GET")),
                    "A settled sync still changed something: " + string.Join(", ", handler.Requests));

                // A title for the later dates: the old event ends, a new one starts.
                var third = schedules.First(s => s.SeriesDate == D(today.AddDays(21)));
                RepeatRules.ChangeFollowing(schedules, rules, third, new ScheduleItem { Title = "격주 회의", Period = third.Period }, RepeatRules.Weekly, today);
                handler.Requests.Clear();
                WithoutUiContext(() => service.SyncAsync(settings, schedules, null, rules));
                WithoutUiContext(() => service.SyncAsync(settings, schedules, null, rules));
                Require(handler.Events.Count == 2 && ((string)handler.Events[rule.GoogleEventId]["recurrence"][0]).Contains("UNTIL=" + today.AddDays(20).ToString("yyyyMMdd")),
                    "Splitting did not end the old event: " + handler.Events[rule.GoogleEventId]["recurrence"]);
                var titles = schedules.Where(s => string.CompareOrdinal(s.Period, D(today.AddDays(21))) >= 0 && s.SeriesId.HasValue).Select(s => s.Title).Distinct().ToList();
                Require(titles.Count == 1 && titles[0] == "격주 회의" && schedules.Count(s => s.SeriesDate == D(today.AddDays(21))) == 1, "The later dates did not take the new title.");

                // 모든 반복 일정 삭제: the repeating event goes on Google.
                var newRule = rules.Single(r => r.Title == "격주 회의");
                string newId = newRule.GoogleEventId;
                RepeatRules.RemoveAll(schedules, rules, newRule);
                WithoutUiContext(() => service.SyncAsync(settings, schedules, null, rules));
                Require(!handler.Events.ContainsKey(newId) && !settings.SyncedSeriesIds.Contains(newId), "Deleting every date left the repeating event on Google.");
                int left = schedules.Count;
                WithoutUiContext(() => service.SyncAsync(settings, schedules, null, rules));
                Require(schedules.Count == left, "Dates came back after the event was deleted.");
            }
        }

        private static void RepeatGoogleOtherPc()
        {
            DateTime today = DateTime.Today;
            using (var handler = new RepeatCalendarHandler())
            {
                // PC A makes a monthly rule and takes one date out.
                var settingsA = new GoogleCalendarSettings { Enabled = true, OwnershipVersion = 1 };
                var schedulesA = new List<ScheduleItem>();
                var rulesA = new List<ScheduleItem> { RepeatRules.NewRule("월세", D(today), null, null, null, RepeatRules.Weekly) };
                RepeatRules.Materialize(schedulesA, rulesA, today);
                var serviceA = RepeatCalendar(handler);
                WithoutUiContext(() => serviceA.SyncAsync(settingsA, schedulesA, null, rulesA));
                WithoutUiContext(() => serviceA.SyncAsync(settingsA, schedulesA, null, rulesA));
                RepeatRules.RemoveOne(schedulesA, rulesA, schedulesA.First(s => s.SeriesDate == D(today.AddDays(7))));
                WithoutUiContext(() => serviceA.SyncAsync(settingsA, schedulesA, null, rulesA));

                // PC B: an empty widget signed in to the same calendar.
                var settingsB = new GoogleCalendarSettings { Enabled = true, OwnershipVersion = 1 };
                var schedulesB = new List<ScheduleItem>();
                var rulesB = new List<ScheduleItem>();
                WithoutUiContext(() => RepeatCalendar(handler).SyncAsync(settingsB, schedulesB, null, rulesB));
                Require(rulesB.Count == 1 && rulesB[0].GoogleEventId == rulesA[0].GoogleEventId && rulesB[0].Repeat == RepeatRules.Weekly,
                    "PC B did not keep the repeating event as a rule.");
                Require(!schedulesB.Any(s => s.SeriesDate == D(today.AddDays(7))), "PC B made the date taken out on PC A.");
                Require(schedulesB.Count(s => s.SeriesId == rulesB[0].Id) == schedulesA.Count(s => s.SeriesId == rulesA[0].Id) &&
                    schedulesB.Where(s => s.SeriesId.HasValue && s.Overlaps(today, today.AddDays(55))).All(s => s.GoogleEventId != null),
                    "PC B's dates did not match PC A's: " + schedulesB.Count + " vs " + schedulesA.Count);
                Require(!handler.Requests.Skip(handler.Requests.Count - 6).Any(r => r.StartsWith("POST") || r.StartsWith("PATCH")), "PC B sent the rule back.");

                // An older version brought the dates one by one: they join the rule instead of doubling.
                var settingsC = new GoogleCalendarSettings { Enabled = true, OwnershipVersion = 1 };
                var schedulesC = new List<ScheduleItem>();
                WithoutUiContext(() => RepeatCalendar(handler).SyncAsync(settingsC, schedulesC));
                Require(schedulesC.Count >= 8 && schedulesC.All(s => s.SeriesId == null), "The dates were not brought one by one without rules.");
                var rulesC = new List<ScheduleItem>();
                settingsC.ReadStartedUtc = null;
                WithoutUiContext(() => RepeatCalendar(handler).SyncAsync(settingsC, schedulesC, null, rulesC));
                Require(rulesC.Count == 1 && schedulesC.Where(s => s.Overlaps(today, today.AddDays(55))).All(s => s.SeriesId == rulesC[0].Id) &&
                    schedulesC.GroupBy(s => s.Period).All(g => g.Count() == 1), "Older one-by-one dates doubled.");
            }
        }

        private static void RepeatGoogleMadeThere()
        {
            DateTime today = DateTime.Today;
            string[] days = { "SU", "MO", "TU", "WE", "TH", "FR", "SA" };
            JObject Master(string id, string title, string rule) => new JObject
            {
                ["id"] = id, ["status"] = "confirmed", ["summary"] = title,
                ["start"] = new JObject { ["date"] = D(today) }, ["end"] = new JObject { ["date"] = D(today.AddDays(1)) },
                ["recurrence"] = new JArray(rule)
            };
            using (var handler = new RepeatCalendarHandler())
            {
                handler.Events["gweekly"] = Master("gweekly", "필라테스", "RRULE:FREQ=WEEKLY;BYDAY=" + days[(int)today.DayOfWeek]);
                handler.Events["gweekly"]["start"]["date"] = D(today.AddDays(-63)); // began long ago: its past is not made here
                handler.Events["gweekly"]["end"]["date"] = D(today.AddDays(-62));
                handler.Events["gthursdays"] = Master("gthursdays", "목요일마다", "RRULE:FREQ=MONTHLY;BYDAY=TH");
                var meeting = Master("gmeeting", "팀 회의", "RRULE:FREQ=WEEKLY");
                meeting["attendees"] = new JArray(new JObject { ["email"] = "teammate@example.com" }, new JObject { ["email"] = "me@example.com", ["self"] = true });
                handler.Events["gmeeting"] = meeting;
                handler.Events["gbiweekly"] = Master("gbiweekly", "격주 일정", "RRULE:FREQ=WEEKLY;INTERVAL=2");
                handler.Events["gdaily"] = Master("gdaily", "물 마시기", "RRULE:FREQ=DAILY");
                handler.Events["gweekdays"] = Master("gweekdays", "평일 출근", "RRULE:FREQ=DAILY;BYDAY=MO,TU,WE,TH,FR");

                var settings = new GoogleCalendarSettings { Enabled = true, OwnershipVersion = 1 };
                var schedules = new List<ScheduleItem>();
                var rules = new List<ScheduleItem>();
                var service = RepeatCalendar(handler);
                WithoutUiContext(() => service.SyncAsync(settings, schedules, null, rules));
                WithoutUiContext(() => service.SyncAsync(settings, schedules, null, rules));
                var daily = rules.FirstOrDefault(r => r.GoogleEventId == "gdaily");
                Require(rules.Count == 2 && daily?.Repeat == RepeatRules.Daily && schedules.Count(s => s.SeriesId == daily.Id) >= 56 &&
                    schedules.Where(s => s.SeriesId == daily.Id && s.Overlaps(today, today.AddDays(55))).All(s => s.GoogleEventId != null),
                    "The Google Calendar daily event was not kept as a rule with linked dates.");
                Require(schedules.Any(s => s.Title == "평일 출근" && s.SeriesId == null), "A weekdays-only event did not come date by date.");
                rules.Remove(daily);
                schedules.RemoveAll(s => s.SeriesId == daily.Id);
                WithoutUiContext(() => service.SyncAsync(settings, schedules, null, rules));
                handler.Requests.Clear();
                Require(rules.Count == 1 && rules[0].GoogleEventId == "gweekly" && rules[0].Repeat == RepeatRules.Weekly && !handler.Events.ContainsKey("gdaily"),
                    "The Google Calendar weekly event was not kept as a rule: " + string.Join(", ", rules.Select(r => r.GoogleEventId)));
                Require(schedules.Where(s => s.Title == "필라테스" && s.Overlaps(today, today.AddDays(55))).All(s => s.SeriesId == rules[0].Id && s.GoogleEventId != null),
                    "Its dates did not link to the rule.");
                Require(schedules.Where(s => s.SeriesId == rules[0].Id).All(s => string.CompareOrdinal(s.Period, D(today)) >= 0),
                    "A Google Calendar rule made its past dates here: " + string.Join(",", schedules.Where(s => s.SeriesId == rules[0].Id).Select(s => s.Period)));
                Require(schedules.Any(s => s.Title == "목요일마다" && s.SeriesId == null), "MONTHLY;BYDAY=TH was taken for a monthly rule.");
                Require(schedules.Any(s => s.Title == "팀 회의" && s.SeriesId == null) && schedules.Any(s => s.Title == "격주 일정" && s.SeriesId == null),
                    "A shared or every-2-weeks event did not come date by date.");
                Require(!handler.Requests.Any(r => r.StartsWith("POST") || r.StartsWith("PATCH")), "Keeping it as a rule sent something: " + string.Join(", ", handler.Requests));

                // A year ahead in the calendar: its date is there.
                RepeatRules.Materialize(schedules, rules, today, today.AddYears(1));
                Require(schedules.Any(s => s.SeriesId == rules[0].Id && s.Period == D(today.AddDays(364))), "A date a year ahead did not show.");

                // 모든 반복 일정 deleted here: deleted in Google Calendar too.
                schedules.RemoveAll(s => s.SeriesId == rules[0].Id);
                rules.Clear();
                WithoutUiContext(() => service.SyncAsync(settings, schedules, null, rules));
                Require(!handler.Events.ContainsKey("gweekly") && handler.Events.ContainsKey("gmeeting"), "Deleting it here did not delete it there.");
            }
        }

        private static void RepeatGoogleDeletedThere()
        {
            DateTime today = DateTime.Today;
            using (var handler = new RepeatCalendarHandler())
            {
                var service = RepeatCalendar(handler);
                var settings = new GoogleCalendarSettings { Enabled = true, OwnershipVersion = 1 };
                var schedules = new List<ScheduleItem>();
                var rules = new List<ScheduleItem>
                {
                    RepeatRules.NewRule("주간", D(today), null, null, null, RepeatRules.Weekly),
                    RepeatRules.NewRule("시간 있는 주간", D(today), null, "10:00", null, RepeatRules.Weekly),
                    RepeatRules.NewRule("월간", D(today), null, null, null, RepeatRules.Monthly)
                };
                RepeatRules.Materialize(schedules, rules, today);
                WithoutUiContext(() => service.SyncAsync(settings, schedules, null, rules));
                WithoutUiContext(() => service.SyncAsync(settings, schedules, null, rules)); // the dates link (and today's full read is done)
                Require(schedules.All(s => s.GoogleEventId != null), "The dates did not link.");

                // One date deleted in the Google Calendar app: gone here at the next (quick) sync, not made again, not sent.
                foreach (var rule in rules.Take(2))
                {
                    var date = schedules.First(s => s.SeriesId == rule.Id && s.SeriesDate == D(today.AddDays(14)));
                    handler.DeleteDateThere(date.GoogleEventId);
                }
                handler.Requests.Clear();
                WithoutUiContext(() => service.SyncAsync(settings, schedules, null, rules));
                Require(!schedules.Any(s => s.SeriesDate == D(today.AddDays(14)) && s.SeriesId.HasValue) &&
                    rules.Take(2).All(r => r.RepeatSkips != null && r.RepeatSkips.Contains(D(today.AddDays(14)))),
                    "A date deleted in Google Calendar stayed here.");
                Require(!handler.Requests.Any(r => !r.StartsWith("GET")), "Taking a deletion sent something: " + string.Join(", ", handler.Requests));
                RepeatRules.Materialize(schedules, rules, today, today.AddDays(90));
                Require(!schedules.Any(s => s.SeriesDate == D(today.AddDays(14)) && s.SeriesId.HasValue), "The deleted date was made again.");

                // The whole repeating event deleted there: the rule and its dates go here, nothing goes back up.
                var monthly = rules.Single(r => r.Title == "월간");
                string monthlyId = monthly.GoogleEventId;
                handler.DeleteEventThere(monthlyId);
                handler.Requests.Clear();
                WithoutUiContext(() => service.SyncAsync(settings, schedules, null, rules));
                Require(!rules.Contains(monthly) && !schedules.Any(s => s.SeriesId == monthly.Id) && !settings.SyncedSeriesIds.Contains(monthlyId),
                    "A repeating schedule deleted in Google Calendar stayed here.");
                Require(!handler.Requests.Any(r => !r.StartsWith("GET")), "Taking the deletion sent something: " + string.Join(", ", handler.Requests));
                WithoutUiContext(() => service.SyncAsync(settings, schedules, null, rules));
                Require(!handler.Events.ContainsKey(monthlyId) && handler.Events.Count == 2, "The deleted repeating event came back.");

                // 이후 일정 삭제 there (the event now ends): the later dates go here.
                var weekly = rules.Single(r => r.Title == "주간");
                handler.Events[weekly.GoogleEventId]["recurrence"] = new JArray("RRULE:FREQ=WEEKLY;UNTIL=" + today.AddDays(20).ToString("yyyyMMdd"));
                WithoutUiContext(() => service.SyncAsync(settings, schedules, null, rules));
                Require(weekly.RepeatUntil == D(today.AddDays(20)) && schedules.Where(s => s.SeriesId == weekly.Id).All(s => string.CompareOrdinal(s.SeriesDate, D(today.AddDays(20))) <= 0) &&
                    schedules.Count(s => s.SeriesId == weekly.Id) == 2, "The later dates stayed after the event ended there.");

                // An edit here wins over a deletion there: the date stays (and goes up).
                var timed = rules.Single(r => r.Title == "시간 있는 주간");
                var kept = schedules.First(s => s.SeriesId == timed.Id && s.SeriesDate == D(today.AddDays(21)));
                kept.Title = "고친 회의";
                handler.DeleteDateThere(kept.GoogleEventId);
                WithoutUiContext(() => service.SyncAsync(settings, schedules, null, rules));
                Require(schedules.Contains(kept) && kept.Title == "고친 회의", "A date edited here went with a deletion there.");

                // A date gone without a trace (no longer listed as deleted): a full read takes it away too.
                var quiet = schedules.First(s => s.SeriesId == timed.Id && s.SeriesDate == D(today.AddDays(28)));
                handler.DeleteDateThere(quiet.GoogleEventId);
                handler.Exceptions.Remove(quiet.GoogleEventId);
                handler.Exceptions[quiet.GoogleEventId] = new JObject { ["id"] = quiet.GoogleEventId, ["status"] = "cancelled" }; // listed without its date
                var fresh = RepeatCalendar(handler);
                WithoutUiContext(() => fresh.SyncAsync(settings, schedules, null, rules));
                Require(!schedules.Contains(quiet), "A full read kept a date deleted there.");
            }
        }

        private static void OwnershipWithoutGuests()
        {
            var owned = new List<string>();
            var remote = new List<GoogleEvent>
            {
                new GoogleEvent { Id = "madehere", AppTag = true },
                new GoogleEvent { Id = "madeingoogle" },
                new GoogleEvent { Id = "gweekly_20261221", Recurring = true },
                new GoogleEvent { Id = "meeting", Shared = true },
                new GoogleEvent { Id = "gmaster", Recurring = true, IsMaster = true }
            };
            GoogleCalendarSync.UpdateOwnership(owned, remote, new HashSet<string>(), false);
            Require(owned.OrderBy(id => id, StringComparer.Ordinal).SequenceEqual(new[] { "gweekly_20261221", "madehere", "madeingoogle" }),
                "Wrong events deleted on Google with the schedule: " + string.Join(", ", owned));
            remote[1].Shared = true; // guests added on Google later: stays there from now on
            GoogleCalendarSync.UpdateOwnership(owned, remote, new HashSet<string>(), false);
            Require(!owned.Contains("madeingoogle"), "An event that got guests would still be deleted on Google.");
        }

        private static void RepeatReviewFixes()
        {
            DateTime today = DateTime.Today;
            // A one-off event made repeating on Google: not taken for deleted; it becomes a rule, nothing deleted there.
            using (var handler = new RepeatCalendarHandler())
            {
                var settings = new GoogleCalendarSettings { Enabled = true, OwnershipVersion = 1 };
                var turned = new ScheduleItem { Title = "독서", Period = D(today.AddDays(2)) };
                var schedules = new List<ScheduleItem> { turned };
                var rules = new List<ScheduleItem>();
                WithoutUiContext(() => RepeatCalendar(handler).SyncAsync(settings, schedules, null, rules));
                string id = turned.GoogleEventId;
                handler.Events[id]["recurrence"] = new JArray("RRULE:FREQ=WEEKLY");
                handler.Requests.Clear();
                WithoutUiContext(() => RepeatCalendar(handler).SyncAsync(settings, schedules, null, rules));
                WithoutUiContext(() => RepeatCalendar(handler).SyncAsync(settings, schedules, null, rules));
                Require(handler.Events.ContainsKey(id) && !handler.Requests.Any(r => r.StartsWith("DELETE")), "The event made repeating was deleted: " + string.Join(", ", handler.Requests));
                Require(rules.Count == 1 && rules[0].GoogleEventId == id && !schedules.Contains(turned) &&
                    schedules.Count(s => s.Period == D(today.AddDays(2))) == 1, "The event made repeating did not become a rule in its place.");

                // Deleted here but Google refuses: not brought back as a rule.
                handler.RefuseDelete.Add(id);
                schedules.RemoveAll(s => s.SeriesId == rules[0].Id);
                rules.Clear();
                WithoutUiContext(() => RepeatCalendar(handler).SyncAsync(settings, schedules, null, rules));
                WithoutUiContext(() => RepeatCalendar(handler).SyncAsync(settings, schedules, null, rules));
                Require(rules.Count == 0 && !schedules.Any(s => s.Title == "독서"), "A repeating event Google kept came back after it was deleted here.");
            }

            // The whole series deleted there: a date edited here and not sent stays, as a single schedule.
            using (var handler = new RepeatCalendarHandler())
            {
                var settings = new GoogleCalendarSettings { Enabled = true, OwnershipVersion = 1 };
                var schedules = new List<ScheduleItem>();
                var rules = new List<ScheduleItem> { RepeatRules.NewRule("수영", D(today), null, null, null, RepeatRules.Weekly) };
                RepeatRules.Materialize(schedules, rules, today);
                var service = RepeatCalendar(handler);
                WithoutUiContext(() => service.SyncAsync(settings, schedules, null, rules));
                WithoutUiContext(() => service.SyncAsync(settings, schedules, null, rules));
                var edited = schedules.First(s => s.SeriesDate == D(today.AddDays(14)));
                edited.Title = "수영 (고침)";
                handler.DeleteEventThere(rules[0].GoogleEventId);
                WithoutUiContext(() => service.SyncAsync(settings, schedules, null, rules));
                Require(rules.Count == 0 && schedules.Count == 1 && schedules[0] == edited && edited.SeriesId == null, "A date edited here went with the series deleted there.");
            }

            // A color for the series keeps a date's edit not sent yet (it is not made "as the rule made it").
            {
                var schedules = new List<ScheduleItem>();
                var rules = new List<ScheduleItem> { RepeatRules.NewRule("산책", D(today), null, null, null, RepeatRules.Weekly) };
                RepeatRules.Materialize(schedules, rules, today);
                var done = schedules.First(s => s.SeriesDate == D(today.AddDays(7)));
                done.IsCompleted = true;
                RepeatRules.SetColor(schedules, rules, schedules.First(), "#E5484D");
                Require(done.Color == "#E5484D" && GoogleCalendarSync.Changed(done), "A color for the series made a completed date look untouched.");
            }

            // 이 일정 및 이후 일정 from the first date: a completed past date is not made a second time.
            {
                var schedules = new List<ScheduleItem>();
                var rules = new List<ScheduleItem> { RepeatRules.NewRule("독서 모임", D(today.AddDays(-14)), null, null, null, RepeatRules.Weekly) };
                RepeatRules.Materialize(schedules, rules, today);
                foreach (var s in schedules.Where(s => string.CompareOrdinal(s.Period, D(today)) < 0)) s.IsCompleted = true;
                var first = schedules.First(s => s.SeriesDate == D(today.AddDays(-14)));
                RepeatRules.ChangeFollowing(schedules, rules, first, new ScheduleItem { Title = "독서 모임 (새)", Period = first.Period }, RepeatRules.Weekly, today);
                Require(schedules.Count(s => s.Period == D(today.AddDays(-7))) == 1 && schedules.Single(s => s.Period == D(today.AddDays(-7))).IsCompleted &&
                    schedules.GroupBy(s => s.Period).All(g => g.Count() == 1), "A completed past date doubled after 이 일정 및 이후 일정.");
            }

            // A daily rule: a page years ahead shows its dates, and those far dates are not kept for good.
            {
                var schedules = new List<ScheduleItem>();
                var rules = new List<ScheduleItem> { RepeatRules.NewRule("물", D(today), null, null, null, RepeatRules.Daily) };
                RepeatRules.Materialize(schedules, rules, today, today.AddYears(3));
                Require(schedules.Any(s => s.Period == D(today.AddYears(3))) && schedules.Count < 300, "A page 3 years ahead: " + schedules.Count + " dates.");
                int shown = schedules.Count;
                RepeatRules.Materialize(schedules, rules, today); // a sync: the page's dates stay (no make-again loop)
                Require(schedules.Count == shown, "A sync took away the dates of the page on show.");
                RepeatRules.Materialize(schedules, rules, today, trimFar: true); // start / a new day
                Require(schedules.Count <= 58 && !schedules.Any(s => s.Period == D(today.AddYears(3))), "Far daily dates were kept: " + schedules.Count);
            }

            // 이 일정 및 이후 일정 on a completed date: the new rule's date is completed too.
            {
                var schedules = new List<ScheduleItem>();
                var rules = new List<ScheduleItem> { RepeatRules.NewRule("청소", D(today.AddDays(-7)), null, null, null, RepeatRules.Weekly) };
                RepeatRules.Materialize(schedules, rules, today);
                var done = schedules.First(s => s.SeriesDate == D(today));
                done.IsCompleted = true;
                var now = RepeatRules.ChangeFollowing(schedules, rules, done, new ScheduleItem { Title = "대청소", Period = D(today) }, RepeatRules.Weekly, today);
                Require(now != null && now.Title == "대청소" && now.IsCompleted, "A completed date lost its 완료 with 이 일정 및 이후 일정.");
            }

            // A timed date's id names its start in UTC: its date is this PC's.
            {
                var local = today.AddHours(8);
                string id = "abc_" + local.ToUniversalTime().ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture);
                Require(GoogleCalendarSync.IsRecurringInstanceId(id, out DateTime day) && day == today, "A timed date's id gave " + day.ToString("yyyy-MM-dd") + " for " + id);
            }

            // A date taken out here and not deleted on Google yet waits to go up (로그아웃 waits for it).
            {
                var rule = RepeatRules.NewRule("수업", D(today), null, null, null, RepeatRules.Weekly);
                rule.GoogleEventId = "lesson";
                rule.RepeatSkips = new List<string> { D(today.AddDays(7)) };
                var settings = new GoogleCalendarSettings { SyncedEventIds = new List<string> { "lesson_" + today.AddDays(7).ToString("yyyyMMdd"), "lesson_" + today.ToString("yyyyMMdd") } };
                var linkedToday = new ScheduleItem { Title = "수업", Period = D(today), SeriesId = rule.Id, SeriesDate = D(today), GoogleEventId = "lesson_" + today.ToString("yyyyMMdd") };
                Require(GoogleCalendarSync.UnsentSkips(settings, new[] { rule }, new[] { linkedToday }) == 1, "A date taken out here did not wait to go up.");
            }

            // The › preview at the calendar's last years does not throw.
            MiniWindow.BuildUpcomingSummary(new List<ScheduleItem>(), new DateTime(9995, 1, 1), today, rules: new List<ScheduleItem> { RepeatRules.NewRule("x", D(today), null, null, null, RepeatRules.Yearly) });

            // A failed save puts the very same schedules back.
            {
                var data = new AppData();
                var rule = RepeatRules.NewRule("요가", D(today), null, null, null, RepeatRules.Weekly);
                data.RepeatingSchedules.Add(rule);
                RepeatRules.Materialize(data.Schedules, data.RepeatingSchedules, today);
                var held = data.Schedules[1];
                int count = data.Schedules.Count;
                bool saved = ScheduleChanges.Repeat(data, () => RepeatRules.RemoveFollowing(data.Schedules, data.RepeatingSchedules, held), () => false);
                Require(!saved && data.Schedules.Count == count && data.Schedules.Contains(held) && data.RepeatingSchedules[0] == rule && rule.RepeatUntil == null,
                    "A failed save did not put the same schedules back.");
            }
        }

        private static void RepeatPreviewOnce()
        {
            DateTime today = DateTime.Today;
            var schedules = new List<ScheduleItem>();
            var weekly = RepeatRules.NewRule("수영", D(today), null, null, null, RepeatRules.Weekly);
            var yearly = RepeatRules.NewRule("생일", D(today.AddDays(200).AddYears(-1)), null, null, null, RepeatRules.Yearly);
            var rules = new List<ScheduleItem> { weekly, yearly };
            RepeatRules.Materialize(schedules, rules, today);
            schedules.RemoveAll(s => s.SeriesId == yearly.Id && string.CompareOrdinal(s.Period, D(today)) >= 0); // its next date not made yet
            schedules.Add(new ScheduleItem { Title = "치과", Period = D(today.AddDays(3)) });
            var next = MiniWindow.BuildUpcomingSummary(schedules, today, today, int.MaxValue, int.MaxValue, rules);
            var lines = next.Days.SelectMany(d => d.Lines).ToList();
            Require(lines.Count(l => l.Title == "수영") == 1 && lines.Single(l => l.Title == "수영").Item.Period == D(today) &&
                lines.Single(l => l.Title == "수영").Repeat == "매주", "The weekly schedule was not listed once, at its nearest date, as 매주.");
            Require(lines.Count(l => l.Title == "생일") == 1 && lines.Single(l => l.Title == "생일").Item.Period == D(today.AddDays(200)),
                "A yearly date months away was left out.");
            Require(lines.Single(l => l.Title == "치과").Repeat == null, "A single schedule got a repeat mark.");
            foreach (var s in schedules.Where(s => s.SeriesId == weekly.Id)) s.IsCompleted = false;
            var past = new List<ScheduleItem>(schedules);
            var old = RepeatRules.NewRule("수영", D(today.AddDays(-21)), null, null, null, RepeatRules.Weekly);
            RepeatRules.Materialize(past, new List<ScheduleItem> { old }, today);
            var before = MiniWindow.BuildPreviousSummary(past, today.AddDays(-1), today, int.MaxValue, int.MaxValue, new List<ScheduleItem> { old });
            var oldLines = before.Days.SelectMany(d => d.Lines).Where(l => l.Item.SeriesId == old.Id).ToList();
            Require(oldLines.Count == 1 && oldLines[0].Item.Period == D(today.AddDays(-7)), "The previous preview did not list the series once, at its latest date.");
        }

        private static void OneOffGoogleDeletedThere()
        {
            DateTime today = DateTime.Today;
            using (var handler = new RepeatCalendarHandler())
            {
                var service = RepeatCalendar(handler);
                var settings = new GoogleCalendarSettings { Enabled = true, OwnershipVersion = 1 };
                var gone = new ScheduleItem { Title = "지울 일정", Period = D(today.AddDays(3)) };
                var edited = new ScheduleItem { Title = "고칠 일정", Period = D(today.AddDays(5)) };
                var quiet = new ScheduleItem { Title = "조용히 사라진 일정", Period = D(today.AddDays(7)), Time = "09:00" };
                var far = new ScheduleItem { Title = "먼 일정", Period = D(today.AddYears(3)) };
                var past = new ScheduleItem { Title = "지난 일정", Period = D(today.AddYears(-2)) };
                var schedules = new List<ScheduleItem> { gone, edited, quiet, far, past };
                WithoutUiContext(() => service.SyncAsync(settings, schedules, null, new List<ScheduleItem>()));
                Require(schedules.All(s => s.GoogleEventId != null && s.GoogleSyncedHash != null), "The schedules did not go up.");

                // Deleted in the Google Calendar app: gone here at the next (quick) sync, nothing sent back.
                handler.DeleteEventThere(gone.GoogleEventId);
                handler.Requests.Clear();
                WithoutUiContext(() => service.SyncAsync(settings, schedules, null, new List<ScheduleItem>()));
                Require(!schedules.Contains(gone) && !settings.SyncedEventIds.Contains(gone.GoogleEventId), "A schedule deleted in Google Calendar stayed here.");
                Require(!handler.Requests.Any(r => !r.StartsWith("GET")), "Taking the deletion sent something: " + string.Join(", ", handler.Requests));

                // Edited here and deleted there: this PC wins, the schedule stays and goes up again.
                edited.Title = "고친 일정";
                handler.DeleteEventThere(edited.GoogleEventId);
                WithoutUiContext(() => service.SyncAsync(settings, schedules, null, new List<ScheduleItem>()));
                Require(schedules.Contains(edited) && edited.Title == "고친 일정", "A schedule edited here went with a deletion there.");

                // Gone without a trace: a full read takes it away, but never what lies outside the read range.
                handler.Events.Remove(quiet.GoogleEventId);
                handler.Events.Remove(far.GoogleEventId);
                handler.Events.Remove(past.GoogleEventId);
                handler.Deleted.Clear();
                WithoutUiContext(() => RepeatCalendar(handler).SyncAsync(settings, schedules, null, new List<ScheduleItem>()));
                Require(!schedules.Contains(quiet), "A full read kept a schedule deleted there.");
                Require(schedules.Contains(far) && schedules.Contains(past), "A schedule outside the read range was taken away.");
                Require(schedules.Contains(edited), "The schedule edited here was lost.");
            }
        }

        private static void RepeatGoogleTimed()
        {
            DateTime today = DateTime.Today;
            using (var handler = new RepeatCalendarHandler())
            {
                var settings = new GoogleCalendarSettings { Enabled = true, OwnershipVersion = 1 };
                var schedules = new List<ScheduleItem>();
                var rule = RepeatRules.NewRule("아침 회의", D(today), null, "09:30", null, RepeatRules.Weekly);
                rule.RepeatUntil = D(today.AddDays(30));
                var rules = new List<ScheduleItem> { rule };
                RepeatRules.Materialize(schedules, rules, today);
                Require(schedules.Count == 5, "A rule with an end made dates past it: " + schedules.Count);
                var service = RepeatCalendar(handler);
                WithoutUiContext(() => service.SyncAsync(settings, schedules, null, rules));
                var master = handler.Events.Values.Single();
                Require((string)master["start"]["timeZone"] == "Asia/Seoul" && (string)master["end"]["timeZone"] == "Asia/Seoul", "The time zone was not sent.");
                Require(((string)master["recurrence"][0]).StartsWith("RRULE:FREQ=WEEKLY;UNTIL=") && ((string)master["recurrence"][0]).EndsWith("Z"),
                    "A timed rule's end is not UTC: " + master["recurrence"]);
                var parsed = GoogleCalendarService.ParseEvent(master);
                Require(parsed.IsMaster && parsed.Repeat == RepeatRules.Weekly && parsed.RepeatUntil == rule.RepeatUntil && parsed.Time == "09:30",
                    "The repeating event did not read back as the rule.");
                WithoutUiContext(() => service.SyncAsync(settings, schedules, null, rules));
                Require(schedules.Count == 5 && schedules.All(s => s.GoogleEventId != null && s.Time == "09:30"), "Timed dates did not link.");

                // Every 2 weeks (made in Google Calendar) is not a rule this app keeps.
                var odd = (JObject)master.DeepClone();
                odd["recurrence"] = new JArray("RRULE:FREQ=WEEKLY;INTERVAL=2");
                Require(GoogleCalendarService.ParseEvent(odd).Repeat == null, "An every-2-weeks event was taken as weekly.");
            }
        }
    }
}
