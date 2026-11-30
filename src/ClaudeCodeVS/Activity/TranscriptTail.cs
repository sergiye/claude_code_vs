using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using ClaudeCodeVs.Protocol;
using Newtonsoft.Json.Linq;

namespace ClaudeCodeVs.Activity;

/// <summary>
/// Follows session transcripts (the JSONL the CLI appends to as it works) while their turns are running
/// and turns tool_use / tool_result lines into <see cref="AgentActivity"/> events. One tail per session
/// (keyed by the transcript's file name), so two CLIs working at once are both followed. Polls rather
/// than watches: the file grows a few times a second at most, a 350ms poll is invisible, and
/// FileSystemWatcher's delivery on a file another process holds open is not something to depend on.
///
/// Reads are incremental from the last offset with a stateful UTF-8 decoder, so a line split across two
/// reads (or a multi-byte character split across two chunks) is reassembled rather than dropped.
/// </summary>
internal static class TranscriptTail
{
    private const int PollMs = 350;
    private static readonly TimeSpan MaxFollow = TimeSpan.FromHours(3); // safety net if Stop never arrives

    private static readonly object Gate = new();
    private static readonly Dictionary<string, Tail> Tails = new(StringComparer.OrdinalIgnoreCase);
    private static string? _currentPath;

    public static string SessionIdOf(string? transcriptPath)
        => Sessions.SessionStore.IdFromTranscriptPath(transcriptPath) ?? "";

    /// <summary>
    /// Start following <paramref name="transcriptPath"/> from its current end (a turn just began). The
    /// same path while already following is a no-op.
    /// </summary>
    public static void Follow(string? transcriptPath)
    {
        if (string.IsNullOrEmpty(transcriptPath)) return;
        var sessionId = SessionIdOf(transcriptPath);
        Tail? tail;
        lock (Gate)
        {
            _currentPath = transcriptPath;
            if (!Tails.TryGetValue(sessionId, out tail))
            {
                tail = new Tail(sessionId);
                Tails[sessionId] = tail;
            }
        }
        tail.Follow(transcriptPath!);
    }

    /// <summary>The transcript the hooks last reported for any session (null until a hook fires / after Abort).</summary>
    public static string? CurrentPath
    {
        get { lock (Gate) return _currentPath; }
    }

    /// <summary>A session's turn ended (Stop hook): read whatever landed last, then stop polling.</summary>
    public static void Stop(string? sessionId)
    {
        Tail? tail;
        lock (Gate) Tails.TryGetValue(sessionId ?? "", out tail);
        tail?.Stop();
    }

    /// <summary>A session is gone (or, with no id, every session): stop outright.</summary>
    public static void Abort(string? sessionId = null)
    {
        List<Tail> stopped;
        lock (Gate)
        {
            if (sessionId == null)
            {
                stopped = Tails.Values.ToList();
                Tails.Clear();
                _currentPath = null;
            }
            else
            {
                stopped = Tails.TryGetValue(sessionId, out var one) ? new List<Tail> { one } : new List<Tail>();
                Tails.Remove(sessionId);
                if (SessionIdOf(_currentPath) == sessionId) _currentPath = null;
            }
        }
        foreach (var t in stopped) t.Abort();
    }

    private sealed class Tail
    {
        private readonly object _gate = new();
        private readonly string _sessionId;
        private readonly StringBuilder _partial = new();
        private string? _path;
        private long _offset;
        private Decoder? _decoder;
        private CancellationTokenSource? _cts;
        private bool _drain; // finish with one more read, then exit
        private int _generation; // bumped by Follow; a read from an older follow must not commit its offset

        public Tail(string sessionId) { _sessionId = sessionId; }

        public void Follow(string transcriptPath)
        {
            CancellationToken token;
            lock (_gate)
            {
                bool samePath = string.Equals(_path, transcriptPath, StringComparison.OrdinalIgnoreCase);
                if (samePath && _cts is { IsCancellationRequested: false } && !_drain) return;

                _cts?.Cancel();
                _cts = new CancellationTokenSource();
                token = _cts.Token;
                _drain = false;
                _generation++;
                _path = transcriptPath;
                _decoder = Encoding.UTF8.GetDecoder();
                _partial.Clear();
                try { _offset = File.Exists(transcriptPath) ? new FileInfo(transcriptPath).Length : 0; }
                catch { _offset = 0; }
            }
            _ = Task.Run(() => LoopAsync(token), token);
        }

        public void Stop()
        {
            lock (_gate) _drain = true;
        }

        public void Abort()
        {
            lock (_gate)
            {
                _cts?.Cancel();
                _cts = null;
                _path = null;
            }
        }

