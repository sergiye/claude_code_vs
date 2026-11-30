using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using ClaudeCodeVs.Protocol;

namespace ClaudeCodeVs.Ui;

/// <summary>
/// Process-wide, UI-agnostic snapshot of the bridge for the dockable panel: endpoint, connection
/// state, edit stats, the set of pending diffs, a bounded curated log buffer, and a launch hook.
/// BridgeHost feeds it; the tool-window control reads it and subscribes to the events. Static because
/// the tool window is created lazily by VS, separate from BridgeHost.
/// </summary>
internal static class BridgeStatus
{
    /// <summary>One curated log line plus its level (so the panel can filter/colour it).</summary>
    public readonly struct LogEntry
    {
        public LogEntry(LogLevel level, string text) { Level = level; Text = text; Time = DateTime.Now; }
        public LogLevel Level { get; }
        public string Text { get; }
        public DateTime Time { get; }
    }

    private const int MaxLines = 500;
    private static readonly object Gate = new();
    private static readonly List<LogEntry> Lines = new();
    private static readonly Dictionary<string, string> PendingDiffs = new(); // diff id -> file path

    public static int? Port { get; private set; }
    public static string? Workspace { get; private set; }
    public static bool Connected { get; private set; }

    /// <summary>When the CLI most recently connected (for an uptime readout); null while disconnected.</summary>
    public static DateTime? ConnectedSince { get; private set; }

    /// <summary>
    /// True when the CLI's IDE WebSocket connected but our PULL MCP servers (vs-debug / vs-semantic /
    /// tests) never handshook within the grace window - i.e. those tools didn't load for this session
    /// (usually: Claude was launched outside the workspace folder, or the project MCP servers weren't
    /// approved). BridgeHost's connect/MCP-activity watcher sets it; the panel renders an amber banner
    /// with the remedy. Cleared the moment any /mcp activity arrives (a late approval) or the CLI drops.
    /// </summary>
    public static bool ToolsWarning { get; private set; }

    /// <summary>Debugger attribution across ALL sessions: the vs-debug MCP shim does not say which session
    /// called, so unlike the edit decisions and token counts these cannot be split per session.</summary>
    public static int DebugInspects { get; private set; } // vs_debug_state / evaluate / expand / threads / …
    public static int DebugDrives { get; private set; }   // continue / step / breakpoints / start-stop / …

    /// <summary>Token counts + estimated cost; used for both the latest call and the cumulative session.</summary>
    public readonly struct Usage
    {
        public Usage(long input, long output, long cacheRead, double costUsd)
        { Input = input; Output = output; CacheRead = cacheRead; CostUsd = costUsd; }
        public long Input { get; }
        public long Output { get; }
        public long CacheRead { get; }
        public double CostUsd { get; }
    }

    /// <summary>One session's statistics for the stats card: edit decisions and transcript usage.</summary>
    public sealed class SessionStats
    {
        public int EditsAccepted { get; internal set; }
        public int EditsRejected { get; internal set; }
        // Usage parsed from the CLI transcript on each edit/turn. Cost is an estimate.
        public bool HasUsage { get; internal set; }
        public Usage Session { get; internal set; } // cumulative across the whole conversation transcript
        public Usage Latest { get; internal set; }  // the most recent assistant API call
        public int Turns { get; internal set; }
        public string? Model { get; internal set; }
    }

    public static void SetUsage(string? sessionId, Usage session, Usage latest, int turns, string? model)
    {
        lock (Gate)
        {
            var s = GetSession(sessionId ?? "", touch: false);
            s.Stats.Session = session; s.Stats.Latest = latest; s.Stats.Turns = turns; s.Stats.Model = model;
            s.Stats.HasUsage = true;
        }
        Changed?.Invoke();
    }

    /// <summary>A copy of one session's statistics (all zero for a session never seen).</summary>
    public static SessionStats StatsFor(string? sessionId)
    {
        lock (Gate)
        {
            if (!SessionStates.TryGetValue(sessionId ?? "", out var s)) return new SessionStats();
            var x = s.Stats;
            return new SessionStats
            {
                EditsAccepted = x.EditsAccepted, EditsRejected = x.EditsRejected, HasUsage = x.HasUsage,
                Session = x.Session, Latest = x.Latest, Turns = x.Turns, Model = x.Model,
            };
        }
    }

