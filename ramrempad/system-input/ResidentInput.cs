using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.IO.Pipes;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

// RAMREM owns the user dictionary, independent of any document windows.
// Its TSF channel remains active while an editor connects, leaves or crashes.
internal sealed class ResidentInput : ApplicationContext
{
    private readonly RimeLab engine;
    private readonly string profile;
    private readonly SystemInputHost system;
    private readonly SynchronizationContext ui;
    private readonly CancellationTokenSource shutdown = new();
    private readonly System.Windows.Forms.Timer idle = new() { Interval = 15000 };
    private readonly System.Windows.Forms.Timer prepare = new() { Interval = 700 };
    private readonly bool isolated;
    private readonly Action notifyInputChanged;
    private EditorSessions sessions;
    private bool updating;
    private TypingWindow.InputPreferences readySettings, settings;
    private long lastEditorKey;
    internal bool Reload { get; private set; }

    internal ResidentInput(RimeLab engine, string profile, bool isolated, bool startInput, Action notifyInputChanged)
    {
        this.engine = engine;
        this.profile = profile;
        this.isolated = isolated;
        this.notifyInputChanged = notifyInputChanged;
        ui = SynchronizationContext.Current ?? throw new InvalidOperationException("缺少输入线程。");
        system = new(engine, profile, () => null, OpenSettings, isolated);
        prepare.Tick += (_, _) => PrepareSettings();
        idle.Tick += (_, _) =>
        {
            idle.Stop();
            if (sessions == null && (isolated || !system.Running) && settings == null) ExitThread();
        };
        if (startInput)
        {
            system.Start(editorConnected: false);
            if (!system.Running) throw new InvalidOperationException(system.StartupError);
            SchedulePreparation();
        }
        else idle.Start();
        _ = ListenAsync(shutdown.Token);
    }

    private void SchedulePreparation()
    {
        prepare.Stop();
        readySettings?.Dispose();
        readySettings = null;
        if (system.Running && settings == null && !updating) prepare.Start();
    }

    private void PrepareSettings()
    {
        if (system.RecentInput || Environment.TickCount64 - lastEditorKey < 650) return;
        prepare.Stop();
        if (!system.Running || settings != null || updating) return;
        try
        {
            readySettings = new(engine, profile, Cursor.Position);
            readySettings.Prepare();
        }
        catch (Exception error) when (error is IOException or InvalidOperationException or
            UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            readySettings?.Dispose();
            readySettings = null; // A later click can still open a fresh panel.
        }
    }

    private void OpenSettings(Point anchor)
    {
        if (updating || !system.Running || shutdown.IsCancellationRequested) return;
        if (settings != null)
        {
            settings.Open(anchor, OnSettingsClosed);
            return;
        }
        prepare.Stop();
        if (readySettings != null && !readySettings.Matches(anchor))
        {
            readySettings.Dispose();
            readySettings = null;
        }
        settings = readySettings ?? new(engine, profile, anchor);
        readySettings = null;
        settings.Open(anchor, OnSettingsClosed);
    }

    private void OnSettingsClosed(bool saved)
    {
        var closed = settings;
        settings = null;
        if (saved && sessions != null) notifyInputChanged();
        if (!saved && !closed.Edited && system.Running && !updating)
            readySettings = closed;
        else
        {
            // Let the button's click handler unwind before releasing its controls.
            ui.Post(_ => closed.Dispose(), null);
            SchedulePreparation();
        }
        if (sessions == null) CheckIdle();
    }

    private void CheckIdle()
    {
        if (settings != null || sessions != null) return;
        if (updating || engine.ShapeTableRestartRequired)
        {
            Reload = !updating && system.Running;
            ExitThread();
        }
        else if (!system.Running || isolated)
        {
            idle.Interval = system.Running ? 3000 : 450;
            idle.Start();
        }
    }

