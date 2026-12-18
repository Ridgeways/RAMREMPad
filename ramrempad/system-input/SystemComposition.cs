using System;
using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows.Forms;

// Sent only while an editor lends an already running loopback endpoint. This
// contains no launcher, document text, remote settings, or plain-text secret.
internal sealed record InputModel(string Endpoint, string Name, int Limit, string ProtectedKey,
    string Effort, string Provider);

public sealed partial class TypingWindow
{
    internal TrialCloudDecoder AvailableInputModel =>
        !IsDisposed && DraftLocalModelActive && draftLocalServiceStartup == null && !draftLocalServiceFailed &&
        draftLocalService?.OwnedProcess is not { HasExited: true } && draftCandidateDecoder?.IsLoopback == true
            ? draftCandidateDecoder : null;
    internal int InputSyllables => DraftWholeSyllables;
    internal InputModel DescribeInputModel()
    {
        if (AvailableInputModel is not { } decoder) return null;
        string address = decoder.Endpoint.AbsoluteUri;
        var prefs = draftCandidatePreferences;
        if (!Uri.TryCreate(prefs.Endpoint, UriKind.Absolute, out var endpoint) || endpoint != decoder.Endpoint ||
            string.IsNullOrWhiteSpace(prefs.Model)) return null;
        return new(address, prefs.Model, DraftWholeSyllables, string.IsNullOrEmpty(draftCandidateKey) ? null :
            ProtectDraftCloudKey(address, draftCandidateKey), prefs.ReasoningEffort, prefs.ReasoningProvider);
    }

    // Bind the existing input methods to an external commit sink. No document,
    // recovery, cloud settings or model launcher is created by this constructor.
    private TypingWindow(RimeLab session, CandidatePopup.Floating window, Action<string> commit)
    {
        lab = session;
        externalCommit = commit;
        optionalDraftModel = true;
        popup = new CandidatePopup(window, null, ToneModeNumberedChoices, quietStyle: true);
    }

    internal sealed partial class SystemComposition : IDisposable
    {
        private readonly Func<TypingWindow> activeEditor;
        private readonly CandidatePopup.Floating surface = new();
        private readonly Font uiFont = new("Microsoft YaHei UI", 9.5f);
        private readonly Timer tick = new() { Interval = 16 };
        private readonly Timer modeNotice = new() { Interval = 750 };
        private readonly StringBuilder output = new();
        private readonly TypingWindow input;
        private readonly string settingsFile;
        private long owner;
        private ulong context;
        private long generation;
        private bool disposed;
        private long lastContact;
        private TrialCloudDecoder borrowedDecoder;
        private int? borrowedLimit;

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool SetWindowPos(nint hwnd, nint after, int x, int y, int width, int height, uint flags);

        [DllImport("user32.dll", EntryPoint = "GetWindowLongW")]
        private static extern int GetWindowStyle(nint hwnd, int index);

        // WinForms can still report TopMost when the native window has lost
        // WS_EX_TOPMOST. Raise only our floating candidate, without taking
        // keyboard focus from the text field or changing its position.
        private void PinCandidate(bool showing = false)
        {
            if (disposed || !surface.IsHandleCreated || !surface.Visible) return;
            const int exStyle = -20, topMost = 8;
            if (!showing && (GetWindowStyle(surface.Handle, exStyle) & topMost) != 0) return;
            const uint noSize = 1, noMove = 2, noActivate = 0x10, show = 0x40, noOwnerOrder = 0x200;
            SetWindowPos(surface.Handle, new IntPtr(-1), 0, 0, 0, 0, noSize | noMove | noActivate | show | noOwnerOrder);
        }