    /// <summary>
    /// Run-wild: when true, the permission gate auto-allows edits without opening the diff. In-memory
    /// only (resets each VS session) so it's never silently left on.
    /// </summary>
    public static bool AutoAcceptEdits { get; private set; }

    public static void SetAutoAcceptEdits(bool value)
    {
        if (AutoAcceptEdits == value) return;
        AutoAcceptEdits = value;
        Changed?.Invoke();

        // Checked MID-SESSION: the bridge side now auto-allows edits, but a running CLI session's own
        // mode cannot be changed from out here - so hand the user the lever instead of leaving the
        // mismatch silent. (Checked before Launch, the session starts in acceptEdits and none of this
        // applies; a permissive session locks the checkbox, so value=true implies mode is default.)
        if (value && Connected && !CliEditsPreApproved)
        {
            Notifier.Tip(Strings.TipRunWildOn);
        }
    }

    /// <summary>
    /// Allow Claude to DRIVE the debugger (Phase 3): continue/step, run-to-line, and set/remove
    /// breakpoints via the vs_continue/vs_step_*/vs_*_breakpoint tools. In-memory only (resets each VS
    /// session) so model-controlled execution is never silently left on - same safety model as
    /// <see cref="AutoAcceptEdits"/>. READS (vs_debug_state, vs_evaluate, …) are NOT gated; only
    /// execution control and breakpoint mutation are.
    /// </summary>
    public static bool AllowDebuggerDrive { get; private set; }

    public static void SetAllowDebuggerDrive(bool value)
    {
        if (AllowDebuggerDrive == value) return;
        AllowDebuggerDrive = value;
        Changed?.Invoke();
    }

    /// <summary>
    /// Allow Claude to CAPTURE pixels via the vs_capture_* tools: the debugged app's window, a window
    /// addressed by title (e.g. the browser showing your site), or the screen. ALL of it is gated - not
    /// just full-screen - because a title-addressed or screen capture can sweep up anything visible on
    /// the desktop. In-memory only (resets each VS session), same safety model as
    /// <see cref="AllowDebuggerDrive"/>. Every capture is feed-logged and staged as a visible attachment
    /// chip, so there is always an audit trail of exactly what Claude saw.
    /// </summary>
    public static bool AllowScreenCapture { get; private set; }

    public static void SetAllowScreenCapture(bool value)
    {
        if (AllowScreenCapture == value) return;
        AllowScreenCapture = value;
        Changed?.Invoke();
    }

    /// <summary>
    /// A Claude session's hooks are reaching the bridge while the IDE WebSocket has NEVER connected
    /// this VS session - the fingerprint of `claude` launched outside the extension (workspace hooks
    /// loaded, IDE channel never dialed). Drives the panel's "run /ide" banner; cleared on connect.
    /// </summary>
    public static bool HooksOnlyWarning { get; private set; }

    public static void SetHooksOnlyWarning(bool value)
    {
        if (HooksOnlyWarning == value) return;
        HooksOnlyWarning = value;
        Changed?.Invoke();
    }

    /// <summary>
    /// The CLI session's own permission mode, as observed on the most recent edit-permission request
    /// (see <see cref="IsPreApprovingMode"/> for the vocabulary; null = unknown / no session yet).
    /// Drives the run-wild checkbox's reflected state: while the CLI pre-approves edits, the checkbox
    /// shows checked and DISABLED - we cannot re-gate what the user already approved at the CLI level,
    /// so the UI must not pretend otherwise. Cleared on disconnect.
    /// </summary>
    public static string? CliPermissionMode { get; private set; }