    private EngineReply Dispatch(EngineRequest request)
    {
        if (request.Op == EngineOp.Attach)
        {
            if (sessions != null || updating) return new(false);
            if (request.Text != EngineChannel.Build)
            {
                // The editor and resident must agree on their session protocol.
                if (settings == null) ui.Post(_ => ExitThread(), null);
                else
                {
                    settings.Form.Activate();
                    return new(false, Error: "请先关闭 RAMREM 设置窗口，再打开新版编辑器。");
                }
                return new(false);
            }
            idle.Stop();
            sessions = new(engine);
            var reply = sessions.Execute(request);
            if (reply.Success && system.HasApplicationFiles) system.EditorConnected();
            return reply with { Index = system.Running ? 1 : 0 };
        }
        if (sessions == null) throw new InvalidOperationException("尚未连接编辑器。");
        switch (request.Op)
        {
            case EngineOp.StartInput:
                system.Start();
                SchedulePreparation();
                return new(system.Running, system.StartupError);
            case EngineOp.StopInput:
                system.Stop();
                SchedulePreparation();
                if (settings?.CanDismiss == true) settings.Dismiss();
                return new();
            case EngineOp.Reload: system.SettingsChanged(); SchedulePreparation(); return new();
            case EngineOp.Model: system.BorrowModel(request.Model); return new();
            case EngineOp.ApplicationDocuments:
                return new(Text: system.DocumentMessage(request.Text));
            case EngineOp.FinishUpdate: updating = true; return new();
            case EngineOp.Smoke when isolated: return system.TestResident(request);
            default:
                lastEditorKey = Environment.TickCount64;
                return sessions.Execute(request);
        }
    }

    private void Detach()
    {
        system.EditorDisconnected();
        system.BorrowModel(null);
        sessions?.Dispose();
        sessions = null;
        CheckIdle();
    }

    private Task<EngineReply> OnInputThread(EngineRequest request, CancellationToken stop)
    {
        var done = new TaskCompletionSource<EngineReply>(TaskCreationOptions.RunContinuationsAsynchronously);
        ui.Post(_ =>
        {
            if (stop.IsCancellationRequested) { done.TrySetCanceled(); return; }
            try
            {
                if (request == null) { Detach(); done.SetResult(new()); }
                else done.SetResult(Dispatch(request));
            }
            catch (Exception error) { done.TrySetResult(new(false, Error: error.Message)); }
        }, null);
        return done.Task.WaitAsync(stop);
    }

    private async Task ListenAsync(CancellationToken stop)
    {
        string name = EngineChannel.Name(profile);
        while (!stop.IsCancellationRequested)
        {
            bool attached = false;
            try
            {
                using var pipe = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly, 8192, 8192);
                await pipe.WaitForConnectionAsync(stop).ConfigureAwait(false);
                if (!EngineChannel.CheckPeer(pipe, true)) continue;
                while (!stop.IsCancellationRequested)
                {
                    var request = await EngineChannel.ReadAsync<EngineRequest>(pipe, stop).ConfigureAwait(false);
                    if (attached == (request.Op == EngineOp.Attach)) break;
                    var response = await OnInputThread(request, stop).ConfigureAwait(false);
                    if (request.Op == EngineOp.Attach) attached = response.Success;
                    await EngineChannel.WriteAsync(pipe, response, stop).ConfigureAwait(false);
                    if (!attached) break;
                }
            }
            catch (Exception e) when (e is IOException or OperationCanceledException or UnauthorizedAccessException or
                InvalidOperationException or JsonException or InvalidDataException)
            {
                if (!attached && !stop.IsCancellationRequested) await Task.Delay(60).ConfigureAwait(false);
            }
            finally
            {
                if (attached && !stop.IsCancellationRequested)
                {
                    try { await OnInputThread(null, stop).ConfigureAwait(false); }
                    catch (OperationCanceledException) { }
                }
            }
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            shutdown.Cancel();
            idle.Dispose();
            prepare.Dispose();
            readySettings?.Dispose();
            settings?.Dispose();
            sessions?.Dispose();
            system.Dispose();
            shutdown.Dispose();
        }
        base.Dispose(disposing);
    }
}