        internal SystemComposition(RimeLab root, string profile, Func<TypingWindow> editor)
        {
            settingsFile = Path.Combine(profile, "settings.json");
            activeEditor = editor;
            surface.Font = uiFont;
            input = new TypingWindow(root.CreateSession(), surface, text => output.Append(text));
            try
            {
                surface.VisibleChanged += (_, _) => PinCandidate(true);
                surface.DpiChanged += (_, _) => { input.popup.RefreshScale(); PinCandidate(true); };
                ApplySettings();
                modeNotice.Tick += (_, _) =>
                {
                    modeNotice.Stop();
                    if (input.lab.Input().Length == 0) input.popup.Hide();
                };
                tick.Tick += (_, _) =>
                {
                    // A killed client cannot leave a topmost candidate window behind.
                    if (Environment.TickCount64 - lastContact > 1600) { Reset(); return; }
                    RefreshModel();
                    input.SendDraftCandidateIfDue();
                };
                // Pay for creating the popup handles at host startup, outside a keystroke.
                _ = surface.Handle;
            }
            catch { Dispose(); throw; }
        }

        internal void ApplySettings()
        {
            if (disposed) return;
            Reset();
            var source = activeEditor();
            if (source != null)
            {
                input.lab.SelectInputScheme(source.lab.CurrentInputScheme);
                input.ApplyDraftInputOptions(source.draftInputOptions);
                input.popup.VerticalLayout = source.popup.VerticalLayout;
            }
            else
            {
                DraftPreferences prefs = new();
                try
                {
                    if (File.Exists(settingsFile))
                        prefs = JsonSerializer.Deserialize<DraftPreferences>(File.ReadAllText(settingsFile)) ?? prefs;
                }
                catch (Exception e) when (IsFileError(e) || e is JsonException) { }
                input.lab.SelectInputScheme(input.lab.HasInputScheme(prefs.InputScheme) ? prefs.InputScheme : RimeLab.XiaoheSchema);
                input.ApplyDraftInputOptions(prefs.InputOptions);
                input.popup.VerticalLayout = prefs.VerticalCandidates;
                DraftPalette.Current = DraftPalette.FromSettings(prefs.Theme ?? DraftThemeSettings.Default);
            }
            input.popup.ApplyCurrentTheme();
            RefreshModel();
        }

        internal void BorrowModel(InputModel model)
        {
            borrowedDecoder = null;
            borrowedLimit = null;
            if (model != null && Uri.TryCreate(model.Endpoint, UriKind.Absolute, out var endpoint) &&
                endpoint.IsLoopback && model.Limit is >= MinimumWholeSyllables and <= MaximumWholeSyllables)
            {
                try
                {
                    var prefs = new DraftCloudPreferences(model.Endpoint, model.Name, UseEnvironmentKey: false,
                        ReasoningEffort: model.Effort, ReasoningProvider: model.Provider);
                    borrowedDecoder = CreateDraftCandidateDecoder(prefs, model.ProtectedKey == null ? "" :
                        UnprotectDraftCloudKey(model.Endpoint, model.ProtectedKey));
                    borrowedLimit = model.Limit;
                }
                catch (Exception e) when (e is System.Security.Cryptography.CryptographicException or
                    FormatException or ArgumentException or InvalidOperationException) { }
            }
            RefreshModel();
        }

        internal void RefreshModel()
        {
            if (disposed) return;
            var editor = activeEditor();
            var decoder = editor == null ? borrowedDecoder : editor.AvailableInputModel;
            int? limit = decoder == null ? null : editor?.DraftWholeSyllables ?? borrowedLimit;
            if (decoder == input.draftCandidateDecoder && limit == input.draftCandidatePreferences.WholeSyllables) return;
            input.CancelDraftCandidateRequest();
            input.InvalidateRanking();
            input.draftCandidateDecoder = decoder;
            input.draftCandidatePreferences = new("", "", UseEnvironmentKey: false, WholeSyllables: limit);
            input.draftCandidateConnected = decoder != null && (editor?.draftCandidateConnected ?? true);
            input.draftCandidateError = null;
            input.draftCandidateEvaluated = null;
            input.draftCompositionId = null;
            input.draftSubmittedSyllables = 0;
            if (input.lab.Input().Length != 0)
            {
                input.RefreshComposition();
                input.EnqueueRefinement();
            }
        }

        internal void Reset()
        {
            if (disposed) return;
            tick.Stop();
            modeNotice.Stop();
            owner = 0;
            context = 0;
            generation++;
            output.Clear();
            input.CancelDraftCandidateRequest();
            input.CancelComposition();
            input.modelSuspended = false;
        }