    /// <summary>
    /// Does this CLI permission mode pre-approve file edits? The CLI's vocabulary GREW after our first
    /// pass at issue #17 - shift+tab's "auto mode" reports <c>auto</c>, and <c>dontAsk</c> joined it -
    /// so matching only acceptEdits/bypassPermissions silently re-gated sessions the user had already
    /// waved through (issue #38, live on CLI 2.1.229).
    ///
    /// Deliberately an ALLOW-LIST, not "anything that isn't default": an unrecognized mode gates (the
    /// user can still accept in the diff, so the safe failure is the visible one) and logs a warning,
    /// so the next vocabulary change surfaces as a report instead of a silent auto-allow.
    /// Current values: default (shown as "Manual" in the CLI UI) and plan gate; acceptEdits, auto,
    /// dontAsk and bypassPermissions pre-approve.
    /// </summary>
    public static bool IsPreApprovingMode(string? mode) =>
        mode is "acceptEdits" or "auto" or "dontAsk" or "bypassPermissions";

    /// <summary>True when a mode is one we recognize at all (unknown ones are logged once by the gate).</summary>
    public static bool IsKnownMode(string? mode) =>
        string.IsNullOrEmpty(mode) || mode is "default" or "plan" || IsPreApprovingMode(mode);

    /// <summary>True while the CLI session itself pre-approves edits.</summary>
    public static bool CliEditsPreApproved => IsPreApprovingMode(CliPermissionMode);

    public static void SetCliPermissionMode(string? mode)
    {
        if (CliPermissionMode == mode) return;
        CliPermissionMode = mode;
        Changed?.Invoke();
    }

    /// <summary>
    /// In-IDE notifications ("Claude finished responding" / "Claude needs your input"): the main-window
    /// InfoBar + taskbar flash the <see cref="Notifier"/> raises from the Stop and Notification hooks.
    /// Default ON - it's a convenience, not a safety gate - so unlike the safety toggles it is remembered
    /// across VS restarts (<see cref="PanelSettings"/>; loaded by <see cref="LoadPersistedSettings"/>).
    /// </summary>
    public static bool NotifyEnabled { get; private set; } = true;

    public static void SetNotifyEnabled(bool value)
    {
        Microsoft.VisualStudio.Shell.ThreadHelper.ThrowIfNotOnUIThread(); // the panel checkbox; the settings store wants the UI thread
        if (NotifyEnabled == value) return;
        NotifyEnabled = value;
        PanelSettings.SetBool(PanelSettings.NotifyKey, value);
        Changed?.Invoke();
    }

    /// <summary>Activity feed: soft-wrap long lines (context-menu toggle). Off by default, remembered.</summary>
    public static bool FeedWrap { get; private set; }

    public static void SetFeedWrap(bool value)
    {
        Microsoft.VisualStudio.Shell.ThreadHelper.ThrowIfNotOnUIThread();
        if (FeedWrap == value) return;
        FeedWrap = value;
        PanelSettings.SetBool(PanelSettings.FeedWrapKey, value);
    }

    /// <summary>
    /// Install our statusLine (the source of the panel's usage row). On by default, remembered. Off means
    /// no PowerShell per status-line refresh and the user's own status line back in place.
    /// </summary>
    public static bool UsageStatusLine { get; private set; } = true;

    public static void SetUsageStatusLine(bool value)
    {
        Microsoft.VisualStudio.Shell.ThreadHelper.ThrowIfNotOnUIThread();
        if (UsageStatusLine == value) return;
        UsageStatusLine = value;
        PanelSettings.SetBool(PanelSettings.UsageStatusLineKey, value);
        if (!value) // stale the moment nothing refreshes them
        {
            Limits = null;
            lock (Gate) { ModelsBySession.Clear(); _lastReportedModel = null; }
        }
        Changed?.Invoke();
    }

    /// <summary>Activity feed: prefix each line with its time. Off by default, remembered.</summary>
    public static bool FeedTimestamps { get; private set; }

    public static void SetFeedTimestamps(bool value)
    {
        Microsoft.VisualStudio.Shell.ThreadHelper.ThrowIfNotOnUIThread();
        FeedTimestamps = value;
        PanelSettings.SetBool(PanelSettings.FeedTimestampsKey, value);
    }

