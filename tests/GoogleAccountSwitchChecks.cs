using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;

namespace ScheduleWidget.Checks
{
    internal static partial class Checks
    {
        // A calendar in memory: lists what it holds (one-off and single dates alike), takes inserts and patches.
        private sealed class MemoryCalendarHandler : HttpMessageHandler
        {
            internal readonly Dictionary<string, JObject> Events = new Dictionary<string, JObject>();
            internal int Inserts, Patches, Lists;

            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellation)
            {
                string path = request.RequestUri.AbsolutePath;
                if (request.Method == HttpMethod.Get && path.EndsWith("/events"))
                {
                    Lists++;
                    return Json(new JObject { ["items"] = new JArray(Events.Values.Select(e => e.DeepClone())) });
                }
                if (request.Method == HttpMethod.Post && path.EndsWith("/events"))
                {
                    Inserts++;
                    JObject body = JObject.Parse(await request.Content.ReadAsStringAsync());
                    Events[(string)body["id"]] = body;
                    return Json(body);
                }
                if (request.Method.Method == "PATCH")
                {
                    Patches++;
                    string id = Uri.UnescapeDataString(path.Substring(path.LastIndexOf('/') + 1));
                    JObject body = JObject.Parse(await request.Content.ReadAsStringAsync());
                    JObject there = Events[id];
                    var merged = (JObject)there.DeepClone();
                    merged.Merge(body, new JsonMergeSettings { MergeArrayHandling = MergeArrayHandling.Replace });
                    Events[id] = merged;
                    return Json(merged);
                }
                throw new InvalidOperationException("Unexpected account-switch request: " + request.Method + " " + path);
            }