        private async Task LoopAsync(CancellationToken ct)
        {
            var started = DateTime.UtcNow;
            try
            {
                while (!ct.IsCancellationRequested)
                {
                    bool drain;
                    lock (_gate) drain = _drain;

                    ReadNew();

                    if (drain || DateTime.UtcNow - started > MaxFollow) break;
                    await Task.Delay(PollMs, ct);
                }
            }
            catch (OperationCanceledException) { /* re-targeted or aborted */ }
            catch (Exception e)
            {
                Log.Warn($"activity: transcript tail stopped: {e.Message}");
            }
            finally
            {
                lock (_gate)
                    if (_drain) { _cts = null; }
            }
        }

        private void ReadNew()
        {
            string? path;
            long offset;
            Decoder? decoder;
            int generation;
            lock (_gate) { path = _path; offset = _offset; decoder = _decoder; generation = _generation; }
            if (path == null || decoder == null) return;

            byte[] bytes;
            try
            {
                using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                if (fs.Length < offset)
                {
                    // Shorter than where we left off: the file was replaced. Start over from its end.
                    lock (_gate) { if (generation == _generation) { _offset = fs.Length; _partial.Clear(); } }
                    return;
                }
                if (fs.Length == offset) return;
                fs.Seek(offset, SeekOrigin.Begin);
                bytes = new byte[fs.Length - offset];
                int read = 0;
                while (read < bytes.Length)
                {
                    int n = fs.Read(bytes, read, bytes.Length - read);
                    if (n <= 0) break;
                    read += n;
                }
                if (read < bytes.Length) Array.Resize(ref bytes, read);
                lock (_gate)
                {
                    // A Follow() raced this read (the drain of one turn overlapping the start of the next):
                    // its offset is the truth now, and these bytes belong to the turn that just ended.
                    if (generation != _generation) return;
                    _offset = offset + read;
                }
            }
            catch (IOException) { return; }           // mid-write; next poll
            catch (UnauthorizedAccessException) { return; }

            var chars = new char[decoder.GetCharCount(bytes, 0, bytes.Length)];
            int count = decoder.GetChars(bytes, 0, bytes.Length, chars, 0);

            // Split into complete lines; keep the unterminated tail for the next read.
            int lineStart = 0;
            for (int i = 0; i < count; i++)
            {
                if (chars[i] != '\n') continue;
                _partial.Append(chars, lineStart, i - lineStart);
                var line = _partial.ToString();
                _partial.Clear();
                lineStart = i + 1;
                ProcessLine(_sessionId, line);
            }
            if (lineStart < count) _partial.Append(chars, lineStart, count - lineStart);
        }
    }

    internal static void ProcessLine(string sessionId, string line)
    {
        if (line.Length < 20) return;
        // Cheap pre-filter: nearly every line is neither, and JSON parsing a 100KB Read result for nothing adds up.
        bool hasUse = line.IndexOf("\"tool_use\"", StringComparison.Ordinal) >= 0;
        bool hasResult = line.IndexOf("\"tool_result\"", StringComparison.Ordinal) >= 0;
        bool interrupted = line.IndexOf("[Request interrupted", StringComparison.Ordinal) >= 0;
        if (!hasUse && !hasResult && !interrupted) return;

        JObject o;
        try { o = JObject.Parse(line); }
        catch { return; }

        if ((bool?)o["isSidechain"] == true) return; // a subagent's own transcript, if it ever shares the file
        var type = (string?)o["type"];
        var content = o["message"]?["content"];

        if (type == "assistant" && content is JArray blocks)
        {
            foreach (var b in blocks)
            {
                if ((string?)b["type"] != "tool_use") continue;
                var id = (string?)b["id"];
                var name = (string?)b["name"];
                if (string.IsNullOrEmpty(id) || string.IsNullOrEmpty(name)) continue;
                AgentActivity.ToolStarted(sessionId, id!, name!, b["input"] as JObject);
            }
        }
        else if (type == "user")
        {
            if (content is JArray results)
            {
                foreach (var r in results)
                {
                    if ((string?)r["type"] != "tool_result") continue;
                    var id = (string?)r["tool_use_id"];
                    if (string.IsNullOrEmpty(id)) continue;
                    AgentActivity.ToolFinished(sessionId, id!, o["toolUseResult"], ResultText(r["content"]));
                }
            }
            // Escape in the terminal: no Stop hook follows, so this is the end-of-turn signal.
            if (interrupted && TextOf(content).StartsWith("[Request interrupted", StringComparison.Ordinal))
                AgentActivity.TurnEnded(sessionId);
        }
    }

    private static string? ResultText(JToken? content)
    {
        if (content == null) return null;
        if (content.Type == JTokenType.String) return (string?)content;
        if (content is JArray arr)
            foreach (var b in arr)
                if ((string?)b["type"] == "text" && (string?)b["text"] is { } t) return t;
        return null;
    }

    private static string TextOf(JToken? content)
    {
        if (content == null) return "";
        if (content.Type == JTokenType.String) return (string?)content ?? "";
        return ResultText(content) ?? "";
    }
}