    /// <summary>Activity feed: show only warnings and errors. Off by default, remembered.</summary>
    public static bool FeedWarningsOnly { get; private set; }

    public static void SetFeedWarningsOnly(bool value)
    {
        Microsoft.VisualStudio.Shell.ThreadHelper.ThrowIfNotOnUIThread();
        FeedWarningsOnly = value;
        PanelSettings.SetBool(PanelSettings.FeedWarningsOnlyKey, value);
    }

    /// <summary>Restore the remembered preferences. Called once at package init, on the UI thread.</summary>
    public static void LoadPersistedSettings()
    {
        Microsoft.VisualStudio.Shell.ThreadHelper.ThrowIfNotOnUIThread();
        FeedTimestamps = PanelSettings.GetBool(PanelSettings.FeedTimestampsKey, fallback: false);
        UsageStatusLine = PanelSettings.GetBool(PanelSettings.UsageStatusLineKey, fallback: true);
        FeedWarningsOnly = PanelSettings.GetBool(PanelSettings.FeedWarningsOnlyKey, fallback: false);
        FeedWrap = PanelSettings.GetBool(PanelSettings.FeedWrapKey, fallback: false);
        NotifyEnabled = PanelSettings.GetBool(PanelSettings.NotifyKey, fallback: true);
    }

    /// <summary>Set by BridgeHost so the panel's Launch button can start the CLI.</summary>
    public static Func<Task>? LaunchAction { get; set; }

    /// <summary>Set by BridgeHost: start the CLI in a standalone external console (skips the docked native
    /// terminal - for users who want claude in its own window, or one that survives closing VS).</summary>
    public static Func<Task>? LaunchExternalAction { get; set; }

    /// <summary>Set by BridgeHost so the "hooks & tools didn't load" banner can start a correctly-pinned
    /// session even though one is already connected - bypasses LaunchAction's already-connected guard.</summary>
    public static Func<Task>? RelaunchAction { get; set; }

    /// <summary>Set by BridgeHost: start the CLI with extra arguments (the Sessions card's
    /// <c>--resume &lt;id&gt;</c> / <c>--continue</c>); always opens a new terminal, even beside a live session.</summary>
    public static Func<string, Task>? LaunchSessionAction { get; set; }

    /// <summary>The latest subscription usage reported by an owned session's status line, or null.</summary>
    public static UsageLimits? Limits { get; private set; }

    public static void SetLimits(UsageLimits limits)
    {
        Limits = limits;
        Changed?.Invoke();
    }

    // The status line of EVERY running session reports its model, so the header can't just show the last
    // report: it shows the model of the session whose chat window was activated last, else the last report.
    private static readonly Dictionary<string, SessionModel> ModelsBySession = new(StringComparer.OrdinalIgnoreCase);
    private static SessionModel? _lastReportedModel;

    /// <summary>The session whose terminal window was activated most recently, or null when unknown.</summary>
    public static string? ChatSessionId { get; private set; }

    /// <summary>The model/effort for the header: the chat session's, else the last one any session reported.</summary>
    public static SessionModel? CurrentModel
    {
        get
        {
            lock (Gate)
                return ChatSessionId != null && ModelsBySession.TryGetValue(ChatSessionId, out var m) ? m : _lastReportedModel;
        }
    }

    public static void SetModel(string? sessionId, SessionModel model)
    {
        lock (Gate)
        {
            var before = CurrentModel;
            ModelsBySession[sessionId ?? ""] = model;
            _lastReportedModel = model;
            if (before != null && before.Equals(CurrentModel)) return; // the status line repeats it on every refresh
        }
        Changed?.Invoke();
    }

    /// <summary>The user switched to <paramref name="sessionId"/>'s terminal window.</summary>
    public static void SetChatSession(string sessionId)
    {
        lock (Gate)
        {
            if (ChatSessionId == sessionId) return;
            ChatSessionId = sessionId;
            GetSession(sessionId); // it becomes the most recent session, so "follow" shows it too
        }
        Changed?.Invoke();
    }

