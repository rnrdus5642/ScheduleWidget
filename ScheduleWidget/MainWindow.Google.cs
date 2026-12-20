using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;

namespace ScheduleWidget
{
    // 구글 연동 in 설정: 구글 로그인 / 로그아웃 first, then two ON/OFF switches that work only while signed in —
    // 구글 캘린더 연동 (schedules) and 캐릭터도 구글 드라이브에 보관 (imported characters). Syncs run on start, every
    // about 5 minutes, and a few seconds after schedules or characters change. Quota waits
    // persist across restarts and manual actions; randomized timing spreads clients out.
    public partial class MainWindow
    {
        private readonly GoogleCalendarService googleCalendar = new GoogleCalendarService();
        private DispatcherTimer googlePeriodicTimer, googleSoonTimer;
        private bool googleSyncing, googleSyncAgain;
        private int googleWorkGeneration;
        private bool googleOwnSave;       // a sync is saving what it brought: not an edit to send back
        private long? googleLastSignature;
        private string googleLastError;   // schedules / sign-in
        private string googlePetStatus;   // characters
        private CancellationTokenSource googleSignIn;
        private int googleFailures;       // failed syncs in a row
        private DateTime googleRetryAt;   // (UTC) no automatic sync before this after failures
        private readonly Random googleTiming = new Random(Guid.NewGuid().GetHashCode());
        private int googlePetsVersion = -1; // CharacterCatalog.Version the last Drive sync accounted for
        private bool googleFinishing;          // the last sync before the calendar link ends is running
        private bool googleCalendarTurningOff; // 구글 캘린더 연동 switched off, its last sync still running
        private string googleCalendarNotice;   // schedules moved to the signed-in account's calendar (shown for a while)
        private DateTime googleCalendarNoticeUntil;

        private GoogleCalendarSettings GoogleSettings => appData?.GoogleCalendar;
        private bool GoogleConnected => !string.IsNullOrEmpty(GoogleSettings?.ProtectedRefreshToken);
        private bool GoogleCalendarOn => GoogleConnected && GoogleSettings.Enabled;
        private bool GooglePetsOn => GoogleConnected && GoogleSettings.PetsEnabled;
        private bool GoogleActive => GoogleCalendarOn || GooglePetsOn;

        private void CancelGoogleWork()
        {
            googleWorkGeneration++;
            googleSyncAgain = false;
            googleSoonTimer?.Stop();
            googleCalendar.CancelPendingOperations();
        }

        private void StartGoogleCalendar()
        {
            googlePeriodicTimer = new DispatcherTimer { Interval = GoogleSyncRetryPolicy.PeriodicDelay(googleTiming.NextDouble()) };
            googlePeriodicTimer.Tick += (s, e) =>
            {
                googlePeriodicTimer.Interval = GoogleSyncRetryPolicy.PeriodicDelay(googleTiming.NextDouble());
                RequestGoogleSync(now: true);
            };
            googleSoonTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(4) };
            googleSoonTimer.Tick += (s, e) => { googleSoonTimer.Stop(); RequestGoogleSync(now: true); };
            // A character imported or deleted here → keep Drive in step soon (not the characters a Drive sync itself brought).
            Action petsChanged = () => Dispatcher.BeginInvoke(new Action(() =>
            {
                if (!closingApp && !googleSyncing && GooglePetsOn && CharacterCatalog.Version != googlePetsVersion) RequestGoogleSync(now: false);
            }));
            CharacterCatalog.Changed += petsChanged;
            Closed += (s, e) => { googlePeriodicTimer.Stop(); googleSoonTimer.Stop(); googleSignIn?.Cancel(); CharacterCatalog.Changed -= petsChanged; };
            UpdateGoogleTimers();
            // The first sync also backs up migrated characters, after the randomized startup delay.
            if (GoogleActive) ScheduleGoogleSync(GoogleSyncRetryPolicy.StartupDelay(googleTiming.NextDouble()));
        }

        private void UpdateGoogleTimers()
        {
            if (googlePeriodicTimer == null) return;
            if (GoogleActive) { if (!googlePeriodicTimer.IsEnabled) googlePeriodicTimer.Start(); }
            else { googlePeriodicTimer.Stop(); googleSoonTimer.Stop(); }
        }

