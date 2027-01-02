using System.Text;
using System.Text.Json;
using Rxdk.KitConfig;
using Rxdk.Xbdm;
using Rxdk.Xbdm.Managed;

namespace Rxdk.XboxDbgBridge;

internal sealed partial class DebugBridgeSession : IDisposable
{
    private const int DefaultLaunchTimeoutMs = 120_000;
    private const int DefaultWaitBreakTimeoutMs = 30_000;

    private readonly ManagedXbdmClient _client;

    internal DebugBridgeSession()
    {
        BridgeBootstrap.RegisterBackend();
        _client = (ManagedXbdmClient)XbdmClients.Create();
    }

    private readonly BreakpointManager _breakpoints = new();
    private readonly ManualResetEventSlim _breakEvent = new(false);
    private readonly ManualResetEventSlim _execPendingEvent = new(false);

    private IXbdmConnection? _connection;
    private IXbdmDebugConnection? _debug;
    private IXbdmNotificationSession? _notifySession;
    private bool _connectedToDebugger;
    private bool _active = true;
    private bool _awaitingTitleThread;
    private bool _autoRunLaunch;
    private bool _seenTitleMod;
    private string _launchTitleBase = string.Empty;
    private string _launchTitleFile = string.Empty;
    private bool _startupStopOnRelaxed = true;
    private bool _holdForBreakpointSetup;
    private bool _needRearmHwBps;
    private uint _mainThread;
    private uint _stoppedThread;
    private nuint _stoppedAddress;
    private nuint _moduleBase;
    private uint _moduleSize;
    private int _execState = XbdmDebugConstants.DmnExecStart;

    internal void Initialize()
    {
        _client.Initialize();
        _debug?.UseSharedConnection(true);
        BridgeWriter.Emit("{\"type\":\"event\",\"event\":\"ready\"}");
    }

    internal bool IsActive => _active;

    internal void HandleCommand(string jsonLine, int id)
    {
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(jsonLine);
        }
        catch (JsonException)
        {
            BridgeWriter.EmitResult(id, false, "\"error\":\"invalid json\"");
            return;
        }