    /// <summary>Raised when the saved-session list may have changed (a turn ended: the transcript grew, a
    /// title may have been generated, a new session may exist). The Sessions tab re-lists on it.</summary>
    public static event Action? SessionsChanged;

    public static void RaiseSessionsChanged() => SessionsChanged?.Invoke();

    /// <summary>Set by BridgeHost: "Switch to session" - focus the window already hosting that session id,
    /// or resume it in a new terminal when it isn't open.</summary>
    public static Func<string, Task>? SwitchSessionAction { get; set; }

    /// <summary>Set by BridgeHost so the panel can bring the verbose Output pane forward (UI thread).</summary>
    public static Action? ShowOutputAction { get; set; }

    /// <summary>Set by BridgeHost: focus the claude session's input (docked tab or external console)
    /// so Enter sends what a context action just pushed into the composer. Best-effort.</summary>
    public static Func<Task>? FocusClaudeAction { get; set; }

    /// <summary>Fired when status/stats/pending change.</summary>
    public static event Action? Changed;

    /// <summary>Fired for each new log line (level + time ride along so the panel can filter and stamp).</summary>
    public static event Action<LogEntry>? Logged;

    public static IReadOnlyList<LogEntry> LogSnapshot()
    {
        lock (Gate) return Lines.ToArray();
    }

    public static IReadOnlyList<string> PendingSnapshot()
    {
        lock (Gate) return new List<string>(PendingDiffs.Values);
    }

    public static void SetEndpoint(int port, string? workspace)
    {
        Port = port;
        Workspace = workspace;
        Changed?.Invoke();
    }

    public static void SetWorkspace(string? workspace)
    {
        Workspace = workspace;
        Changed?.Invoke();
    }

    public static void SetConnected(bool connected)
    {
        Connected = connected;
        ConnectedSince = connected ? DateTime.Now : null;
        Changed?.Invoke();
    }

    /// <summary>Set by BridgeHost's MCP-load watcher; see <see cref="ToolsWarning"/>. No-ops when unchanged.</summary>
    public static void SetToolsWarning(bool value)
    {
        if (ToolsWarning == value) return;
        ToolsWarning = value;
        Changed?.Invoke();
    }

    /// <summary>Record an edit decision for the stats strip.</summary>
    public static void RecordDecision(bool accepted, string? sessionId = null)
    {
        lock (Gate)
        {
            var s = GetSession(sessionId ?? "");
            if (accepted) s.Stats.EditsAccepted++; else s.Stats.EditsRejected++;
        }
        Changed?.Invoke();
    }

    /// <summary>Record a debugger READ (vs_debug_state, vs_evaluate, vs_expand, vs_threads, …) for the stats strip.</summary>
    public static void RecordDebugInspect() { DebugInspects++; Changed?.Invoke(); }

    /// <summary>Record a debugger DRIVE (continue/step/run-to/breakpoints/start-stop/freeze/set-next) for the stats strip.</summary>
    public static void RecordDebugDrive() { DebugDrives++; Changed?.Invoke(); }

    // ---------------- Edits this turn (issue #44) ----------------

    // Turns and stats are tracked PER SESSION: several CLIs can be connected to one bridge, and a single
    // shared list let one session's prompt end another's turn and mixed their edits. Keyed by session id
    // (the transcript's file name); "" collects whatever arrived from a hook that sent no transcript path.

    private const int MaxTurnEdits = 1000;
    private const int MaxTurnHistory = 10;
    private const int MaxSessions = 8;
    private static readonly Dictionary<string, SessionState> SessionStates = new(StringComparer.OrdinalIgnoreCase);
    private static long _activitySequence;

    /// <summary>One earlier turn's edits, for the EDITS tab's turn picker.</summary>
    public sealed class EditTurn
    {
        public EditTurn(DateTime started, string? prompt, Edits.EditEntry[] rows) { Started = started; Prompt = prompt; Rows = rows; }
        public DateTime Started { get; }
        public string? Prompt { get; }
        public Edits.EditEntry[] Rows { get; }
    }