        // Every save passes here; only a real change to the schedules (not a window move) starts a sync soon. One saved while a
        // sync runs (not that sync's own save) goes up right after it — that sync may have read the list before the edit —
        // instead of waiting for the 5-minute timer.
        private void NoteSchedulesSaved()
        {
            if (!GoogleCalendarOn || googleOwnSave) return;
            if (ScheduleSignature() == googleLastSignature) return;
            if (googleSyncing) { googleSyncAgain = true; return; }
            RequestGoogleSync(now: false);
        }

        // What a sync brought (and the links it made) is saved as the sync's own save: nothing to send back.
        private void SaveGoogleSyncResult()
        {
            googleOwnSave = true;
            try { SaveDataSafely(false); }
            finally { googleOwnSave = false; }
        }

        // A cheap fingerprint of what a sync sends (no big string on every save), to tell a real edit from a window move.
        private long ScheduleSignature()
        {
            unchecked
            {
                long hash = appData.Schedules.Count;
                foreach (var s in appData.Schedules)
                {
                    hash = hash * 1000003 + s.Id.GetHashCode();
                    hash = hash * 1000003 + (s.GoogleEventId?.GetHashCode() ?? 0);
                    hash = hash * 1000003 + (s.Title?.GetHashCode() ?? 0);
                    hash = hash * 1000003 + (s.Period?.GetHashCode() ?? 0);
                    hash = hash * 1000003 + (s.EndPeriod?.GetHashCode() ?? 0);
                    hash = hash * 1000003 + (s.Time?.GetHashCode() ?? 0);
                    hash = hash * 1000003 + (s.IsCompleted ? 1 : 2);
                    hash = hash * 1000003 + (GoogleCalendarSync.ColorOf(s)?.GetHashCode() ?? 0); // the color goes to Google too
                }
                // 반복 일정 rules go up as repeating events.
                foreach (var r in appData.RepeatingSchedules ?? new List<ScheduleItem>())
                {
                    hash = hash * 1000003 + r.Id.GetHashCode();
                    hash = hash * 1000003 + GoogleCalendarSync.RuleHash(r).GetHashCode();
                    hash = hash * 1000003 + (GoogleCalendarSync.ColorOf(r)?.GetHashCode() ?? 0);
                    hash = hash * 1000003 + (r.RepeatSkips == null ? 0 : string.Join(",", r.RepeatSkips).GetHashCode());
                }
                return hash;
            }
        }

        // now: at once (else in a few seconds). After failed syncs nothing starts before the pause is over.
        private void RequestGoogleSync(bool now)
        {
            if (closingApp || !GoogleActive || googleSoonTimer == null) return;
            TimeSpan wait = GoogleSyncRetryPolicy.Deadline(googleRetryAt, GoogleSettings) - DateTime.UtcNow;
            if (now && wait <= TimeSpan.Zero) { RunGoogleSync(); return; }
            ScheduleGoogleSync(TimeSpan.FromSeconds(4));
            UpdateGoogleUi();
        }

        private void ScheduleGoogleSync(TimeSpan delay)
        {
            if (closingApp || !GoogleActive || googleSoonTimer == null) return;
            TimeSpan wait = GoogleSyncRetryPolicy.Deadline(googleRetryAt, GoogleSettings) - DateTime.UtcNow;
            googleSoonTimer.Stop();
            googleSoonTimer.Interval = GoogleSyncRetryPolicy.TimerInterval(wait > delay ? wait : delay);
            googleSoonTimer.Start();
        }

        private void RunGoogleSync() => _ = RunGoogleSyncAsync();