        internal void Disconnect(long client)
        {
            if (!disposed && client == owner) Reset();
        }

        private void Attach(SystemInputEvent e)
        {
            Reset();
            // Rime keeps punctuation and selection history in each session.
            // Start clean when a different text field receives focus.
            var lab = input.lab;
            bool punct = lab.GetOption("ascii_punct");
            lab.ResetSession();
            lab.SetOption("ascii_punct", punct);
            lab.SetOption("ascii_mode", false);
            input.ApplyDraftInputOptions(input.draftInputOptions);
            owner = e.Client;
            context = e.Context;
        }

        internal async Task<SystemInputReply> HandleAsync(SystemInputEvent e)
        {
            if (disposed) return default;
            bool same = e.Client == owner && e.Context == context;
            if (e.Command == SystemInputCommand.Cancel)
            {
                if (same) Reset();
                return default;
            }
            if (!same && e.Command is SystemInputCommand.Poll or SystemInputCommand.Check) return default;
            if (!same) Attach(e);
            lastContact = Environment.TickCount64;
            if (e.Command == SystemInputCommand.Check)
                return new(output.Length > 0, input.lab.Input().Length > 0, false, "");
            if (modeNotice.Enabled)
            {
                modeNotice.Stop();
                input.popup.Hide();
            }
            RefreshModel();
            if (e.Caret != surface.Caret)
            {
                surface.Caret = e.Caret;
                if (surface.Visible && e.Command == SystemInputCommand.Poll) input.popup.RefreshScale();
            }
            bool handled = false, english = false;
            if (e.Command == SystemInputCommand.Toggle)
            {
                input.FinishDraftComposition();
                english = (e.Modifiers & 8) == 0;
                input.popup.Present(english ? "英文  ·  Shift 切换中文" : "中文  ·  Shift 切换英文",
                    Array.Empty<string>(), -1, null);
                modeNotice.Start();
                handled = true;
            }
            else if (e.Command == SystemInputCommand.Finish) input.FinishDraftComposition();
            else if (e.Command == SystemInputCommand.Key)
            {
                int key = e.Key;
                if (key == DeleteKey && (e.Modifiers & 4) != 0)
                    handled = input.TryForgetDraftCandidate(Keys.Control | Keys.Delete);
                else if (key >= 0xff00 || (e.Modifiers & 4) != 0)
                {
                    if (input.lab.Input().Length != 0 || (e.Modifiers & 4) != 0)
                        handled = input.SendNavigation(key, e.Modifiers);
                }
                else
                {
                    // Let an already warm REM finish the final prediction. Never
                    // block the editor's STA or let a late reply change a commit.
                    if (IsConfirmationKey((char)key) && input.ShouldWaitForReview())
                    {
                        long version = generation;
                        int revision = input.draftCandidateRevision;
                        input.requestAt = Environment.TickCount64;
                        input.requestPending = true;
                        long deadline = Environment.TickCount64 + ConfirmationBudgetMs;
                        do
                        {
                            input.SendDraftCandidateIfDue();
                            if (!input.ShouldWaitForReview()) break;
                            await Task.Delay(6);
                            if (disposed || generation != version || !e.IsCurrent()) return default;
                            RefreshModel();
                        }
                        while (revision == input.draftCandidateRevision && input.ShouldWaitForReview() &&
                            Environment.TickCount64 < deadline);
                    }
                    handled = input.HandleCharacter((char)key);
                }
                if (!handled && output.Length == 0 && input.lab.Input().Length != 0) input.CancelComposition();
            }
            bool composing = input.lab.Input().Length != 0;
            if (composing && e.Command == SystemInputCommand.Key) PinCandidate();
            tick.Enabled = composing;
            var result = new SystemInputReply(handled, composing, english, output.ToString());
            output.Clear();
            return result;
        }

        public void Dispose()
        {
            if (disposed) return;
            disposed = true;
            tick.Dispose();
            modeNotice.Dispose();
            input.CancelDraftCandidateRequest();
            input.popup.Dispose();
            input.lab.Dispose();
            input.Dispose();
            surface.Dispose();
            uiFont.Dispose();
        }
    }
}