    private sealed class SessionState
    {
        public readonly SessionStats Stats = new();
        public readonly List<Edits.EditEntry> Current = new();
        public readonly List<EditTurn> History = new(); // newest first
        public bool Stale; // a new turn began; the list still shows the last one until it edits
        public DateTime TurnStarted = DateTime.Now;
        public string? TurnPrompt;
        public DateTime? NextTurnStarted; // from the prompt hook, applied by the new turn's first edit
        public string? NextTurnPrompt;
        public long LastActivity;
        public bool HasEdits => Current.Count > 0 || History.Count > 0;
        public bool HasData => HasEdits || Stats.HasUsage || Stats.EditsAccepted + Stats.EditsRejected > 0;
    }

    /// <summary>
    /// Sessions seen by this bridge (a prompt, an edit or a finished turn), the most recently active first.
    /// The panel's session picker lists these.
    /// </summary>
    public static IReadOnlyList<string> SessionIds
    {
        get
        {
            lock (Gate)
                return SessionStates.OrderByDescending(kv => kv.Value.LastActivity).Select(kv => kv.Key).ToArray();
        }
    }

    /// <summary>A prompt, edit or turn end of <paramref name="sessionId"/>: it becomes the most recent session.</summary>
    public static void TouchSession(string? sessionId)
    {
        lock (Gate) GetSession(sessionId ?? "");
        Changed?.Invoke();
    }

    /// <summary>The last few finished turns of a session that made edits, newest first.</summary>
    public static IReadOnlyList<EditTurn> EditHistoryFor(string sessionId)
    {
        lock (Gate) return SessionStates.TryGetValue(sessionId, out var s) ? s.History.ToArray() : Array.Empty<EditTurn>();
    }

    /// <summary>Jump targets for the changes a session made in its current turn, newest last.</summary>
    public static IReadOnlyList<Edits.EditEntry> TurnEditsFor(string sessionId)
    {
        lock (Gate) return SessionStates.TryGetValue(sessionId, out var s) ? s.Current.ToArray() : Array.Empty<Edits.EditEntry>();
    }

    /// <summary>Caller holds <see cref="Gate"/>. <paramref name="touch"/> makes it the most recent session.</summary>
    private static SessionState GetSession(string sessionId, bool touch = true)
    {
        if (!SessionStates.TryGetValue(sessionId, out var session))
        {
            session = new SessionState();
            SessionStates[sessionId] = session;
            touch = true;
        }
        if (touch) session.LastActivity = ++_activitySequence;
        if (SessionStates.Count > MaxSessions)
        {
            // Sessions with nothing to show go first, then the least recently active.
            var evict = SessionStates.Where(kv => kv.Value != session)
                .OrderBy(kv => kv.Value.HasData).ThenBy(kv => kv.Value.LastActivity).First().Key;
            SessionStates.Remove(evict);
        }
        return session;
    }

    /// <summary>
    /// Append the rows for one applied edit. If a new turn has started since the session's last edit, the
    /// previous turn's rows are replaced rather than appended to - deliberately done HERE and not at
    /// prompt-submit, so the list survives while you are typing the next message, which is exactly when
    /// you might still be reading it.
    /// </summary>
    public static void RecordEdits(IReadOnlyList<Edits.EditEntry> rows, string? sessionId = null)
    {
        if (rows is null || rows.Count == 0) return;
        lock (Gate)
        {
            var session = GetSession(sessionId ?? "");
            if (session.Stale)
            {
                // The finished turn moves into the history the EDITS tab's turn picker offers.
                if (session.Current.Count > 0)
                {
                    session.History.Insert(0, new EditTurn(session.TurnStarted, session.TurnPrompt, session.Current.ToArray()));
                    if (session.History.Count > MaxTurnHistory) session.History.RemoveAt(session.History.Count - 1);
                }
                session.Current.Clear();
                session.Stale = false;
            }
            if (session.Current.Count == 0)
            {
                // The prompt hook's own values belong to THIS session; the session's activity card is a
                // fallback for hook scripts that predate them.
                var activity = Activity.AgentActivity.Get(sessionId ?? "");
                session.TurnStarted = session.NextTurnStarted ?? activity.TurnStartedAt ?? DateTime.Now;
                session.TurnPrompt = session.NextTurnStarted != null ? session.NextTurnPrompt : activity.PromptPreview;
                session.NextTurnStarted = null;
                session.NextTurnPrompt = null;
            }
            foreach (var row in rows) row.Sequence = session.LastActivity;
            session.Current.AddRange(rows);
            if (session.Current.Count > MaxTurnEdits)
                session.Current.RemoveRange(0, session.Current.Count - MaxTurnEdits);
            EnforceSnapshotBudget();
        }
        Changed?.Invoke();
    }