        // Never throws (it also runs unawaited). true: this sync ran and went through.
        private async Task<bool> RunGoogleSyncAsync()
        {
            if (closingApp || !GoogleActive) return false;
            if (GoogleSyncRetryPolicy.QuotaDeadline(GoogleSettings) > DateTime.UtcNow)
            { RequestGoogleSync(now: true); return false; }
            if (googleSyncing) { googleSyncAgain = true; return false; }
            googleSoonTimer?.Stop();
            googleSyncing = true;
            int generation = googleWorkGeneration;
            bool failed = false, more = false, ran = false;
            bool rateLimited = false, dailyLimit = false;
            TimeSpan? googleWait = null;
            try
            {
                UpdateGoogleUi(); // UI failures must also release googleSyncing in finally.
                if (GoogleCalendarOn)
                {
                    try
                    {
                        FollowCalendarAccount();
                        // What the list looks like with this sync's own changes (a new event's id, Google's answer): a save
                        // while it runs (a window move) is compared with that, so only a real edit starts another sync.
                        Action ownChanges = () => googleLastSignature = ScheduleSignature();
                        ownChanges();
                        GoogleSyncResult result = await googleCalendar.SyncAsync(GoogleSettings, appData.Schedules, ownChanges, appData.RepeatingSchedules);
                        if (closingApp || generation != googleWorkGeneration) return false;
                        googleLastError = null;
                        more = result.More;
                        // Saved and redrawn only when something changed (a sync every 5 minutes mostly finds nothing new).
                        if (result.DataChanged) SaveGoogleSyncResult();
                        if (result.ListChanged) RefreshScheduleList();
                    }
                    catch (Exception ex) when (!SystemMediaService.IsFatal(ex) && (closingApp || generation != googleWorkGeneration))
                    { throw new OperationCanceledException(); }
                    catch (GoogleSignInRequiredException) { throw; }
                    catch (GoogleRateLimitException ex)
                    { googleLastError = ex.Message; failed = rateLimited = true; dailyLimit = ex.IsDailyLimit; googleWait = ex.RetryAfter; }
                    catch (InvalidOperationException ex) { googleLastError = ex.Message; failed = true; } // offline etc.: tried again after a pause
                    finally { if (!closingApp && generation == googleWorkGeneration) googleLastSignature = ScheduleSignature(); }
                }
                if (GooglePetsOn) await SyncPetsWithDrive();
                ran = true;
            }
            catch (OperationCanceledException) { } // Disabled, signed out, or closing: no error or retry penalty.
            catch (Exception ex) when (!SystemMediaService.IsFatal(ex) && (closingApp || generation != googleWorkGeneration)) { }
            catch (GoogleRateLimitException ex)
            {
                failed = true;
                rateLimited = true;
                dailyLimit |= ex.IsDailyLimit;
                if (ex.RetryAfter.HasValue && (!googleWait.HasValue || ex.RetryAfter.Value > googleWait.Value)) googleWait = ex.RetryAfter;
            }
            catch (GoogleConnectionException) { failed = true; }
            catch (GoogleSignInRequiredException ex)
            {
                // The saved sign-in stopped working: back to signed out (switches keep their choice for the next sign-in).
                GoogleSettings.ProtectedRefreshToken = null;
                googleLastError = ex.Message;
                SaveDataSafely(false);
                UpdateGoogleTimers();
            }
            catch (Exception ex) when (!(ex is OutOfMemoryException))
            {
                // Anything unexpected (an odd answer from Google, a file in use, …): show it and try again later. This
                // runs as async void on the UI thread, so letting it escape would close the whole app.
                googleLastError = "구글 동기화 중 오류: " + ex.Message;
                failed = true;
            }
            finally
            {
                googleSyncing = false;
                if (!closingApp && generation != googleWorkGeneration)
                {
                    UpdateGoogleUi();
                    // A different channel may still be enabled, or the user enabled sync again while cancellation completed.
                    if (GoogleActive) RequestGoogleSync(now: false);
                }
                else if (!closingApp)
                {
                    NoteGoogleSyncResult(failed, googleWait, rateLimited, dailyLimit);
                    UpdateGoogleUi();
                    if (googleSyncAgain || more) { googleSyncAgain = false; RequestGoogleSync(now: false); } // more new schedules wait: next batch soon
                    else if (GoogleCalendarOn && ScheduleSignature() != googleLastSignature) RequestGoogleSync(now: false); // edited during the sync
                    else if (GooglePetsOn && CharacterCatalog.Version != googlePetsVersion) RequestGoogleSync(now: false); // a character changed meanwhile
                }
            }
            return ran && !failed && !closingApp && generation == googleWorkGeneration;
        }

        private static bool KnownAccount(string account) => !string.IsNullOrWhiteSpace(account) && account != "구글 계정";