        using (document)
        {
            var root = document.RootElement;
            if (!BridgeJson.TryGetString(root, "cmd", out var cmd))
            {
                BridgeWriter.EmitResult(id, false, "\"error\":\"missing cmd\"");
                return;
            }

            try
            {
                switch (cmd.ToLowerInvariant())
                {
                    case "ping":
                        BridgeWriter.EmitResult(id, true, "\"pong\":true");
                        break;
                    case "attach":
                        Attach(id);
                        break;
                    case "launch":
                        Launch(root, id);
                        break;
                    case "go":
                        Go(id);
                        break;
                    case "gouser":
                        GoUser(id);
                        break;
                    case "stop":
                        Stop(id);
                        break;
                    case "waitbreak":
                        WaitBreak(root, id);
                        break;
                    case "step":
                        Step(root, id);
                        break;
                    case "setbreakpoint":
                        SetBreakpoint(root, id);
                        break;
                    case "clearbreakpoints":
                        ClearBreakpoints(id);
                        break;
                    case "removebreakpoint":
                        RemoveBreakpoint(root, id);
                        break;
                    case "isbreakpoint":
                        IsBreakpoint(root, id);
                        break;
                    case "getmemory":
                        GetMemory(root, id);
                        break;
                    case "getthreads":
                        GetThreads(id);
                        break;
                    case "getstack":
                        GetStack(root, id);
                        break;
                    case "loadsymbols":
                        LoadSymbols(root, id);
                        break;
                    case "resolveline":
                        ResolveLine(root, id);
                        break;
                    case "symbolinfo":
                        SymbolInfo(id);
                        break;
                    case "getvariables":
                        GetVariables(root, id);
                        break;
                    case "evaluate":
                        Evaluate(root, id);
                        break;
                    case "getmembers":
                        GetMembers(root, id);
                        break;
                    case "diag":
                        Diag(id);
                        break;
                    case "shutdown":
                        var rebootDashboard = true;
                        BridgeJson.TryGetBool(root, "rebootDashboard", out rebootDashboard);
                        _active = false;
                        _breakEvent.Set();
                        if (rebootDashboard)
                            RebootToDashboard();
                        BridgeWriter.EmitResult(id, true);
                        Shutdown();
                        break;
                    default:
                        BridgeWriter.EmitResult(id, false, "\"error\":\"unknown cmd\"");
                        break;
                }
            }
            catch (XbdmException ex)
            {
                BridgeWriter.Log($"command '{cmd}' failed: {ex.Message}");
                BridgeWriter.EmitResult(id, false, $"\"error\":\"{Escape(ex.Message)}\"");
            }
            catch (Exception ex)
            {
                BridgeWriter.Log($"command '{cmd}' failed: {ex}");
                // Include type + originating frame in the result itself so the caller sees the
                // cause without relying on the (separately buffered) stderr stream.
                BridgeWriter.EmitResult(id, false, $"\"error\":\"{Escape(DescribeException(ex))}\"");
            }
        }
    }

    /// <summary>
    /// Formats an exception as "Type: message @ first-stack-frame" so failures surfaced over the
    /// stdout result channel name the originating code without relying on buffered stderr.
    /// </summary>
    internal static string DescribeException(Exception ex)
    {
        var site = ex.StackTrace?.Split('\n').FirstOrDefault()?.Trim();
        return $"{ex.GetType().Name}: {ex.Message}" +
            (string.IsNullOrEmpty(site) ? string.Empty : $" @ {site}");
    }

    private void EnsureConnection(string? consoleOverride = null)
    {
        if (_connection is not null)
            return;

        var console = consoleOverride;
        if (string.IsNullOrWhiteSpace(console))
            console = Environment.GetEnvironmentVariable("RXDK_XBOX");
        if (string.IsNullOrWhiteSpace(console))
            console = ResolveDefaultConsole();

        _client.SetDefaultConsoleName(console);
        _connection = XbdmConnectHelper.Connect(_client, console);
        _debug = _connection.Debug;
        _debug.UseSharedConnection(true);
    }

    /// <summary>
    /// Resolve the default console the same way xbcp / xbox-launch do: from the
    /// shared KitConfig store (consoles.json on macOS/Linux, the registry on
    /// Windows). This is what lets the bridge "just work" off the global default
    /// console without the debug adapter passing one. Falls back to the client's
    /// own default (Windows registry) so behaviour there is unchanged.
    /// </summary>
    private string ResolveDefaultConsole()
    {
        try
        {
            var name = KitConfigProvider.CreateDefault().Consoles.GetDefaultConsoleName();
            if (!string.IsNullOrWhiteSpace(name))
                return name;
        }
        catch
        {
            // Store unavailable/unreadable -- fall through to the client's default.
        }

        return _client.GetDefaultConsoleName();
    }

    private void EnsureNotifications()
    {
        if (_notifySession is not null)
            return;

        EnsureConnection();
        _notifySession = _debug!.OpenNotificationSession(XbdmDebugConstants.DmPersistent);
        RegisterNotifications();
    }

    private void RegisterNotifications()
    {
        if (_notifySession is null)
            return;

        void Register(int code) => _notifySession.Notify((uint)code, OnNotification);

        Register(XbdmDebugConstants.DmCreateThread);
        Register(XbdmDebugConstants.DmBreak);
        Register(XbdmDebugConstants.DmDataBreak);
        Register(XbdmDebugConstants.DmSingleStep);
        Register(XbdmDebugConstants.DmModLoad);
        Register(XbdmDebugConstants.DmDebugStr);
        Register(XbdmDebugConstants.DmException);
        Register(XbdmDebugConstants.DmAssert);
        Register(XbdmDebugConstants.DmRip);
        Register(XbdmDebugConstants.DmExec);
    }

    private void OnNotification(uint notification, object? data)
    {
        var code = (int)(notification & XbdmDebugConstants.NotificationMask);
        var stopped = (notification & XbdmDebugConstants.StopThread) != 0;
        var name = NotifyName(code);

        switch (code)
        {
            case XbdmDebugConstants.DmCreateThread when data is XbdmCreateThreadNotification created:
                if (_awaitingTitleThread && !_seenTitleMod)
                    break;
                if (_mainThread == 0)
                    _mainThread = created.ThreadId;
                _stoppedThread = created.ThreadId;
                if (stopped)
                {
                    _launchStopped = true;
                    _threadStopped = true;
                }
                BridgeWriter.EmitEvent(name,
                    $"\"threadId\":{created.ThreadId},\"startAddress\":\"0x{created.StartAddress:x}\",\"stopped\":{Bool(stopped)}");
                if (stopped)
                    SignalBreak(created.ThreadId, created.StartAddress);
                if (_awaitingTitleThread && _seenTitleMod)
                    _breakEvent.Set();
                break;

            case XbdmDebugConstants.DmBreak or XbdmDebugConstants.DmDataBreak or XbdmDebugConstants.DmSingleStep
                when data is XbdmBreakNotification brk:
                if (stopped)
                {
                    _launchStopped = true;
                    _threadStopped = true;
                }
                _stoppedThread = brk.ThreadId;
                _stoppedAddress = brk.Address;
                if (!_stepActive && !_autoRunResume)
                {
                    BridgeWriter.EmitEvent(name,
                        $"\"threadId\":{brk.ThreadId},\"address\":\"0x{brk.Address:x}\",\"stopped\":{Bool(stopped)}");
                }
                if (stopped)
                    SignalBreak(brk.ThreadId, brk.Address);
                if (_awaitingTitleThread && _seenTitleMod)
                    _breakEvent.Set();
                else if (!_awaitingTitleThread)
                    _breakEvent.Set();
                break;

            case XbdmDebugConstants.DmModLoad when data is XbdmModLoadNotification mod:
                var oldBase = _moduleBase;
                var titleMod = ModuleMatchesLaunchTitle(mod.Name);
                if (titleMod)
                {
                    _moduleBase = mod.BaseAddress;
                    _moduleSize = (uint)mod.Size;
                    OnModuleBaseSet();
                }

                BridgeWriter.EmitEvent(name,
                    $"\"name\":\"{Escape(mod.Name)}\",\"base\":\"0x{mod.BaseAddress:x}\",\"baseAddress\":\"0x{mod.BaseAddress:x}\",\"size\":{mod.Size}");
                if (_awaitingTitleThread && titleMod)
                {
                    _seenTitleMod = true;
                    if (_autoRunLaunch)
                        _breakEvent.Set();
                }

                OnModuleBaseChanged(oldBase, mod.Name);
                break;

            case XbdmDebugConstants.DmDebugStr when data is XbdmDebugStringNotification dbg:
                BridgeWriter.EmitEvent(name,
                    $"\"threadId\":{dbg.ThreadId},\"text\":\"{Escape(dbg.Text)}\",\"stopped\":{Bool(stopped)}");
                break;

            case XbdmDebugConstants.DmException when data is XbdmExceptionNotification ex:
                _stoppedThread = ex.ThreadId;
                _stoppedAddress = ex.Address;
                BridgeWriter.EmitEvent(name,
                    $"\"threadId\":{ex.ThreadId},\"code\":{ex.Code},\"address\":\"0x{ex.Address:x}\",\"stopped\":{Bool(stopped)}");
                if (stopped)
                    SignalBreak(ex.ThreadId, ex.Address);
                break;

            case XbdmDebugConstants.DmAssert when data is XbdmDebugStringNotification assert:
                BridgeWriter.EmitEvent(name,
                    $"\"threadId\":{assert.ThreadId},\"text\":\"{Escape(assert.Text)}\",\"stopped\":{Bool(stopped)}");
                break;

            case XbdmDebugConstants.DmRip:
                BridgeWriter.EmitEvent("terminated", "\"reason\":\"rip\"");
                break;

            case XbdmDebugConstants.DmExec when data is int execState:
                if (execState != _execState)
                {
                    _execState = execState;
                    BridgeWriter.EmitEvent(name, $"\"state\":{execState}");
                }
                if (execState == XbdmDebugConstants.DmnExecStart && _needRearmHwBps && _debug is not null)
                {
                    _breakpoints.RearmHardware(_debug);
                    _needRearmHwBps = false;
                }
                if (execState == XbdmDebugConstants.DmnExecPending)
                    _execPendingEvent.Set();
                break;

            default:
                BridgeWriter.EmitEvent(name, $"\"code\":{code},\"stopped\":{Bool(stopped)}");
                break;
        }
    }

    private void SignalBreak(uint threadId, nuint address)
    {
        _stoppedThread = threadId;
        _stoppedAddress = address;
        _breakEvent.Set();
    }

    private void Attach(int id)
    {
        EnsureNotifications();
        _debug!.ConnectDebugger(true);
        _connectedToDebugger = true;
        _debug.StopOn(XbdmDebugConstants.DmstopCreateThread | XbdmDebugConstants.DmstopFce | XbdmDebugConstants.DmstopDebugStr, stop: false);
        _startupStopOnRelaxed = true;
        BridgeWriter.EmitResult(id, true);
    }

    private void Launch(JsonElement root, int id)
    {
        if (!BridgeJson.TryGetString(root, "dir", out var dir) ||
            !BridgeJson.TryGetString(root, "title", out var title))
        {
            BridgeWriter.EmitResult(id, false, "\"error\":\"missing dir/title\"");
            return;
        }

        BridgeJson.TryGetString(root, "cmdline", out var cmdline);
        BridgeJson.TryGetString(root, "console", out var console);
        var timeoutMs = DefaultLaunchTimeoutMs;
        if (BridgeJson.TryGetUInt32(root, "timeout", out var timeout))
            timeoutMs = (int)Math.Min(timeout, int.MaxValue);
        BridgeJson.TryGetBool(root, "autoRun", out var autoRun);
        BridgeJson.TryGetBool(root, "reboot", out var reboot);

        EnsureConnection(string.IsNullOrWhiteSpace(console) ? null : console);
        EnsureNotifications();

        if (!dir.EndsWith('\\'))
            dir += '\\';

        _mainThread = 0;
        _moduleBase = 0;
        _moduleSize = 0;
        _symbols.ModuleBase = 0;
        _breakpoints.Clear(_debug!);
        _breakpoints.ClearPending();
        _breakEvent.Reset();
        _startupStopOnRelaxed = false;

        if (autoRun)
        {
            try
            {
                EnsureLaunchReboot(reboot, timeoutMs);
                ClearBootWaitIfPending();
            }
            catch (XbdmException)
            {
                BridgeWriter.EmitResult(id, false, "\"error\":\"clearBootWait\"");
                return;
            }

            // The reboot above invalidates the shared connection; rebuild the persistent
            // notification session so the title MODLOAD can fire (see session.c CmdLaunch).
            try
            {
                RecycleNotificationSession();
            }
            catch (XbdmException)
            {
                BridgeWriter.EmitResult(id, false, "\"error\":\"notifyRecycle\"");
                return;
            }

            // Clean start: no debugger connect, no stopon — DmConnectDebugger(TRUE) hangs D3D
            // CreateDevice after InitHardware (see RXDK-VSCode session.c CmdLaunch autoRun path).
            BridgeWriter.Log("Launch autoRun: clean start (no debugger connect)");
            _debug!.SetTitle(dir, title, null);

            _mainThread = 0;
            _moduleBase = 0;
            _moduleSize = 0;
            _symbols.ModuleBase = 0;
            _seenTitleMod = false;
            _autoRunLaunch = true;
            _awaitingTitleThread = true;
            SetLaunchBaseFromTitle(title);
            _breakEvent.Reset();

            _debug.Go();
            if (!_breakEvent.Wait(timeoutMs))
            {
                _autoRunLaunch = false;
                _awaitingTitleThread = false;
                BridgeWriter.EmitResult(id, false, "\"error\":\"launchTimeout\"");
                return;
            }

            _autoRunLaunch = false;
            _awaitingTitleThread = false;
            PickMainThreadFromList();
            _launched = true;
            BridgeWriter.EmitResult(id, true,
                $"\"threadId\":{_mainThread},\"moduleBase\":\"0x{_moduleBase:x}\",\"running\":true");
            return;
        }

        if (_execState != XbdmDebugConstants.DmnExecPending)
        {
            try
            {
                EnsurePendingExec(timeoutMs);
            }
            catch (XbdmException)
            {
                BridgeWriter.EmitResult(id, false, "\"error\":\"pendingExec\"");
                return;
            }
        }

        try
        {
            RecycleNotificationSession();
        }
        catch (XbdmException)
        {
            BridgeWriter.EmitResult(id, false, "\"error\":\"notifyRecycle\"");
            return;
        }

        _debug!.SetTitle(dir, title, string.IsNullOrEmpty(cmdline) ? null : cmdline);
        _debug.SetInitialBreakpoint();
        _debug.StopOn(XbdmDebugConstants.DmstopCreateThread, stop: true);

        _seenTitleMod = false;
        _autoRunLaunch = false;
        _awaitingTitleThread = true;
        SetLaunchBaseFromTitle(title);
        _breakEvent.Reset();

        _debug.Go();
        if (!_breakEvent.Wait(timeoutMs))
        {
            _awaitingTitleThread = false;
            BridgeWriter.EmitResult(id, false, "\"error\":\"launchTimeout\"");
            return;
        }

        _awaitingTitleThread = false;

        if (_mainThread == 0)
        {
            BridgeWriter.EmitResult(id, false, "\"error\":\"titleRebooted\"");
            return;
        }

        if (_stoppedThread == 0)
            _stoppedThread = _mainThread;

        if (!_launchStopped)
        {
            try
            {
                _debug.Stop();
            }
            catch (XbdmException ex)
            {
                BridgeWriter.Log($"DmStop after launch wait failed: {ex.Message}");
            }
        }

        _debug.ConnectDebugger(true);
        _connectedToDebugger = true;
        ApplyPendingBreakpoints();
        HoldMainThreadIfRunning("launch");
        _holdForBreakpointSetup = true;

        _launched = true;
        BridgeWriter.EmitResult(id, true, $"\"threadId\":{_mainThread},\"moduleBase\":\"0x{_moduleBase:x}\"");
    }

    private void Go(int id)
    {
        EnsureNotifications();
        EnsureStartupStopOnRelaxed();
        if (_holdForBreakpointSetup)
        {
            var holdThread = _stoppedThread != 0 ? _stoppedThread : _mainThread;
            BridgeWriter.Log($"go: releasing entry hold thread={holdThread} pc=0x{_stoppedAddress:x}");
        }

        // Mirror the reference debugger (RXDKNeighborhood): a continue-from-stop is just
        // "continue thread=<tid>" then "go", UNCONDITIONALLY. A "go" command only arrives when the
        // title is stopped, so always ContinueThread the stopped thread — never gate it on in-process
        // flags or kit queries. Those (_threadStopped / IsStoppedAtSoftwareBreakpoint / IsThreadStoppedOnKit)
        // race the async break notification (the notification thread's writes aren't reliably visible to
        // this command thread), so gating let a continue skip ContinueThread — leaving XBDM's removed
        // INT3 un-reinserted — and the title wedged/ran free after a few continues.
        var wasHold = _holdForBreakpointSetup;
        var threadId = _stoppedThread != 0 ? _stoppedThread : _mainThread;
        if (threadId != 0)
        {
            var exception = _autoRunResume || ShouldContinueAsException(threadId) || StoppedAtActiveBreakpoint();
            _threadStopped = false;
            _launchStopped = false;
            try
            {
                _debug!.ContinueThread(threadId, exception);
                BridgeWriter.Log($"go: ContinueThread({threadId}, exception={exception})");
            }
            catch (XbdmException ex)
            {
                BridgeWriter.Log($"go: ContinueThread({threadId}) failed: {ex.Message}");
            }
        }

        BypassStoppedHardwareBreakpoint();
        TryGo("go");
        // ResumeMainThreadSuspend releases the bridge's own startup HoldMainThreadIfRunning suspend.
        // Only do it while releasing that entry hold — on a normal breakpoint continue ContinueThread
        // already resumed the thread, and an unconditional decrement here is exactly the bare-resume
        // that ran the title past an un-reinserted breakpoint.
        if (wasHold)
            ResumeMainThreadSuspend("go");
        _holdForBreakpointSetup = false;
        BridgeWriter.EmitResult(id, true);
    }

    private void Stop(int id)
    {
        EnsureNotifications();
        _debug!.Stop();
        BridgeWriter.EmitResult(id, true);
    }

    private void WaitBreak(JsonElement root, int id)
    {
        EnsureNotifications();
        var timeoutMs = DefaultWaitBreakTimeoutMs;
        if (BridgeJson.TryGetUInt32(root, "timeout", out var timeout))
            timeoutMs = (int)timeout;

        // A fast (per-frame) breakpoint can already have halted the title before we start waiting,
        // so check the kit first instead of unconditionally resetting and waiting for the next hit.
        if (TryReportActiveBreakpointStop(id))
            return;

        // Already halted at a non-user stop (e.g. kernel 0x8001a3fa) — caller should skip via go.
        if (AnyThreadStopped() && SyncStoppedStateFromKit())
        {
            if (StoppedAtActiveBreakpoint())
            {
                BridgeWriter.EmitResult(id, true,
                    $"\"threadId\":{_stoppedThread},\"address\":\"0x{_stoppedAddress:x}\"");
                return;
            }

            BridgeWriter.EmitResult(id, true,
                $"\"threadId\":{_stoppedThread},\"address\":\"0x{_stoppedAddress:x}\",\"incidental\":true");
            return;
        }

        _breakEvent.Reset();
        if (!_breakEvent.Wait(timeoutMs))
        {
            // The hit may have raced with the reset above; reconcile against the kit before failing.
            if (TryReportActiveBreakpointStop(id))
                return;

            if (AnyThreadStopped() && SyncStoppedStateFromKit())
            {
                if (StoppedAtActiveBreakpoint())
                {
                    BridgeWriter.EmitResult(id, true,
                        $"\"threadId\":{_stoppedThread},\"address\":\"0x{_stoppedAddress:x}\"");
                    return;
                }

                BridgeWriter.EmitResult(id, true,
                    $"\"threadId\":{_stoppedThread},\"address\":\"0x{_stoppedAddress:x}\",\"incidental\":true");
                return;
            }

            BridgeWriter.EmitResult(id, false, "\"error\":\"waitTimeout\"");
            return;
        }

        BridgeWriter.EmitResult(id, true, $"\"threadId\":{_stoppedThread},\"address\":\"0x{_stoppedAddress:x}\"");
    }

    /// <summary>
    /// If the title is currently halted at one of our active breakpoints, emit a success result and
    /// return true. Used to make WAITBREAK robust against breakpoints that fire before/while we wait.
    /// </summary>
    private bool TryReportActiveBreakpointStop(int id)
    {
        if (!AnyThreadStopped() || !SyncStoppedStateFromKit() || !StoppedAtActiveBreakpoint())
            return false;

        BridgeWriter.EmitResult(id, true, $"\"threadId\":{_stoppedThread},\"address\":\"0x{_stoppedAddress:x}\"");
        return true;
    }

    private void Step(JsonElement root, int id)
    {
        EnsureNotifications();
        var threadId = _stoppedThread != 0 ? _stoppedThread : _mainThread;
        if (BridgeJson.TryGetUInt32(root, "threadId", out var requested))
            threadId = requested;
        BridgeJson.TryGetBool(root, "over", out var stepOver);

        if (threadId == 0)
        {
            BridgeWriter.EmitResult(id, false, "\"error\":\"noThread\"");
            return;
        }

        nuint? softBp = SoftBreakpointAddress();
        var removedSoftBp = false;
        nuint? tempStepOverBp = null;
        _stepActive = true;

        if (softBp is not null)
        {
            _debug!.RemoveBreakpoint(softBp.Value);
            _breakpoints.Untrack(softBp.Value);
            removedSoftBp = true;
        }

        try
        {
            if (stepOver && TryGetCallReturnAddress(threadId, out var returnAddress))
            {
                var result = _breakpoints.Install(_debug!, returnAddress, null, 0, NormalizeBpAddress, IsKitBpAddress);
                if (result != BreakpointManager.InstallResult.Success)
                    throw new XbdmException("installBreakpoint", -1);
                tempStepOverBp = returnAddress;
            }
            else
            {
                var context = new XbdmContext { ContextFlags = XbdmDebugConstants.ContextControl };
                _debug!.GetThreadContext(threadId, ref context);
                context.EFlags |= 0x100;
                _debug.SetThreadContext(threadId, ref context);
            }

            _breakEvent.Reset();
            ResumeStoppedThread(exception: false);
            BypassStoppedHardwareBreakpoint();
            _debug!.Go();
            if (!_breakEvent.Wait(DefaultWaitBreakTimeoutMs))
            {
                if (tempStepOverBp is not null)
                    _breakpoints.Remove(_debug, tempStepOverBp.Value);
                if (removedSoftBp && softBp is not null)
                    _breakpoints.Install(_debug, softBp.Value, null, 0, NormalizeBpAddress, IsKitBpAddress);
                if (_needRearmHwBps)
                {
                    _breakpoints.RearmHardware(_debug);
                    _needRearmHwBps = false;
                }

                BridgeWriter.EmitResult(id, false, "\"error\":\"stepTimeout\"");
                return;
            }

            if (tempStepOverBp is not null)
                _breakpoints.Remove(_debug, tempStepOverBp.Value);
            if (removedSoftBp && softBp is not null)
                _breakpoints.Install(_debug, softBp.Value, null, 0, NormalizeBpAddress, IsKitBpAddress);
            if (_needRearmHwBps)
            {
                _breakpoints.RearmHardware(_debug);
                _needRearmHwBps = false;
            }

            BridgeWriter.EmitResult(id, true, $"\"threadId\":{_stoppedThread},\"address\":\"0x{_stoppedAddress:x}\"");
        }
        catch (XbdmException)
        {
            if (tempStepOverBp is not null)
                _breakpoints.Remove(_debug!, tempStepOverBp.Value);
            if (removedSoftBp && softBp is not null)
                _breakpoints.Install(_debug!, softBp.Value, null, 0, NormalizeBpAddress, IsKitBpAddress);
            throw;
        }
        finally
        {
            _stepActive = false;
        }
    }

    private void SetBreakpoint(JsonElement root, int id)
    {
        EnsureNotifications();
        BridgeJson.TryGetBool(root, "queue", out var queue);
        if (!queue)
            queue = true;

        BridgeJson.TryGetString(root, "file", out var file);
        BridgeJson.TryGetUInt32(root, "line", out var line);
        nuint address = 0;
        var hasAddress = BridgeJson.TryGetAddress(root, "address", out address);

        if (hasAddress)
        {
            address = NormalizeBpAddress(address);
            if (!IsKitBpAddress(address))
            {
                if (queue && !string.IsNullOrEmpty(file) && line != 0)
                {
                    _breakpoints.QueuePending(file, line);
                    BridgeWriter.EmitResult(id, true, $"\"address\":\"0x{address:x}\",\"pending\":true");
                    return;
                }

                BridgeWriter.EmitResult(id, false, "\"error\":\"badAddress\"");
                return;
            }

            var install = _breakpoints.Install(_debug!, address, string.IsNullOrEmpty(file) ? null : file, line,
                NormalizeBpAddress, IsKitBpAddress);
            EmitBreakpointResult(id, address, install);
            return;
        }

        if (!string.IsNullOrEmpty(file) && line != 0)
        {
            if (_moduleBase == 0 && queue)
            {
                _breakpoints.QueuePending(file, line);
                if (!_symbols.TryResolveLine(file, line, out address))
                {
                    BridgeWriter.EmitResult(id, false, "\"error\":\"resolveLine\"");
                    return;
                }

                BridgeWriter.EmitResult(id, true, $"\"address\":\"0x{address:x}\",\"pending\":true");
                return;
            }

            if (!_symbols.TryResolveLine(file, line, out address))
            {
                BridgeWriter.EmitResult(id, false, "\"error\":\"resolveLine\"");
                return;
            }

            var install = _breakpoints.Install(_debug!, address, file, line, NormalizeBpAddress, IsKitBpAddress);
            EmitBreakpointResult(id, address, install);
            return;
        }

        BridgeWriter.EmitResult(id, false, "\"error\":\"missing address or file/line\"");
    }

    private void EmitBreakpointResult(int id, nuint address, BreakpointManager.InstallResult install)
    {
        var armed = install == BreakpointManager.InstallResult.Success &&
                    _debug!.GetBreakpointType(address) != XbdmDebugConstants.DmbreakNone;
        if (armed)
            BridgeWriter.Log($"Breakpoint armed at 0x{address:x} (kit type={_debug!.GetBreakpointType(address)})");
        var extra = $"\"address\":\"0x{address:x}\",\"armed\":{Bool(armed)}";
        if (install == BreakpointManager.InstallResult.HardwareFull)
            extra += ",\"error\":\"hwBpFull\"";
        else if (install == BreakpointManager.InstallResult.InvalidAddress)
            extra += ",\"error\":\"badAddress\"";
        else if (install != BreakpointManager.InstallResult.Success)
            extra += ",\"error\":\"installBreakpoint\"";
        BridgeWriter.EmitResult(id, install == BreakpointManager.InstallResult.Success, extra);
    }

    private void ClearBreakpoints(int id)
    {
        EnsureNotifications();
        _breakpoints.Clear(_debug!);
        _breakpoints.ClearPending();
        BridgeWriter.EmitResult(id, true);
    }

    private void RemoveBreakpoint(JsonElement root, int id)
    {
        EnsureNotifications();
        if (!BridgeJson.TryGetAddress(root, "address", out var address))
        {
            BridgeWriter.EmitResult(id, false, "\"error\":\"missing address\"");
            return;
        }

        _breakpoints.Remove(_debug!, address);
        BridgeWriter.EmitResult(id, true);
    }

    private void IsBreakpoint(JsonElement root, int id)
    {
        EnsureNotifications();
        if (!BridgeJson.TryGetAddress(root, "address", out var address))
        {
            BridgeWriter.EmitResult(id, false, "\"error\":\"missing address\"");
            return;
        }

        var type = _debug!.GetBreakpointType(address);
        BridgeWriter.EmitResult(id, true, $"\"type\":{type}");
    }

    private void GetMemory(JsonElement root, int id)
    {
        EnsureNotifications();
        if (!BridgeJson.TryGetAddress(root, "address", out var address))
        {
            BridgeWriter.EmitResult(id, false, "\"error\":\"missing address\"");
            return;
        }

        var length = 16u;
        BridgeJson.TryGetUInt32(root, "length", out length);
        if (length == 0 || length > 64)
            length = 16;

        var buffer = new byte[length];
        var read = _debug!.GetMemory(address, buffer);
        var hex = Convert.ToHexString(buffer.AsSpan(0, read)).ToLowerInvariant();
        BridgeWriter.Emit(
            $"{{\"type\":\"result\",\"id\":{id},\"success\":true,\"bytes\":\"{hex}\",\"length\":{read}}}");
    }

    private void GetThreads(int id)
    {
        EnsureNotifications();
        var raw = _debug!.GetThreadList();
        // When stopped at a breakpoint, VS Code requests a stack trace per thread returned here.
        // The kit often lists 2+ threads; returning them all duplicates the call stack (N threads × M frames).
        if (_stoppedThread != 0 && IsThreadStoppedOnKit(_stoppedThread))
        {
            if (BridgeWriter.Diagnostics)
                BridgeWriter.Log($"threads-diag: stopped-only thread={_stoppedThread} raw=[{string.Join(',', raw)}]");
            BridgeWriter.Emit($"{{\"type\":\"result\",\"id\":{id},\"success\":true,\"threads\":[{_stoppedThread}]}}");
            return;
        }

        // The kit can list the same thread id more than once; dedupe while keeping primary first.
        var ordered = new List<uint>();
        var seen = new HashSet<uint>();
        var primary = _stoppedThread != 0 ? _stoppedThread : _mainThread;
        if (primary != 0 && raw.Contains(primary) && seen.Add(primary))
            ordered.Add(primary);
        foreach (var t in raw)
            if (seen.Add(t))
                ordered.Add(t);

        if (BridgeWriter.Diagnostics)
            BridgeWriter.Log($"threads-diag: raw=[{string.Join(',', raw)}] ordered=[{string.Join(',', ordered)}]");

        var payload = string.Join(',', ordered);
        BridgeWriter.Emit($"{{\"type\":\"result\",\"id\":{id},\"success\":true,\"threads\":[{payload}]}}");
    }

    private void GetStack(JsonElement root, int id)
    {
        EnsureNotifications();
        var threadId = _stoppedThread != 0 ? _stoppedThread : _mainThread;
        if (BridgeJson.TryGetUInt32(root, "threadId", out var requested))
            threadId = requested;

        var context = new XbdmContext { ContextFlags = XbdmDebugConstants.ContextControl };
        _debug!.GetThreadContext(threadId, ref context);

        var address = (nuint)context.Eip;
        if (address == 0)
        {
            if (_stoppedAddress != 0)
                address = _stoppedAddress;
            else
                SyncStoppedStateFromKit();
            if (address == 0 && _stoppedAddress != 0)
                address = _stoppedAddress;
        }

        var builder = new StringBuilder();
        builder.Append("{\"type\":\"result\",\"id\":").Append(id).Append(",\"success\":true,\"frames\":[");
        var ebp = context.Ebp;
        Span<byte> buffer = stackalloc byte[4];
        var emitted = 0;
        var visitedAddr = new HashSet<uint>();
        var visitedEbp = new HashSet<uint>();
        var visitedReturn = new HashSet<uint>();
        var visitedFrames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var frame = 0; frame < 32; frame++)
        {
            // Cycle guard: stop if we revisit the same instruction or frame pointer.
            if (address != 0 && !visitedAddr.Add((uint)address))
                break;
            if (ebp != 0 && (ebp & 3) == 0 && !visitedEbp.Add((uint)ebp))
                break;
            // Caller frames: the return address points just past the call, so look up address-1 to
            // land on the call site's line/function rather than the next statement.
            var lookup = emitted == 0 ? address : (address > 0 ? address - 1 : address);
            var resolved = _symbols.TryAddressToLine(lookup, out var file, out var line, out var function);
            var hasName = !string.IsNullOrEmpty(function);
            // Once we walk past title/CRT code into the kit/kernel (no symbol, no line), emit a
            // single placeholder frame and stop — continuing only follows garbage and produces the
            // duplicated frames we used to show.
            if (!resolved && !hasName)
            {
                if (emitted > 0)
                {
                    builder.Append(',');
                    builder.Append("{\"index\":").Append(emitted)
                        .Append(",\"address\":\"0x").Append(address.ToString("x"))
                        .Append("\",\"name\":\"[external code]\",\"file\":\"\",\"line\":0}");
                }
                break;
            }

            var name = hasName ? function : "(no symbol)";
            var fileBase = string.IsNullOrEmpty(file)
                ? string.Empty
                : Path.GetFileName(file.Replace('/', '\\'));
            var frameKey = $"{name}\0{fileBase}\0{line}";
            if (!visitedFrames.Add(frameKey))
                break;

            if (emitted > 0)
                builder.Append(',');
            builder.Append("{\"index\":").Append(emitted)
                .Append(",\"address\":\"0x").Append(address.ToString("x")).Append("\",\"name\":");
            BridgeJsonWriter.AppendEscaped(builder, name);
            builder.Append(",\"file\":");
            BridgeJsonWriter.AppendEscaped(builder, file);
            builder.Append(",\"line\":").Append(line).Append('}');
            emitted++;

            if (ebp == 0 || (ebp & 3) != 0)
                break;
            if (_debug.GetMemory((nuint)(ebp + 4), buffer) != 4)
                break;
            var returnAddr = BitConverter.ToUInt32(buffer);
            if (_debug.GetMemory((nuint)ebp, buffer) != 4)
                break;
            var nextEbp = BitConverter.ToUInt32(buffer);

            if (BridgeWriter.Diagnostics)
                BridgeWriter.Log(
                    $"stack-diag: frame={emitted - 1} addr=0x{address:x} ebp=0x{ebp:x} ret=0x{returnAddr:x} nextEbp=0x{nextEbp:x} name='{name}' {file}:{line}");

            // Frame pointers grow upward; require strict progress to avoid cycles/garbage.
            if (returnAddr == 0 || nextEbp <= ebp || !visitedReturn.Add(returnAddr))
                break;
            address = (nuint)returnAddr;
            ebp = nextEbp;
        }

        builder.Append("]}");
        if (BridgeWriter.Diagnostics)
            BridgeWriter.Log($"stack-diag: threadId={threadId} emittedFrames={emitted}");
        BridgeWriter.Emit(builder.ToString());
    }

    private void RebootToDashboard()
    {
        if (_debug is null)
            return;

        BridgeWriter.Log("Rebooting to dashboard (WARM, debug enabled)");

        try
        {
            _debug.StopOn(
                XbdmDebugConstants.DmstopCreateThread | XbdmDebugConstants.DmstopFce | XbdmDebugConstants.DmstopDebugStr,
                stop: false);
        }
        catch (XbdmException ex)
        {
            BridgeWriter.Log($"StopOn before dashboard reboot: {ex.Message}");
        }

        if (_connectedToDebugger)
        {
            try
            {
                _debug.ConnectDebugger(false);
            }
            catch (XbdmException ex)
            {
                BridgeWriter.Log($"Debugger disconnect before dashboard reboot: {ex.Message}");
            }

            _connectedToDebugger = false;
        }

        try
        {
            _notifySession?.Dispose();
        }
        catch (XbdmException ex)
        {
            BridgeWriter.Log($"Notification session close before reboot: {ex.Message}");
        }

        _notifySession = null;

        try
        {
            _breakpoints.Clear(_debug);
        }
        catch (XbdmException ex)
        {
            BridgeWriter.Log($"Clear breakpoints before reboot: {ex.Message}");
        }

        _breakpoints.ClearPending();
        _mainThread = 0;
        _stoppedThread = 0;
        _stoppedAddress = 0;
        _moduleBase = 0;
        _moduleSize = 0;
        _symbols.ModuleBase = 0;
        _launched = false;
        _awaitingTitleThread = false;
        _seenTitleMod = false;
        _launchStopped = false;
        _threadStopped = false;
        _startupStopOnRelaxed = true;
        _holdForBreakpointSetup = false;

        try
        {
            var response = _debug.SendCommand("reboot warm");
            BridgeWriter.Log($"Dashboard reboot response: {response}");
            return;
        }
        catch (XbdmException ex)
        {
            BridgeWriter.Log($"Dashboard reboot (reboot warm) failed: {ex.Message}; retrying after STOP");
        }

        try
        {
            _debug.Stop();
        }
        catch (XbdmException ex)
        {
            BridgeWriter.Log($"DmStop before dashboard reboot retry: {ex.Message}");
        }

        try
        {
            _debug.UseSharedConnection(false);
            _debug.UseSharedConnection(true);
            _debug.Reboot(XbdmDebugConstants.DmbootWarm);
            BridgeWriter.Log("Dashboard warm reboot sent (DmReboot)");
        }
        catch (XbdmException ex2)
        {
            BridgeWriter.Log($"Dashboard reboot (DmReboot) failed: {ex2.Message}");
        }
    }

    private void Shutdown()
    {
        _active = false;
        _launched = false;
        if (_connectedToDebugger && _debug is not null)
        {
            try
            {
                _debug.ConnectDebugger(false);
            }
            catch (XbdmException)
            {
            }

            _connectedToDebugger = false;
        }

        _notifySession?.Dispose();
        _notifySession = null;
        _connection?.Dispose();
        _connection = null;
        _debug = null;
    }

    public void Dispose()
    {
        Shutdown();
        _symbols.Dispose();
        _breakEvent.Dispose();
        _execPendingEvent.Dispose();
        _client.Dispose();
    }

    private void EnsureLaunchReboot(bool reboot, int timeoutMs)
    {
        // Match xboxdbg-bridge (session.c): only skip the reboot when the caller did not
        // request one AND the kit is already waiting for a title. Otherwise always reboot,
        // because GO fails unless the kit is in DMN_EXEC_PENDING.
        if (!reboot && _execState == XbdmDebugConstants.DmnExecPending)
            return;

        _execPendingEvent.Reset();
        BridgeWriter.Log("Rebooting Xbox (WARM|WAIT)...");
        _debug!.Reboot(XbdmDebugConstants.DmbootWarm | XbdmDebugConstants.DmbootWait);
        if (!_execPendingEvent.Wait(timeoutMs))
            throw new XbdmException("launchReboot timeout", -1);
        if (_execState != XbdmDebugConstants.DmnExecPending)
            throw new XbdmException("launchReboot", -1);
    }

    private void ClearBootWaitIfPending()
    {
        if (_execState != XbdmDebugConstants.DmnExecPending)
            return;

        BridgeWriter.Log("Kit DMN_EXEC_PENDING — brief debugger connect to clear boot wait");
        _debug!.ConnectDebugger(true);
        _connectedToDebugger = true;
        _debug.ConnectDebugger(false);
        _connectedToDebugger = false;
    }

    private void SetLaunchBaseFromTitle(string title)
    {
        _launchTitleFile = Path.GetFileName(title).ToLowerInvariant();
        _launchTitleBase = Path.GetFileNameWithoutExtension(title).ToLowerInvariant();
    }

    private bool ModuleMatchesLaunchTitle(string name)
    {
        if (string.IsNullOrEmpty(_launchTitleBase))
            return false;

        var baseName = Path.GetFileName(name.Replace('/', '\\')).ToLowerInvariant();
        if (!string.IsNullOrEmpty(_launchTitleFile) &&
            string.Equals(baseName, _launchTitleFile, StringComparison.Ordinal))
            return true;

        var ext = Path.GetExtension(baseName);
        if (ext is not ".exe" and not ".xbe")
            return false;

        return string.Equals(Path.GetFileNameWithoutExtension(baseName), _launchTitleBase, StringComparison.Ordinal);
    }

    private void PickMainThreadFromList()
    {
        if (_mainThread != 0 || _debug is null)
            return;
        var threads = _debug.GetThreadList();
        if (threads.Count > 0)
            _mainThread = threads[0];
    }

    private void EnsurePendingExec(int timeoutMs)
    {
        if (_execState == XbdmDebugConstants.DmnExecPending)
            return;

        _execPendingEvent.Reset();
        BridgeWriter.Log("Rebooting Xbox to pending exec (STOP|WARM)...");
        _debug!.Reboot(XbdmDebugConstants.DmbootStop | XbdmDebugConstants.DmbootWarm);
        if (!_execPendingEvent.Wait(timeoutMs))
            throw new XbdmException("pendingExec timeout", -1);
        if (_execState != XbdmDebugConstants.DmnExecPending)
            throw new XbdmException("pendingExec", -1);
    }

    private void RecycleNotificationSession()
    {
        _notifySession?.Dispose();
        _notifySession = null;
        _debug!.UseSharedConnection(false);
        _debug.UseSharedConnection(true);
        EnsureNotifications();
    }

    private void ResumeAllStoppedThreads()
    {
        if (_debug is null)
            return;

        var continued = 0;
        foreach (var threadId in _debug.GetThreadList())
        {
            if (!IsThreadStoppedOnKit(threadId))
                continue;

            var exception = _autoRunResume || ShouldContinueAsException(threadId) || IsStoppedAtSoftwareBreakpoint();
            try
            {
                _debug.ContinueThread(threadId, exception);
                continued++;
                BridgeWriter.Log($"ContinueThread({threadId}, exception={exception})");
            }
            catch (XbdmException ex)
            {
                BridgeWriter.Log($"ContinueThread({threadId}) failed: {ex.Message}");
            }
        }

        if (continued == 0)
        {
            try
            {
                var threadId = _stoppedThread != 0 ? _stoppedThread : _mainThread;
                var exception = _autoRunResume || ShouldContinueAsException(threadId) || IsStoppedAtSoftwareBreakpoint();
                ResumeStoppedThread(exception);
            }
            catch (XbdmException ex)
            {
                BridgeWriter.Log($"ResumeStoppedThread failed: {ex.Message}");
            }
        }

        _threadStopped = false;
        _launchStopped = false;
        BridgeWriter.Log($"ResumeAllStoppedThreads continued {continued} thread(s)");
    }

    private bool ShouldContinueAsException(uint threadId)
    {
        var stop = _debug?.TryGetThreadStop(threadId);
        if (stop is null)
            return false;

        var reason = stop.NotifiedReason;
        return reason is XbdmDebugConstants.DmBreak or XbdmDebugConstants.DmDataBreak
            or XbdmDebugConstants.DmSingleStep;
    }

    private void ResumeStoppedThread(bool exception)
    {
        if (_debug is null)
            return;

        var threadId = _stoppedThread != 0 ? _stoppedThread : _mainThread;
        if (threadId == 0)
            return;

        // StoppedAtActiveBreakpoint() consults our in-process breakpoint records, so a kit-query race
        // (IsThreadStoppedOnKit) can't make us skip the ContinueThread that re-arms the breakpoint.
        var needContinue = _threadStopped || _launchStopped || _holdForBreakpointSetup ||
                           IsThreadStoppedOnKit(threadId) || StoppedAtActiveBreakpoint();
        if (!needContinue)
        {
            BridgeWriter.Log($"ResumeStoppedThread({threadId}): not stopped (hold={_holdForBreakpointSetup})");
            return;
        }

        try
        {
            _debug.ContinueThread(threadId, exception);
            BridgeWriter.Log($"ResumeStoppedThread({threadId}, exception={exception})");
        }
        catch (XbdmException ex)
        {
            BridgeWriter.Log($"ResumeStoppedThread({threadId}) failed: {ex.Message}");
        }

        _threadStopped = false;
        _launchStopped = false;
    }

    private void BypassStoppedHardwareBreakpoint()
    {
        if (_debug is null || _stoppedAddress == 0 || !_breakpoints.IsHardware(_stoppedAddress))
            return;
        _debug.SetDataBreakpoint(_stoppedAddress, XbdmDebugConstants.DmbreakNone, 1);
        _needRearmHwBps = true;
    }

    private bool IsStoppedAtSoftwareBreakpoint()
    {
        if (_debug is null || _stoppedAddress == 0)
            return false;
        var bpType = _debug.GetBreakpointType(_stoppedAddress);
        return bpType != XbdmDebugConstants.DmbreakNone &&
               bpType != XbdmDebugConstants.DmbreakExecute &&
               _breakpoints.IsActive(_stoppedAddress) &&
               !_breakpoints.IsHardware(_stoppedAddress);
    }

    private nuint? SoftBreakpointAddress()
    {
        if (_stoppedAddress == 0 || _debug is null)
            return null;
        var bpType = _debug.GetBreakpointType(_stoppedAddress);
        if (bpType == XbdmDebugConstants.DmbreakNone)
            return null;
        if (bpType == XbdmDebugConstants.DmbreakExecute)
            return null;
        return _breakpoints.IsActive(_stoppedAddress) ? _stoppedAddress : null;
    }

    private static string NotifyName(int code) => code switch
    {
        XbdmDebugConstants.DmBreak => "break",
        XbdmDebugConstants.DmDataBreak => "break",
        XbdmDebugConstants.DmSingleStep => "singlestep",
        XbdmDebugConstants.DmCreateThread => "createthread",
        XbdmDebugConstants.DmModLoad => "modload",
        XbdmDebugConstants.DmDebugStr => "debugstr",
        XbdmDebugConstants.DmException => "exception",
        XbdmDebugConstants.DmAssert => "assert",
        XbdmDebugConstants.DmRip => "rip",
        XbdmDebugConstants.DmExec => "exec",
        _ => "notify",
    };

    private static string Bool(bool value) => value ? "true" : "false";

    private static string Escape(string value) =>
        value.Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace("\"", "\\\"", StringComparison.Ordinal)
            .Replace("\r", "\\r", StringComparison.Ordinal)
            .Replace("\n", "\\n", StringComparison.Ordinal);
}