    /// <summary>Upper bound for the before/after texts kept for "Show diff", in bytes (UTF-16). Settable so
    /// tests can exercise the eviction without allocating 64 MB.</summary>
    internal static long SnapshotBudgetBytes { get; set; } = 64L * 1024 * 1024;

    /// <summary>
    /// Keep the newest snapshots within <see cref="SnapshotBudgetBytes"/> and drop the rest. Each edit keeps
    /// its file's full before/after text, so a big file edited many times across the remembered turns could
    /// otherwise hold hundreds of MB. Walks newest -> oldest across all sessions; a dropped snapshot just
    /// disables that row's "Show diff". Caller holds <see cref="Gate"/>.
    /// </summary>
    private static void EnforceSnapshotBudget()
    {
        long used = 0;
        var counted = new HashSet<Edits.EditSnapshot>();
        var newestFirst = SessionStates.Values
            .SelectMany(s => s.Current.Concat(s.History.SelectMany(t => t.Rows)).Select((row, i) => (row, i)))
            .OrderByDescending(x => x.row.Sequence).ThenByDescending(x => x.i)
            .Select(x => x.row).ToList();
        foreach (var row in newestFirst)
        {
            if (row.Snapshot is not { } snapshot) continue;
            if (counted.Contains(snapshot)) continue; // rows of one edit share it
            long size = 2L * (snapshot.Before.Length + snapshot.After.Length);
            if (used + size <= SnapshotBudgetBytes)
            {
                used += size;
                counted.Add(snapshot);
            }
            else
            {
                row.Snapshot = null;
            }
        }
        // Rows that shared a dropped snapshot but were visited before the drop decision still point at it.
        foreach (var row in newestFirst)
            if (row.Snapshot != null && !counted.Contains(row.Snapshot)) row.Snapshot = null;
    }

    /// <summary>
    /// A session began a new turn (UserPromptSubmit). Its next edit replaces its list; until then it stands.
    /// Without a session id (a hook script that sends no transcript path) every session's turn ends, which
    /// is what the single shared list used to do.
    /// </summary>
    public static void MarkTurnStale(string? sessionId = null, string? prompt = null)
    {
        lock (Gate)
        {
            if (sessionId == null)
            {
                foreach (var s in SessionStates.Values)
                    if (s.Current.Count > 0) s.Stale = true;
                return;
            }
            var session = GetSession(sessionId);
            if (session.Current.Count > 0) session.Stale = true;
            session.NextTurnStarted = DateTime.Now;
            session.NextTurnPrompt = prompt;
        }
    }

    public static void ClearEdits()
    {
        lock (Gate)
        {
            if (SessionStates.Count == 0) return;
            SessionStates.Clear();
        }
        Changed?.Invoke();
    }

    /// <summary>Track a diff awaiting the user's decision (shown in the pending list).</summary>
    public static void AddPending(string id, string filePath)
    {
        lock (Gate) PendingDiffs[id] = filePath;
        Changed?.Invoke();
    }

    public static void RemovePending(string id)
    {
        bool removed;
        lock (Gate) removed = PendingDiffs.Remove(id);
        if (removed) Changed?.Invoke();
    }

    public static void Append(LogLevel level, string message)
    {
        var entry = new LogEntry(level, $"[{level.ToString().ToLowerInvariant()}] {message}");
        lock (Gate)
        {
            Lines.Add(entry);
            if (Lines.Count > MaxLines) Lines.RemoveAt(0);
        }
        Logged?.Invoke(entry);
    }
}