        // The calendar the schedules mirror follows the signed-in account (checked by every calendar sync). Same account: as
        // before. Another account: the schedules already on the old account's calendar leave this PC (a backup is kept) and the
        // new calendar is read in; the ones never sent up, or edited since, stay and go up to the new account — said in 설정
        // and the tray. A first link sends this PC's schedules up the same way.
        private void FollowCalendarAccount()
        {
            var settings = GoogleSettings;
            if (!KnownAccount(settings.Account)) return; // an account that could not be read is never taken for another one
            string owner = settings.CalendarAccount ?? (KnownAccount(settings.LinkedAccount) ? settings.LinkedAccount : null);
            if (string.Equals(owner, settings.Account, StringComparison.OrdinalIgnoreCase))
            {
                if (settings.CalendarAccount == null) { settings.CalendarAccount = settings.Account; SaveGoogleSyncResult(); }
                return;
            }
            bool switching = KnownAccount(owner);
            int moving = switching ? TakeCalendarFromAccount() : PendingForGoogle();
            settings.CalendarAccount = settings.Account;
            SaveGoogleSyncResult();
            if (switching) RefreshScheduleList();
            if (moving == 0) return;
            googleCalendarNotice = (switching ? "구글에 아직 올라가지 않은 일정 " + moving + "개를 " : "이 PC의 일정 " + moving + "개를 ") +
                settings.Account + " 캘린더로 옮깁니다.";
            googleCalendarNoticeUntil = DateTime.UtcNow.AddMinutes(10);
            trayService.Notify("구글 캘린더", googleCalendarNotice);
        }

        // Another account's calendar takes over: what is already on the old one goes (it stays there); the rest is unlinked so
        // it goes up to the new one. Returns how many will go up.
        private int TakeCalendarFromAccount()
        {
            BackupBeforeAccountSwitch();
            // 반복 일정: a rule already on the old calendar goes with its dates (one edited and not sent yet stays as a single
            // schedule); any other rule goes up to the new calendar, its dates made fresh.
            var rules = appData.RepeatingSchedules;
            foreach (var rule in rules.Where(GoogleCalendarSync.RuleOnCalendar).ToList())
            {
                rules.Remove(rule);
                foreach (var date in appData.Schedules.Where(s => s.SeriesId == rule.Id).ToList())
                {
                    // Edited here (완료 too) and not sent yet, linked or not: kept as a single schedule, it goes up to the new calendar.
                    if (date.GoogleSyncedHash == null || GoogleCalendarSync.Changed(date)) { date.SeriesId = null; date.SeriesDate = null; }
                    else appData.Schedules.Remove(date);
                }
            }
            foreach (var rule in rules)
            {
                rule.GoogleEventId = null;
                rule.GoogleSyncedHash = null;
                rule.GoogleSyncedColor = null;
                rule.GoogleSyncedPeriod = null;
                rule.GoogleRefusedHash = null;
            }
            foreach (var date in appData.Schedules.Where(s => s.SeriesId.HasValue))
            {
                // One edited here (완료 too) and not sent yet keeps that edit: it links to the new calendar's date and goes up.
                if (date.GoogleSyncedHash != null && !GoogleCalendarSync.Changed(date)) RepeatRules.Fresh(date);
                else { date.GoogleEventId = null; date.GoogleSyncedHash = null; date.GoogleSyncedPeriod = null; date.GoogleEndMinutes = null; }
            }
            GoogleSettings.SyncedSeriesIds?.Clear();
            appData.Schedules.RemoveAll(GoogleCalendarSync.OnCalendar);
            foreach (var item in appData.Schedules)
            {
                if (item.SeriesId.HasValue) continue; // made fresh above: they link to the new calendar's dates of their rule
                item.GoogleEventId = null;
                item.GoogleSyncedHash = null;
                item.GoogleSyncedColor = null;
                item.GoogleSyncedPeriod = null;
                item.GoogleEndMinutes = null;
                item.GoogleRefusedHash = null;
            }
            var settings = GoogleSettings;
            settings.SyncedEventIds.Clear();
            settings.OwnedEventIds?.Clear();
            settings.HiddenEvents?.Clear();
            settings.OwnershipVersion = 1; // nothing linked by an older version is left to sort out
            settings.ReadStartedUtc = null; // the new calendar is read in full, its past year too
            return PendingForGoogle();
        }

        // What waits to go up to Google: schedules and 반복 일정 rules.
        private int PendingForGoogle() =>
            appData.Schedules.Count(s => GoogleCalendarSync.Pending(s, DateTime.Today)) +
            (appData.RepeatingSchedules ?? new List<ScheduleItem>()).Count(GoogleCalendarSync.PendingRule) +
            GoogleCalendarSync.UnsentSkips(GoogleSettings, appData.RepeatingSchedules, appData.Schedules);

