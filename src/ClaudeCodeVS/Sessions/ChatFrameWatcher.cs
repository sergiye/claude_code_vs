using System;
using System.Runtime.InteropServices;
using ClaudeCodeVs.Protocol;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Shell.Interop;

namespace ClaudeCodeVs.Sessions;

/// <summary>
/// Notices when the user switches to a Claude terminal tab we launched, and tells the panel which
/// session that is (the header shows that session's model). Shell-wide frame events, the same source
/// DiffSession uses; only docked terminals have a known frame, so an external console or a terminal
/// opened by hand is never detected.
/// </summary>
internal sealed class ChatFrameWatcher : IVsWindowFrameEvents
{
    private static ChatFrameWatcher? _instance;

    /// <summary>Advise once for the life of VS (the shell drops the sink on shutdown).</summary>
    public static void Start()
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        if (_instance != null) return;
        try
        {
            if (ServiceProvider.GlobalProvider.GetService(typeof(SVsUIShell)) is not IVsUIShell7 shell) return;
            var watcher = new ChatFrameWatcher();
            shell.AdviseWindowFrameEvents(watcher);
            _instance = watcher;
        }
        catch (Exception e)
        {
            Log.Warn($"could not watch terminal activation: {e.Message}");
        }
    }

    void IVsWindowFrameEvents.OnActiveFrameChanged(IVsWindowFrame oldFrame, IVsWindowFrame newFrame)
    {
        if (newFrame == null) return;
        try
        {
            var sessionId = SessionWindows.SessionOfFrame(f => IsSameFrame(f, newFrame));
            if (sessionId != null) Ui.BridgeStatus.SetChatSession(sessionId);
        }
        catch (Exception e)
        {
            Log.Warn($"terminal activation lookup failed: {e.Message}");
        }
    }

    void IVsWindowFrameEvents.OnFrameCreated(IVsWindowFrame frame) { }
    void IVsWindowFrameEvents.OnFrameDestroyed(IVsWindowFrame frame) { }
    void IVsWindowFrameEvents.OnFrameIsVisibleChanged(IVsWindowFrame frame, bool newIsVisible) { }
    void IVsWindowFrameEvents.OnFrameIsOnScreenChanged(IVsWindowFrame frame, bool newIsOnScreen) { }

    /// <summary>COM identity: the shell can hand back a different wrapper for the same frame.</summary>
    private static bool IsSameFrame(object a, object b)
    {
        if (ReferenceEquals(a, b)) return true;
        IntPtr pa = IntPtr.Zero, pb = IntPtr.Zero;
        try
        {
            pa = Marshal.GetIUnknownForObject(a);
            pb = Marshal.GetIUnknownForObject(b);
            return pa == pb;
        }
        catch { return false; }
        finally
        {
            if (pa != IntPtr.Zero) Marshal.Release(pa);
            if (pb != IntPtr.Zero) Marshal.Release(pb);
        }
    }
}