            private static HttpResponseMessage Json(JObject body) =>
                new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body.ToString()) };

            internal static JObject AllDay(string id, string title, DateTime day, string color = null)
            {
                var properties = new JObject { ["scheduleWidget"] = "1", ["scheduleWidgetCompleted"] = "0" };
                if (color != null) properties["scheduleWidgetColor"] = color;
                return new JObject
                {
                    ["id"] = id, ["summary"] = title, ["status"] = "confirmed",
                    ["start"] = new JObject { ["date"] = day.ToString("yyyy-MM-dd") },
                    ["end"] = new JObject { ["date"] = day.AddDays(1).ToString("yyyy-MM-dd") },
                    ["extendedProperties"] = new JObject { ["private"] = properties }
                };
            }
        }

        // No network at all: every Google request fails as if the PC were offline (the sign-in is kept).
        private sealed class OfflineGoogleHandler : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellation) =>
                throw new HttpRequestException("Simulated offline Google request.");
        }

        private static GoogleCalendarService MemoryCalendar(MemoryCalendarHandler handler)
        {
            var service = new GoogleCalendarService(new HttpClient(handler)) { InsertPacing = TimeSpan.Zero };
            SetField(service, "accessToken", "checks-access");
            SetField(service, "accessTokenExpires", DateTime.UtcNow.AddHours(1));
            return service;
        }

        // A service call waited for on the UI thread: without the dispatcher's context its continuations cannot deadlock.
        private static void WithoutUiContext(Func<Task> call)
        {
            var previous = SynchronizationContext.Current;
            try { SynchronizationContext.SetSynchronizationContext(null); call().GetAwaiter().GetResult(); }
            finally { SynchronizationContext.SetSynchronizationContext(previous); }
        }

        private static ScheduleItem SyncedItem(string title, DateTime day, string id, string color = null)
        {
            var item = new ScheduleItem { Title = title, Period = day.ToString("yyyy-MM-dd"), GoogleEventId = id, Color = color, GoogleEndMinutes = 1440 };
            item.GoogleSyncedHash = GoogleCalendarSync.Hash(item);
            item.GoogleSyncedColor = GoogleCalendarSync.ColorOf(item);
            item.GoogleSyncedPeriod = item.Period;
            return item;
        }

        private static void GoogleAccountSwitchChecks()
        {
            Run("Schedule colors travel with Google events and edits on either side", GoogleColorRoundTrip);
            Run("Only a calendar's first read brings its past year", GooglePastFill);
            Run("Another account's calendar replaces synced schedules and keeps unsent ones", GoogleAccountTakeover);
            Run("Same account, legacy link and first link keep every schedule", GoogleAccountKept);
            Run("The last sync before the link ends sends what waits", GoogleFinalSync);
            Run("A schedule already here links to its Google event and old copies leave", GoogleSameScheduleLinks);
        }

        private static void GoogleColorRoundTrip()
        {
            DateTime today = DateTime.Today;
            var colored = new ScheduleItem { Title = "색", Period = today.ToString("yyyy-MM-dd"), Color = "#6459df" };
            var body = GoogleCalendarService.EventBody(colored);
            Require((string)body["extendedProperties"]["private"]["scheduleWidgetColor"] == "#6459DF", "A new event did not carry the color.");
            Require(GoogleCalendarService.EventBody(new ScheduleItem { Title = "무색", Period = colored.Period })["extendedProperties"]["private"]["scheduleWidgetColor"] == null,
                "An event without a color got one.");

            var parsed = GoogleCalendarService.ParseEvent(MemoryCalendarHandler.AllDay("e1", "색", today, "#abcdef"));
            Require(parsed.Color == "#ABCDEF", "The color was not read from Google.");
            Require(GoogleCalendarService.ParseEvent(MemoryCalendarHandler.AllDay("e2", "색", today, "not-a-color")).Color == null, "A bad color was taken.");

            // Synced before colors were kept: a local color is sent once; an uncolored one stays as it is.
            var legacy = SyncedItem("예전", today, "legacy");
            legacy.GoogleSyncedColor = null;
            Require(!GoogleCalendarSync.Changed(legacy) && GoogleCalendarSync.OnCalendar(legacy), "An unchanged older schedule looked edited.");
            legacy.Color = "#112233";
            Require(GoogleCalendarSync.Changed(legacy) && GoogleCalendarSync.Pending(legacy, today), "A color change was not waiting to go up.");
            Require((string)GoogleCalendarService.PatchBody(legacy, true)["extendedProperties"]["private"]["scheduleWidgetColor"] == "#112233",
                "The patch did not send the color.");
            var cleared = SyncedItem("지움", today, "cleared", "#445566");
            cleared.Color = null;
            Require((string)GoogleCalendarService.PatchBody(cleared, true)["extendedProperties"]["private"]["scheduleWidgetColor"] == "",
                "A removed color was not cleared on Google.");

            // A color changed on Google comes here; one changed here goes there.
            var local = SyncedItem("원격", today, "remote-color", "#445566");
            var remote = GoogleCalendarService.ParseEvent(MemoryCalendarHandler.AllDay("remote-color", "원격", today, "#778899"));
            var plan = GoogleCalendarSync.Plan(new[] { local }, new[] { remote }, new[] { "remote-color" }, today);
            Require(plan.UpdateLocal.Count == 1 && plan.Patch.Count == 0, "A color changed on Google was not brought here.");
            local.Color = "#000000";
            plan = GoogleCalendarSync.Plan(new[] { local }, new[] { remote }, new[] { "remote-color" }, today);
            Require(plan.Patch.Count == 1 && plan.UpdateLocal.Count == 0, "A color changed here did not win.");

            using (var handler = new MemoryCalendarHandler())
            {
                handler.Events["remote-color"] = MemoryCalendarHandler.AllDay("remote-color", "원격", today, "#778899");
                var item = SyncedItem("원격", today, "remote-color", "#445566");
                var settings = new GoogleCalendarSettings { Enabled = true, OwnershipVersion = 1, SyncedEventIds = new List<string> { "remote-color" },
                    ReadStartedUtc = DateTime.UtcNow.AddHours(-1) };
                var schedules = new List<ScheduleItem> { item };
                WithoutUiContext(() => MemoryCalendar(handler).SyncAsync(settings, schedules));
                Require(item.Color == "#778899" && item.GoogleSyncedColor == "#778899", "Sync did not take the color from Google.");
            }
        }

        private static void GooglePastFill()
        {
            DateTime today = DateTime.Today;
            var old = GoogleCalendarService.ParseEvent(MemoryCalendarHandler.AllDay("old", "작년 일정", today.AddDays(-200)));
            var recent = GoogleCalendarService.ParseEvent(MemoryCalendarHandler.AllDay("recent", "최근 일정", today.AddDays(-5)));
            var plan = GoogleCalendarSync.Plan(new List<ScheduleItem>(), new[] { old, recent }, new[] { "kept" }, today);
            Require(plan.AddLocal.Count == 1 && plan.AddLocal[0].Id == "recent", "A later sync brought an old event back.");
            plan = GoogleCalendarSync.Plan(new List<ScheduleItem>(), new[] { old, recent }, new string[0], today, fillPast: true);
            Require(plan.AddLocal.Count == 2, "A calendar's first read left its past year out.");
            Require(GoogleCalendarSync.WindowStart(today) == today.AddYears(-1) && GoogleCalendarSync.RecentStart(today) == today.AddDays(-30),
                "The read ranges changed unexpectedly.");

            using (var handler = new MemoryCalendarHandler())
            {
                handler.Events["old"] = MemoryCalendarHandler.AllDay("old", "작년 일정", today.AddDays(-200));
                var settings = new GoogleCalendarSettings { Enabled = true, OwnershipVersion = 1 };
                var schedules = new List<ScheduleItem>();
                WithoutUiContext(() => MemoryCalendar(handler).SyncAsync(settings, schedules));
                Require(schedules.Count == 1 && schedules[0].Title == "작년 일정", "The first sync did not bring the past year.");
                Require(handler.Lists == 2, "Reading a year back took more than two list requests: " + handler.Lists);
            }
        }

        private static void GoogleSameScheduleLinks()
        {
            DateTime today = DateTime.Today, day = today.AddDays(-60);
            JObject Done(string id, string title)
            {
                var e = MemoryCalendarHandler.AllDay(id, title, day);
                e["extendedProperties"]["private"]["scheduleWidgetCompleted"] = "1";
                return e;
            }
            ScheduleItem Kept(string title) => new ScheduleItem { Title = title, Period = day.ToString("yyyy-MM-dd"), IsCompleted = true, Color = title == "색 있는 과제" ? "#123456" : null };

            // Plan: an old completed schedule kept here meets the same event on the new calendar's first read.
            var here = Kept("기말 과제");
            var other = Kept("다른 일정");
            var plan = GoogleCalendarSync.Plan(new[] { here, other }, new[] { GoogleCalendarService.ParseEvent(Done("e1", "기말 과제")) }, new string[0], today, fillPast: true);
            Require(plan.Link.Count == 1 && plan.Link[0].Key == here && plan.AddLocal.Count == 0, "A schedule already here was added again.");
            Require(plan.Insert.Count == 0 && plan.DropCopy.Count == 0, "Old completed schedules were sent or dropped: " + plan.Insert.Count + "/" + plan.DropCopy.Count);

            // An unlinked copy of a linked schedule that never goes up leaves; one that differs, or one still to send, stays.
            var linked = SyncedItem("기말 과제", day, "e1");
            linked.IsCompleted = true;
            linked.GoogleSyncedHash = GoogleCalendarSync.Hash(linked);
            var copy = Kept("기말 과제");
            var differs = Kept("기말 과제");
            differs.Time = "09:00";
            var recent = new ScheduleItem { Title = "기말 과제", Period = today.ToString("yyyy-MM-dd") };
            var recentLinked = SyncedItem("기말 과제", today, "e2");
            plan = GoogleCalendarSync.Plan(new[] { linked, copy, differs, recent, recentLinked }, new GoogleEvent[0], new[] { "e1", "e2" }, today);
            Require(plan.DropCopy.Count == 1 && plan.DropCopy[0] == copy, "The old copy was not the only one taken out.");
            Require(plan.Insert.Count == 1 && plan.Insert[0] == recent, "A schedule still to send was not sent.");

            // The whole sync: no duplicates, the color kept here goes up once, the copy leaves.
            using (var handler = new MemoryCalendarHandler())
            {
                handler.Events["e1"] = Done("e1", "기말 과제");
                handler.Events["e3"] = Done("e3", "색 있는 과제");
                var colored = Kept("색 있는 과제");
                var schedules = new List<ScheduleItem> { Kept("기말 과제"), colored, Kept("남는 일정") };
                var settings = new GoogleCalendarSettings { Enabled = true, OwnershipVersion = 1 };
                WithoutUiContext(() => MemoryCalendar(handler).SyncAsync(settings, schedules));
                Require(schedules.Count == 3 && schedules.Count(s => s.Title == "기말 과제") == 1, "The first read made a duplicate: " + schedules.Count);
                Require(schedules.Single(s => s.Title == "기말 과제").GoogleEventId == "e1" && colored.GoogleEventId == "e3", "The schedules were not linked.");
                Require(colored.Color == "#123456" && handler.Inserts == 0, "The local color was lost or something was sent twice.");
                Require(schedules.Single(s => s.Title == "남는 일정").GoogleEventId == null, "An old schedule not on Google was changed.");
                settings.ReadStartedUtc = null;
                WithoutUiContext(() => MemoryCalendar(handler).SyncAsync(settings, schedules));
                Require(handler.Patches == 1 && (string)handler.Events["e3"]["extendedProperties"]["private"]["scheduleWidgetColor"] == "#123456",
                    "The color kept here did not go up.");

                schedules.Add(Kept("기말 과제"));
                WithoutUiContext(() => MemoryCalendar(handler).SyncAsync(settings, schedules));
                Require(schedules.Count(s => s.Title == "기말 과제") == 1 && handler.Inserts == 0, "An old copy stayed or was sent.");
            }
        }

        private static MainWindow AccountSwitchWindow(AppData data, string storeName)
        {
            var main = new MainWindow();
            ((TrayService)Field(main, "trayService")).Dispose();
            var store = Store(storeName);
            store.SaveData(data);
            SetField(main, "appData", data);
            SetField(main, "dataStore", store);
            return main;
        }

        private static void CloseAccountSwitchWindow(MainWindow main)
        {
            SetField(main, "_dataUnavailable", true);
            Call(main, "MainWindow_Closed", main, EventArgs.Empty);
            main.Close();
        }

        private static void GoogleAccountTakeover()
        {
            DateTime today = DateTime.Today;
            var data = new AppData { MiniCharacterVisible = false, StartupEnabled = false, BringToFrontHotKeyEnabled = false };
            var g = data.GoogleCalendar;
            g.Enabled = true; g.Account = "new@example.invalid"; g.LinkedAccount = "new@example.invalid"; g.CalendarAccount = "old@example.invalid";
            g.ProtectedRefreshToken = SecretStore.Protect("checks-refresh");
            var onOld = SyncedItem("옛 계정에 있음", today, "old-1", "#123456");
            var edited = SyncedItem("고친 뒤 못 올림", today.AddDays(1), "old-2");
            edited.Title = "고친 뒤 못 올림 (수정)";
            var fresh = new ScheduleItem { Title = "새로 적음", Period = today.AddDays(2).ToString("yyyy-MM-dd") };
            var oldDone = new ScheduleItem { Title = "오래전 완료", Period = today.AddDays(-90).ToString("yyyy-MM-dd"), IsCompleted = true };
            data.Schedules.AddRange(new[] { onOld, edited, fresh, oldDone });
            g.SyncedEventIds.AddRange(new[] { "old-1", "old-2" }); g.OwnedEventIds.AddRange(new[] { "old-1", "old-2" });
            g.HiddenEvents["hidden"] = null; g.ReadStartedUtc = DateTime.UtcNow;

            var main = AccountSwitchWindow(data, "account-takeover");
            try
            {
                Call(main, "FollowCalendarAccount");
                Require(!data.Schedules.Contains(onOld), "A schedule already on the old calendar stayed here.");
                Require(data.Schedules.Contains(edited) && data.Schedules.Contains(fresh) && data.Schedules.Contains(oldDone), "An unsent schedule was lost.");
                Require(data.Schedules.All(s => s.GoogleEventId == null && s.GoogleSyncedHash == null && s.GoogleSyncedColor == null), "A kept schedule stayed linked to the old calendar.");
                Require(g.CalendarAccount == "new@example.invalid" && g.SyncedEventIds.Count == 0 && g.OwnedEventIds.Count == 0 &&
                    g.HiddenEvents.Count == 0 && g.ReadStartedUtc == null, "The old calendar's sync state was kept.");
                string notice = (string)Field(main, "googleCalendarNotice");
                Require(notice != null && notice.Contains("2개") && notice.Contains("new@example.invalid"), "The move was not announced: " + notice);
                string folder = Path.GetDirectoryName(((DataManager)Field(main, "dataStore")).DataFilePath);
                Require(Directory.GetFiles(folder, "schedules.before-account-switch-*.bak").Length == 1, "No backup was kept before the switch.");

                // The new calendar: its own events come in (the past year too), the unsent ones go up.
                using (var handler = new MemoryCalendarHandler())
                {
                    handler.Events["new-1"] = MemoryCalendarHandler.AllDay("new-1", "새 계정 일정", today.AddDays(-120), "#ABCDEF");
                    WithoutUiContext(() => MemoryCalendar(handler).SyncAsync(g, data.Schedules));
                    Require(data.Schedules.Any(s => s.Title == "새 계정 일정" && s.Color == "#ABCDEF"), "The new account's past event was not brought here.");
                    Require(handler.Inserts == 2 && edited.GoogleEventId != null && fresh.GoogleEventId != null && oldDone.GoogleEventId == null,
                        "The unsent schedules did not go up to the new account (inserts " + handler.Inserts + ").");
                }
            }
            finally { CloseAccountSwitchWindow(main); }
        }

        private static void GoogleAccountKept()
        {
            DateTime today = DateTime.Today;
            foreach (string scenario in new[] { "same", "legacy", "first" })
            {
                var data = new AppData { MiniCharacterVisible = false, StartupEnabled = false, BringToFrontHotKeyEnabled = false };
                var g = data.GoogleCalendar;
                g.Enabled = true; g.Account = "me@example.invalid"; g.LinkedAccount = scenario == "first" ? null : "me@example.invalid";
                g.CalendarAccount = scenario == "same" ? "ME@example.invalid" : null;
                var linked = SyncedItem("연결됨", today, "linked");
                var fresh = new ScheduleItem { Title = "새 일정", Period = today.ToString("yyyy-MM-dd") };
                if (scenario == "first") linked.GoogleEventId = linked.GoogleSyncedHash = null;
                else g.SyncedEventIds.Add("linked");
                data.Schedules.AddRange(new[] { linked, fresh });
                var main = AccountSwitchWindow(data, "account-kept-" + scenario);
                try
                {
                    Call(main, "FollowCalendarAccount");
                    Require(data.Schedules.Count == 2, scenario + ": a schedule left this PC.");
                    Require(scenario == "first" || (linked.GoogleEventId == "linked" && g.SyncedEventIds.Contains("linked")), scenario + ": a link was dropped.");
                    Require(scenario == "same" ? g.CalendarAccount == "ME@example.invalid" : g.CalendarAccount == "me@example.invalid", scenario + ": the calendar owner was not recorded.");
                    string notice = (string)Field(main, "googleCalendarNotice");
                    Require(scenario == "first" ? notice != null && notice.Contains("2개") : notice == null, scenario + ": wrong notice: " + notice);
                }
                finally { CloseAccountSwitchWindow(main); }
            }
        }

        private static void GoogleFinalSync()
        {
            DateTime today = DateTime.Today;
            var data = new AppData { MiniCharacterVisible = false, StartupEnabled = false, BringToFrontHotKeyEnabled = false };
            var g = data.GoogleCalendar;
            g.Enabled = true; g.Account = g.LinkedAccount = g.CalendarAccount = "me@example.invalid"; g.OwnershipVersion = 1;
            g.ProtectedRefreshToken = SecretStore.Protect("checks-refresh");
            for (int i = 0; i < 3; i++) data.Schedules.Add(new ScheduleItem { Title = "마지막 " + i, Period = today.AddDays(i).ToString("yyyy-MM-dd") });
            var main = AccountSwitchWindow(data, "account-final-sync");
            using (var handler = new MemoryCalendarHandler())
            {
                SetField(main, "googleCalendar", MemoryCalendar(handler));
                try
                {
                    var finish = (Task<int>)typeof(MainWindow).GetMethod("FinishGoogleCalendarAsync", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)
                        .Invoke(main, new object[0]);
                    CompleteUiTask(finish);
                    Require(finish.Result == 0 && handler.Inserts == 3, "The last sync left schedules unsent: " + finish.Result + " left, " + handler.Inserts + " sent.");
                    Require(!(bool)Field(main, "googleFinishing"), "The last sync never ended.");
                }
                finally { CloseAccountSwitchWindow(main); }
            }
        }
    }
}