        private void BackupBeforeAccountSwitch()
        {
            if (!(dataStore is DataManager store) || !System.IO.File.Exists(store.DataFilePath)) return;
            try
            {
                string name = "schedules.before-account-switch-" + DateTime.Now.ToString("yyyyMMdd-HHmmss", System.Globalization.CultureInfo.InvariantCulture) + ".bak";
                System.IO.File.Copy(store.DataFilePath, System.IO.Path.Combine(System.IO.Path.GetDirectoryName(store.DataFilePath), name), true);
            }
            catch (Exception ex) when (ex is System.IO.IOException || ex is UnauthorizedAccessException) { ErrorLog.Write("google-account-backup", ex); }
        }

        // Before the calendar link ends (로그아웃, the switch turned off): one last sync, so what was written here reaches Google.
        // Batches of new schedules go on while there are more, within about 45 seconds. Returns how many still wait to go up
        // (offline, quota, a failure): they stay here and go up with the next calendar link.
        private async Task<int> FinishGoogleCalendarAsync()
        {
            if (!GoogleCalendarOn) return 0;
            googleFinishing = true;
            UpdateGoogleUi();
            try
            {
                Task deadline = Task.Delay(TimeSpan.FromSeconds(45));
                for (int round = 0; round < 10 && !closingApp && !deadline.IsCompleted; round++)
                {
                    if (PendingForGoogle() == 0) break;
                    if (GoogleSyncRetryPolicy.QuotaDeadline(GoogleSettings) > DateTime.UtcNow) break;
                    while (googleSyncing && !deadline.IsCompleted) await Task.WhenAny(Task.Delay(200), deadline);
                    if (deadline.IsCompleted || !GoogleCalendarOn) break;
                    Task<bool> run = RunGoogleSyncAsync();
                    if (await Task.WhenAny(run, deadline) != run || !run.Result) break;
                }
            }
            finally
            {
                googleFinishing = false;
                if (!closingApp) UpdateGoogleUi();
            }
            return PendingForGoogle();
        }

        // A notice, not a dialog: shown in 설정 (under the account or the calendar switch) and in the tray.
        private void WarnNotSent(int left)
        {
            if (left <= 0 || closingApp) return;
            googleCalendarNotice = "구글 캘린더에 아직 올라가지 않은 일정 " + left + "개는 이 PC에 남아 있고, 다음에 연동하는 계정으로 올라갑니다.";
            googleCalendarNoticeUntil = DateTime.UtcNow.AddMinutes(10);
            trayService.Notify("구글 캘린더", googleCalendarNotice);
            UpdateGoogleUi();
        }

        private void NoteGoogleSyncResult(bool failed, TimeSpan? googleWait, bool rateLimited, bool dailyLimit)
        {
            if (!failed)
            {
                googleFailures = 0; googleRetryAt = DateTime.MinValue;
                if (GoogleSettings.RateLimitRetryAtUtc.HasValue || GoogleSettings.RateLimitFailures != 0)
                {
                    GoogleSettings.RateLimitRetryAtUtc = null;
                    GoogleSettings.RateLimitFailures = 0;
                    SaveGoogleSyncResult();
                }
                return;
            }
            googleFailures = GoogleSyncRetryPolicy.NextFailure(googleFailures);
            int attempt = googleFailures;
            if (rateLimited)
                attempt = GoogleSettings.RateLimitFailures = GoogleSyncRetryPolicy.NextFailure(GoogleSettings.RateLimitFailures);
            TimeSpan pause = GoogleSyncRetryPolicy.Backoff(attempt, rateLimited, dailyLimit, googleWait, googleTiming.NextDouble());
            googleRetryAt = GoogleSyncRetryPolicy.AddDelay(DateTime.UtcNow, pause);
            if (rateLimited)
            {
                GoogleSettings.RateLimitRetryAtUtc = googleRetryAt;
                SaveGoogleSyncResult();
            }
            RequestGoogleSync(now: false);
        }

        // 캐릭터도 구글 드라이브에 보관: its problems show on their own line and never stop the calendar.
        private async Task SyncPetsWithDrive()
        {
            int generation = googleWorkGeneration;
            int seen = CharacterCatalog.Version;
            try
            {
                GooglePetSyncResult result = await googleCalendar.SyncPetsAsync(GoogleSettings);
                if (closingApp || generation != googleWorkGeneration) return;
                // The characters this sync brought are not a change to send back; one imported or deleted by the user
                // meanwhile is (then the version differs and another sync follows).
                seen += result.Downloaded;
                googlePetStatus = PetSyncStatus(result);
                if (result.Changed) SaveGoogleSyncResult();
            }
            catch (Exception ex) when (!SystemMediaService.IsFatal(ex) && (closingApp || generation != googleWorkGeneration))
            { throw new OperationCanceledException(); }
            catch (GoogleSignInRequiredException) { throw; }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) when (ex is GoogleRateLimitException || ex is GoogleConnectionException)
            {
                googlePetStatus = ex.Message;
                throw; // RunGoogleSync applies the shared retry delay, including Drive's Retry-After.
            }
            catch (Exception ex) when (!(ex is OutOfMemoryException)) { googlePetStatus = ex.Message; } // shown on its own line; retried next sync
            finally { if (!closingApp && generation == googleWorkGeneration) googlePetsVersion = seen; }
        }

        private static string PetSyncStatus(GooglePetSyncResult result)
        {
            string arrived = result.Downloaded > 0 ? "구글 드라이브에서 캐릭터 " + result.Downloaded + "개를 받았습니다." : null;
            string failed = result.Failed > 0 ? "캐릭터 " + result.Failed + "개를 드라이브와 주고받지 못했습니다: " + result.FirstError : null;
            string status = arrived != null && failed != null ? arrived + " " + failed : arrived ?? failed;
            // The same-name rule leaves a pet without a Drive copy: said, so that is never a surprise.
            return string.IsNullOrEmpty(result.Note) ? status : status == null ? result.Note : status + " " + result.Note;
        }

        private void UpdateGoogleUi()
        {
            if (GoogleCalendarSwitch == null || appData == null) return;
            var settings = GoogleSettings;
            string account = settings.Account ?? "구글 계정";
            if (googleCalendarNotice != null && DateTime.UtcNow > googleCalendarNoticeUntil) googleCalendarNotice = null;

            // 구글 로그인 / 로그인 취소 / 로그아웃
            if (googleSignIn != null)
            {
                GoogleAccountText.Text = "브라우저에서 구글 로그인을 마쳐 주세요.";
                GoogleSignInButton.Content = "로그인 취소";
            }
            else if (GoogleConnected)
            {
                GoogleAccountText.Text = account + " 로그인됨";
                GoogleSignInButton.Content = "로그아웃";
            }
            else
            {
                GoogleAccountText.Text = googleLastError ?? googleCalendarNotice ?? "로그인 후 사용할 연동을 선택하세요.";
                GoogleSignInButton.Content = "Google 계정으로 로그인";
            }
            // Unified settings detach this card until the connections page is opened. Resolve from the permanent
            // resource owner, not the card's temporary visual parent; losing a button style must not stop syncing.
            string signInStyle = !GoogleConnected && googleSignIn == null ? "GoogleSignInButtonStyle" : "AuxUtilityButton";
            if (InlineSettingsPanel.TryFindResource(signInStyle) is Style style) GoogleSignInButton.Style = style;

            // The switches: OFF and locked until signed in.
            GoogleCalendarSwitch.IsEnabled = GooglePetsSwitch.IsEnabled = GoogleConnected && !googleFinishing;
            GoogleSignInButton.IsEnabled = !googleFinishing;
            GoogleCalendarSwitch.IsChecked = GoogleCalendarOn && !googleCalendarTurningOff;
            GooglePetsSwitch.IsChecked = GooglePetsOn;

            GoogleSyncNowButton.Visibility = GoogleActive ? Visibility.Visible : Visibility.Collapsed;
            DateTime quotaDeadline = GoogleSyncRetryPolicy.QuotaDeadline(settings);
            bool quotaWaiting = quotaDeadline > DateTime.UtcNow;
            string quotaMessage = quotaWaiting ? "구글 요청 한도로 동기화를 기다립니다. " +
                quotaDeadline.ToLocalTime().ToString("M/d HH:mm") + " 이후 자동으로 다시 시도합니다. 일정 편집은 계속할 수 있습니다." : null;
            GoogleSyncNowButton.IsEnabled = !googleSyncing && !quotaWaiting && !googleFinishing;
            string syncingText = googleFinishing ? "연동을 끊기 전에 마지막으로 동기화하는 중…" : "동기화 중…";
            GoogleSyncNowButton.Content = quotaWaiting ? "재시도 대기" : "지금 동기화";
            GoogleSyncNowButton.ToolTip = quotaMessage;
            System.Windows.Controls.ToolTipService.SetShowOnDisabled(GoogleSyncNowButton, true);
            int refused = appData.Schedules.Count(GoogleCalendarSync.IsRefused); // sent again once edited here
            GoogleCalendarStatus.Text = !GoogleConnected ? "구글 로그인 후 켤 수 있습니다."
                : !settings.Enabled ? googleCalendarNotice ?? "꺼짐"
                : googleSyncing || googleFinishing ? (googleCalendarNotice != null ? googleCalendarNotice + " " + syncingText : syncingText)
                : quotaWaiting ? quotaMessage
                : googleLastError ?? googleCalendarNotice ?? ("연동됨" + (settings.LastSync.HasValue ? " · 마지막 동기화 " + settings.LastSync.Value.ToString("M/d HH:mm") : "") +
                    (refused > 0 ? " · 구글이 받지 않은 일정 " + refused + "개 (고치면 다시 보냅니다)" : ""));
            GooglePetsStatus.Text = !GoogleConnected ? "구글 로그인 후 켤 수 있습니다."
                : !settings.PetsEnabled ? "꺼짐"
                : quotaWaiting ? quotaMessage
                : googlePetStatus ?? "드라이브의 'ScheduleWidget 캐릭터' 폴더에 보관합니다. 같은 이름의 캐릭터가 이미 있으면 받지 않습니다.";
        }

        private async void GoogleSignIn_Click(object sender, RoutedEventArgs e)
        {
            var settings = GoogleSettings;
            if (settings == null) return;
            if (googleSignIn != null) { googleSignIn.Cancel(); CancelGoogleWork(); return; } // 로그인 취소
            if (GoogleConnected) { await SignOutOfGoogle(); return; }    // 로그아웃
            if (GoogleCalendarService.LoadClient() == null && !PickGoogleClientFile()) { UpdateGoogleUi(); return; }

            CancelGoogleWork();
            var signIn = new CancellationTokenSource();
            googleSignIn = signIn;
            googleLastError = null;
            UpdateGoogleUi();
            try
            {
                await googleCalendar.SignInAsync(settings, signIn.Token);
                signIn.Token.ThrowIfCancellationRequested();
                if (closingApp) return;
                // Another Google account: the characters' Drive state starts afresh now; the schedules follow the new account's
                // calendar at its first calendar sync (FollowCalendarAccount). An account that could not be read (or the "구글
                // 계정" placeholder an older version saved then) is never taken for another one.
                if (settings.CalendarAccount == null && KnownAccount(settings.LinkedAccount)) settings.CalendarAccount = settings.LinkedAccount;
                if (KnownAccount(settings.LinkedAccount) && KnownAccount(settings.Account) &&
                    !string.Equals(settings.LinkedAccount, settings.Account, StringComparison.OrdinalIgnoreCase))
                    UnlinkPets();
                if (KnownAccount(settings.Account)) settings.LinkedAccount = settings.Account;
                googleSignIn = null;
                googleFailures = 0;
                googleRetryAt = DateTime.MinValue;
                SaveGooglePreferences();
                UpdateGoogleTimers();
                if (GoogleActive) RunGoogleSync(); // switches left ON from before sign-out resume at once
            }
            catch (Exception ex) when (!(ex is OutOfMemoryException)) // async void: nothing may escape (socket / browser / file errors …)
            {
                bool cancelled = signIn.IsCancellationRequested || ex is OperationCanceledException || closingApp;
                if (!cancelled && IsLoaded)
                    AppDialog.Show(Window.GetWindow(GoogleSignInButton) ?? this, "구글 로그인에 실패했습니다.\n" + ex.Message,
                        "구글 연동", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
            finally
            {
                if (ReferenceEquals(googleSignIn, signIn)) googleSignIn = null;
                signIn.Dispose();
                if (!closingApp) UpdateGoogleUi();
            }
        }

        // No Google OAuth client in this app yet: Google requires one per app (made once in Google Cloud Console).
        // 예 → pick the downloaded JSON (kept for this PC, then sign-in goes on); 아니요 → open the console to make one.
        private bool PickGoogleClientFile()
        {
            Window owner = Window.GetWindow(GoogleSignInButton) ?? this;
            var answer = AppDialog.Show(owner,
                "구글은 로그인 창을 여는 앱마다 'OAuth 클라이언트' 등록을 요구하는데, 이 앱에는 아직 없습니다.\n" +
                "Google Cloud Console에서 한 번만 만들면(데스크톱 앱, 무료) 그 뒤로는 로그인 버튼만 누르면 됩니다.\n\n" +
                "예: 받아 둔 클라이언트 JSON 파일 선택 후 바로 로그인\n아니요: 만드는 페이지 열기 (방법은 README '구글 캘린더 연동 준비')",
                "구글 로그인", MessageBoxButton.YesNoCancel, MessageBoxImage.Information);
            if (answer == MessageBoxResult.No)
            {
                try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("https://console.cloud.google.com/auth/clients") { UseShellExecute = true }); }
                catch (Exception ex) when (ex is System.ComponentModel.Win32Exception || ex is InvalidOperationException) { }
                return false;
            }
            if (answer != MessageBoxResult.Yes) return false;
            var dialog = new Microsoft.Win32.OpenFileDialog { Title = "구글 OAuth 클라이언트 파일 선택", Filter = "구글 클라이언트 파일 (*.json)|*.json" };
            if (dialog.ShowDialog(owner) != true) return false;
            try
            {
                if (GoogleCalendarService.SaveClient(dialog.FileName)) return true;
                AppDialog.Show(owner, "구글 OAuth 클라이언트 파일이 아닙니다. Cloud Console에서 '데스크톱 앱' 클라이언트의 JSON을 받아 주세요.",
                    "구글 로그인", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
            catch (Exception ex) when (ex is System.IO.IOException || ex is UnauthorizedAccessException)
            {
                AppDialog.Show(owner, "파일을 저장하지 못했습니다.\n" + ex.Message, "구글 로그인", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
            return false;
        }

        private async Task SignOutOfGoogle()
        {
            var answer = AppDialog.Show(Window.GetWindow(GoogleSignInButton) ?? this,
                "구글에서 로그아웃할까요?\n앱·구글 캘린더·드라이브의 일정과 캐릭터는 그대로 남습니다.", "구글 연동",
                MessageBoxButton.OKCancel, MessageBoxImage.Question);
            if (answer != MessageBoxResult.OK || googleFinishing) return;
            int left = await FinishGoogleCalendarAsync();
            if (closingApp || !GoogleConnected) return;
            await CompleteGoogleSignOutAsync();
            WarnNotSent(left);
        }

        private async void GoogleCalendarSwitch_Click(object sender, RoutedEventArgs e)
        {
            if (GoogleSettings == null) return;
            if (!GoogleConnected || googleFinishing) { UpdateGoogleUi(); return; }
            bool on = GoogleCalendarSwitch.IsChecked == true;
            int left = 0;
            if (!on && GoogleSettings.Enabled)
            {
                googleCalendarTurningOff = true;
                try { left = await FinishGoogleCalendarAsync(); }
                finally { googleCalendarTurningOff = false; }
                if (closingApp) return;
                // Turned off even when the last sync found the sign-in gone (then nothing is left to cancel).
            }
            GoogleSettings.Enabled = on;
            if (!GoogleSettings.Enabled) CancelGoogleWork();
            googleLastError = null;
            googleRetryAt = DateTime.MinValue; // turned on: try at once
            SaveGooglePreferences();
            UpdateGoogleTimers();
            if (GoogleSettings.Enabled) RequestGoogleSync(now: true);
            UpdateGoogleUi();
            WarnNotSent(left);
        }

        private void GooglePetsSwitch_Click(object sender, RoutedEventArgs e)
        {
            if (GoogleSettings == null) return;
            if (!GoogleConnected) { UpdateGoogleUi(); return; }
            GoogleSettings.PetsEnabled = GooglePetsSwitch.IsChecked == true;
            if (!GoogleSettings.PetsEnabled) CancelGoogleWork();
            googlePetStatus = null;
            googleRetryAt = DateTime.MinValue;
            SaveGooglePreferences();
            UpdateGoogleTimers();
            if (GoogleSettings.PetsEnabled) RequestGoogleSync(now: true);
            UpdateGoogleUi();
        }

        // Manual sync can retry a connection failure immediately, but cannot bypass a quota deadline.
        private void GoogleSyncNow_Click(object sender, RoutedEventArgs e)
        {
            googleRetryAt = DateTime.MinValue;
            RequestGoogleSync(now: true);
        }

        // Another account signed in: its Drive folder starts afresh (the schedules follow at the next calendar sync).
        private void UnlinkPets()
        {
            GoogleSettings.SyncedPetIds.Clear();
            GoogleSettings.FailedPetFiles?.Clear();
            GoogleSettings.PetDeletionsSorted = true; // no synced characters left to sort out either
        }
    }
}
