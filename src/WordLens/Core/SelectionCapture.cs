using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Interop.UIAutomationClient;
using static Interop.UIAutomationClient.UIA_ControlTypeIds;

namespace WordLens.Core
{
    /// <summary>
    /// Captures the current selection of an arbitrary application.
    ///
    /// UI Automation is tried first. Browser PDF viewers can report old or truncated selections,
    /// so their copy command is used to verify the selection when clipboard fallback is enabled.
    /// </summary>
    public sealed class SelectionCapture : IDisposable
    {
        private sealed class Request
        {
            public IntPtr Hwnd;
            public int X;
            public int Y;
            public Func<bool> IsCurrent;
            public TaskCompletionSource<CaptureResult> Tcs;
        }

        private readonly BlockingCollection<Request> _queue =
            new BlockingCollection<Request>(new ConcurrentQueue<Request>());
        private readonly Thread _thread;
        private readonly AppSettings _settings;
        private readonly bool _clipboardSafeMode;
        private volatile bool _disposed;
        private IntPtr _readyRenderer;
        // Only the MTA capture worker accesses this client and its provider objects.
        private IUIAutomation _automation;
        private IUIAutomation Automation => _automation ??= (IUIAutomation)new CUIAutomation8();

        private static readonly HashSet<string> BrowserProcesses = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "msedge", "chrome", "firefox", "brave", "vivaldi", "opera"
        };

        private static readonly HashSet<string> DedicatedPdfProcesses = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "acrord32", "acrobat", "sumatrapdf", "foxitreader", "pdfxcview", "nitropdf"
        };

        private static readonly Regex PdfFileTitle = new Regex(@"\.pdf(?=$|[\s?#)\]])",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        private const string ChromiumPdfViewerHost = "mhjfbmdgcfjbbpaeojofohoefgiehjai";
        private const string ChromiumRendererWindowClass = "Chrome_RenderWidgetHostHWND";
        private static readonly int[] ChromiumRetryDelaysMs = { 35, 70, 110, 150 };
        private const int ColdRendererBudgetMs = 2100;
        private const int MaxRangeChars = 4096;
        private static readonly bool TraceCapture = Environment.GetEnvironmentVariable("WORDLENS_TRACE_CAPTURE") == "1";

        private static void Trace(string stage)
        {
            if (TraceCapture) Log.Info("Selection probe: " + stage);
        }

        public SelectionCapture(AppSettings settings = null)
        {
            _settings = settings;

            // If a previous Ctrl+C fallback never cleaned up, the clipboard may still be in an
            // unknown state: run this session on UI Automation only.
            try
            {
                if (File.Exists(AppPaths.ClipboardFallbackMarker))
                {
                    _clipboardSafeMode = true;
                    File.Delete(AppPaths.ClipboardFallbackMarker);
                    Log.Warn("clipboard fallback safe mode: a previous fallback did not finish; " +
                             "fallback disabled for this session");
                }
            }
            catch { }

            _thread = new Thread(Loop) { IsBackground = true, Name = "WordLens.Capture" };
            _thread.SetApartmentState(ApartmentState.MTA);
            _thread.Start();
        }

        private void Loop()
        {
            // Initialize the desktop UIA client while the tray starts. This only
            // requests the desktop provider, not the focused control or its text.
            try
            {
                _ = Automation.GetRootElement();
                Log.Info("Accessibility client ready");
            }
            catch (Exception ex) { Log.Warn("Could not initialize accessibility: " + ex.GetType().Name); }
            foreach (Request req in _queue.GetConsumingEnumerable())
            {
                if (req.Tcs == null)
                {
                    // The first button-down can wake an on-demand accessibility provider
                    // before the second press selects a word. Never read text on this path.
                    try
                    {
                        if (HasTargetForeground(req.Hwnd) &&
                            Native.WindowFromPoint(new Native.POINT { X = req.X, Y = req.Y }) == req.Hwnd)
                        {
                            var startup = Stopwatch.StartNew();
                            Automation.ElementFromPoint(new tagPOINT { x = req.X, y = req.Y })
                                ?.GetCurrentPattern(UIA_PatternIds.UIA_TextPatternId);
                            Log.Info("Prepared renderer accessibility in " + startup.ElapsedMilliseconds + " ms");
                        }
                    }
                    catch (Exception ex) { Log.Warn("Could not prepare accessibility provider: " + ex.GetType().Name); }
                    continue;
                }
                CaptureResult result;
                try
                {
                    result = CaptureCore(req);
                }
                catch (Exception ex)
                {
                    Log.Error("Capture failed", ex);
                    result = new CaptureResult
                    {
                        ProcessName = Native.ProcessNameOf(req.Hwnd),
                        Detail = ex.ToString()
                    };
                }
                try { req.Tcs.TrySetResult(result); } catch { }
            }
        }

        // Called only after the controller has checked the user's lookup exclusions.
        public void PrepareForClick(IntPtr hwnd, int x, int y)
        {
            if (_disposed || hwnd == IntPtr.Zero || Native.ClassOf(hwnd) != ChromiumRendererWindowClass) return;
            try { _queue.Add(new Request { Hwnd = hwnd, X = x, Y = y }); }
            catch (InvalidOperationException) when (_disposed) { }
        }

        public Task<CaptureResult> CaptureAsync(IntPtr hwnd, int x, int y, Func<bool> isCurrent = null)
        {
            Request req = new Request
            {
                Hwnd = hwnd,
                X = x,
                Y = y,
                IsCurrent = isCurrent,
                Tcs = new TaskCompletionSource<CaptureResult>(TaskCreationOptions.RunContinuationsAsynchronously)
            };
            _queue.Add(req);
            return req.Tcs.Task;
        }

        private CaptureResult CaptureCore(Request req)
        {
            Stopwatch sw = Stopwatch.StartNew();
            Trace("started");

            IntPtr root = Native.GetAncestor(req.Hwnd, 2);
            string title = Native.TitleOf(root != IntPtr.Zero ? root : req.Hwnd);
            if (string.IsNullOrWhiteSpace(title))
                title = Native.TitleOf(req.Hwnd);

            CaptureResult res = new CaptureResult
            {
                X = req.X,
                Y = req.Y,
                ProcessName = Native.ProcessNameOf(req.Hwnd),
                WindowTitle = TextUtil.SafeShort(title, 120)
            };

            StringBuilder log = new StringBuilder();
            string process = NormalizeProcess(res.ProcessName);
            bool isBrowser = BrowserProcesses.Contains(process);
            bool isPdf = DedicatedPdfProcesses.Contains(process);
            bool renderer = string.Equals(Native.ClassOf(req.Hwnd), ChromiumRendererWindowClass,
                StringComparison.Ordinal);
            bool coldRenderer = renderer && _readyRenderer != req.Hwnd;
            int retryBudgetMs = coldRenderer ? ColdRendererBudgetMs : renderer ? 550 : 450;
            int probes = 0;
            string selection = null;
            bool selectionNear = false;
            bool selectionHasBounds = false;
            bool hadPattern = false;
            bool documentLike = false;
            bool staleSelection = false;

            bool TargetIsCurrent() => !_disposed && req.IsCurrent?.Invoke() != false &&
                (!renderer || HasTargetForeground(req.Hwnd));

            for (int attempt = 0; ; attempt++)
            {
                if (!TargetIsCurrent()) return res;
                probes++;

                IUIAutomationElement fromPoint = null;
                Trace("point element");
                try { fromPoint = Automation.ElementFromPoint(new tagPOINT { x = req.X, y = req.Y }); }
                catch (Exception ex) { log.AppendLine("FromPoint: " + ex.Message); }

                Trace("document type");
                documentLike |= fromPoint != null && IsDocumentLike(fromPoint);
                if (isBrowser && !isPdf)
                    isPdf = IsBrowserPdfContent(fromPoint, title);

                Trace("selection ranges");
                for (int source = 0; source < 2; source++)
                {
                    IUIAutomationElement el = fromPoint;
                    if (source == 1)
                    {
                        try { el = Automation.GetFocusedElement(); }
                        catch (Exception ex) { log.AppendLine("Focused: " + ex.Message); break; }
                    }
                    if (el == null) continue;
                    TryGetSelection(el, req.X, req.Y, out string text, out bool near,
                        out bool rectsKnown, out bool elementHadPattern, log);
                    hadPattern |= elementHadPattern;
                    if (string.IsNullOrWhiteSpace(text)) continue;

                    if (rectsKnown && !near)
                    {
                        staleSelection = true;
                        log.AppendLine("UIA selection bounds are away from the click");
                        continue;
                    }

                    selection = text;
                    selectionNear = near;
                    selectionHasBounds = rectsKnown;
                    break;
                }

                // A Chromium renderer may still be publishing its accessibility tree or
                // selection. Recheck the same click even if the first probe had no TextPattern.
                if (selection != null || (isBrowser && isPdf) || (!renderer && (!hadPattern || probes >= 3)) ||
                    (renderer && !coldRenderer && probes > ChromiumRetryDelaysMs.Length))
                    break;

                int remaining = retryBudgetMs - (int)sw.ElapsedMilliseconds;
                if (remaining <= 0) break;
                int delay = renderer ? ChromiumRetryDelaysMs[Math.Min(attempt, ChromiumRetryDelaysMs.Length - 1)] : 30;
                Thread.Sleep(Math.Min(remaining, delay));
            }

            if (!TargetIsCurrent()) return res;
            if (renderer && selection != null) _readyRenderer = req.Hwnd;

            res.TextSurfaceDetected = hadPattern || documentLike || isPdf;
            string mode = (_settings?.ClipboardFallback ?? "pdf-only").Trim().ToLowerInvariant();
            bool clipboardEnabled = !_clipboardSafeMode && mode != "off";
            bool verifyBrowserPdf = isBrowser && isPdf && clipboardEnabled;

            // A stale PDF range is a reason to use the viewer's copy command, not to skip it.
            bool tryClipboard = clipboardEnabled &&
                (verifyBrowserPdf || (selection == null && (isPdf || (mode == "always" && documentLike &&
                    !hadPattern && !staleSelection))));
            bool? restored = null;
            if (tryClipboard)
            {
                log.AppendLine(isPdf ? "PDF selection via viewer copy" : "selection via clipboard setting");
                res.Text = ClipboardFallback(req, log, out bool clipboardRestored);
                restored = clipboardRestored;
                if (res.HasText) res.Method = "clipboard";
            }

            // If copy was unavailable, a browser PDF range must at least have bounds at the click.
            if (!res.HasText && selection != null &&
                (!verifyBrowserPdf || (selectionHasBounds && HasTargetForeground(req.Hwnd))))
            {
                res.Text = selection;
                res.Method = "uia";
                res.NearClick = selectionNear;
                res.TextSurfaceDetected = true;
            }

            res.ElapsedMs = sw.ElapsedMilliseconds;
            res.Detail = log.ToString();
            string outcome = res.HasText ? " text='" + TextUtil.SafeShort(res.Text, 40) + "'" :
                " reason=" + (tryClipboard ? "clipboard-no-text" : staleSelection ? "stale-uia" :
                    hadPattern ? "text-pattern-empty" : documentLike || isPdf ? "fallback-not-allowed" : "no-text-surface");
            Log.Info("capture hwnd=" + req.Hwnd + " app=" + res.ProcessName + " method=" + res.Method +
                     " pdf=" + isPdf + " ms=" + res.ElapsedMs + " uiaProbes=" + probes + outcome +
                     (restored.HasValue ? " clipboardRestored=" + restored + " detail=" +
                         res.Detail.Trim().Replace(Environment.NewLine, " | ") : ""));
            return res;
        }

        private bool IsBrowserPdfContent(IUIAutomationElement element, string title)
        {
            // Browser PDF engines can expose a nested document inside a tab whose title and URL
            // contain no PDF filename. Check the document under the pointer, not the focused tab.
            for (int depth = 0; depth < 16 && element != null; depth++)
            {
                try
                {
                    int type = element.CurrentControlType;
                    if (type == UIA_ToolBarControlTypeId || type == UIA_EditControlTypeId ||
                        type == UIA_TabItemControlTypeId || type == UIA_MenuItemControlTypeId)
                        return false;

                    if (type == UIA_DocumentControlTypeId)
                    {
                        string value = element.GetCurrentPropertyValueEx(UIA_PropertyIds.UIA_ValueValuePropertyId, 1) as string;
                        if (Uri.TryCreate(value, UriKind.Absolute, out Uri uri))
                        {
                            if (uri.Scheme == "chrome-extension" && uri.Host == ChromiumPdfViewerHost)
                                return true;
                            if (uri.IsFile || uri.Scheme == "https" || uri.Scheme == "http")
                                return uri.AbsolutePath.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase);
                        }

                        if (string.Equals(element.CurrentName, "PDF Document", StringComparison.OrdinalIgnoreCase))
                            return true;
                    }
                }
                catch { break; }

                try { element = Automation.ControlViewWalker.GetParentElement(element); }
                catch { break; }
            }

            return PdfFileTitle.IsMatch(title ?? "");
        }

        private static bool IsDocumentLike(IUIAutomationElement el)
        {
            try
            {
                if (el.CurrentControlType == UIA_DocumentControlTypeId) return true;
                if ((el.CurrentName ?? "").Contains("PDF", StringComparison.OrdinalIgnoreCase)) return true;
                if ((el.CurrentClassName ?? "").Contains("PDF", StringComparison.OrdinalIgnoreCase)) return true;
            }
            catch { }
            return false;
        }

        private static string NormalizeProcess(string proc)
        {
            proc = (proc ?? "").Trim();
            if (proc.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                proc = proc.Substring(0, proc.Length - 4);
            return proc;
        }

        /// <summary>Copies the viewer's selection and restores the previous clipboard text formats.</summary>
        private static string ClipboardFallback(Request req, StringBuilder log, out bool restored)
        {
            restored = false;
            try
            {
                if (!Native.IsClipboardAvailable())
                {
                    log.AppendLine("clipboard busy; skipped copy");
                    return null;
                }

                using ClipboardSnapshot snapshot = ClipboardSnapshot.Take();
                if (!snapshot.Captured)
                {
                    log.AppendLine("clipboard snapshot has unsupported formats or could not be read; skipped copy");
                    return null;
                }

                string marker = AppPaths.ClipboardFallbackMarker;
                File.WriteAllText(marker, DateTime.UtcNow.ToString("o"));
                try
                {
                    // The mouse hook reports the second button-down. Some PDF viewers finish
                    // their selection on button-up, so don't send a key chord while it's held.
                    Stopwatch releaseWait = Stopwatch.StartNew();
                    while (releaseWait.ElapsedMilliseconds < 180 &&
                           (Native.IsDown(Native.VK_LBUTTON) || Native.AnyModifierDown()))
                        Thread.Sleep(15);

                    string text = null;
                    uint copySequence = 0;
                    try
                    {
                        if (!CanCopySelection(req, snapshot.Sequence, log)) return null;

                        if (!Native.SendCtrlC())
                        {
                            log.AppendLine("Ctrl+C input rejected");
                            return null;
                        }

                        Stopwatch copyWait = Stopwatch.StartNew();
                        do
                        {
                            Thread.Sleep(25);
                            if (Native.GetClipboardSequenceNumber() != snapshot.Sequence &&
                                ClipboardCompat.TryGetText(req.Hwnd, out text, out copySequence) &&
                                copySequence != snapshot.Sequence && !string.IsNullOrWhiteSpace(text))
                                return text;
                        } while (copyWait.ElapsedMilliseconds < 500);
                        log.AppendLine("viewer copy produced no text");
                        return null;
                    }
                    finally
                    {
                        if (copySequence != 0 && copySequence != snapshot.Sequence)
                        {
                            restored = snapshot.Restore(copySequence);
                            if (!restored) log.AppendLine("clipboard restore skipped or failed");
                        }
                    }
                }
                finally
                {
                    try { File.Delete(marker); }
                    catch (Exception ex) { log.AppendLine("clipboard marker cleanup failed: " + ex.Message); }
                }
            }
            catch (Exception ex)
            {
                log.AppendLine("clipboard copy failed: " + ex.Message);
                return null;
            }
        }

        private static bool CanCopySelection(Request req, uint clipboardSequence, StringBuilder log)
        {
            if (!HasTargetForeground(req.Hwnd))
            {
                log.AppendLine("foreground changed; skipped copy");
                return false;
            }

            if (req.IsCurrent?.Invoke() == false || Native.IsDown(Native.VK_LBUTTON) || Native.AnyModifierDown())
            {
                log.AppendLine("input still in progress; skipped copy");
                return false;
            }

            if (Native.GetClipboardSequenceNumber() != clipboardSequence)
            {
                log.AppendLine("clipboard changed after snapshot; skipped copy");
                return false;
            }

            return true;
        }

        private static bool HasTargetForeground(IntPtr hwnd)
        {
            IntPtr foreground = Native.GetForegroundWindow();
            return foreground != IntPtr.Zero &&
                (foreground == hwnd || foreground == Native.GetAncestor(hwnd, 2));
        }

        private void TryGetSelection(IUIAutomationElement start, int x, int y, out string text,
            out bool near, out bool rectsKnown, out bool hadPattern, StringBuilder log)
        {
            text = null;
            near = true;
            hadPattern = false;
            rectsKnown = false;
            IUIAutomationElement cur = start;
            for (int depth = 0; depth < 10 && cur != null; depth++)
            {
                try
                {
                    if (cur.GetCurrentPattern(UIA_PatternIds.UIA_TextPatternId) is IUIAutomationTextPattern tp)
                    {
                        hadPattern = true;
                        Trace("GetSelection");
                        var ranges = tp.GetSelection();
                        var sb = new StringBuilder();
                        int count = ranges?.Length ?? 0;
                        for (int i = 0; i < count; i++)
                        {
                            var range = ranges.GetElement(i);
                            if (range == null) continue;
                            Trace("GetText");
                            string part = range.GetText(MaxRangeChars - sb.Length);
                            sb.Append(part);
                            if (sb.Length >= MaxRangeChars)
                            {
                                log.AppendLine("UIA range exceeds the word lookup limit");
                                return;
                            }
                            if (!string.IsNullOrWhiteSpace(part))
                            {
                                Trace("GetBoundingRectangles");
                                try
                                {
                                    double[] bounds = range.GetBoundingRectangles();
                                    for (int b = 0; bounds != null && b + 3 < bounds.Length; b += 4)
                                    {
                                        if (bounds[b + 2] <= 0 || bounds[b + 3] <= 0) continue;
                                        if (!rectsKnown) near = false;
                                        rectsKnown = true;
                                        var rect = new System.Windows.Rect(bounds[b], bounds[b + 1], bounds[b + 2], bounds[b + 3]);
                                        near |= Distance(rect, x, y) <= 16;
                                    }
                                }
                                catch { }
                            }
                        }
                        string t = sb.ToString();
                        if (!string.IsNullOrWhiteSpace(t))
                        {
                            text = t;
                            return;
                        }
                        log.AppendLine("TextPattern found but selection empty");
                        break;
                    }
                }
                catch (Exception ex)
                {
                    log.AppendLine("TextPattern error: " + ex.Message);
                }
                try { cur = Automation.ControlViewWalker.GetParentElement(cur); }
                catch { break; }
            }
        }

        private static double Distance(System.Windows.Rect r, int x, int y)
        {
            double dx = 0, dy = 0;
            if (x < r.Left) dx = r.Left - x; else if (x > r.Right) dx = x - r.Right;
            if (y < r.Top) dy = r.Top - y; else if (y > r.Bottom) dy = y - r.Bottom;
            return Math.Sqrt(dx * dx + dy * dy);
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            try { _queue.CompleteAdding(); } catch { }
            try { _thread.Join(500); } catch { }
        }

        /// <summary>Test helper: capture whatever is selected right now in the foreground window.</summary>
        public CaptureResult CaptureAtCursor()
        {
            Native.GetCursorPos(out Native.POINT p);
            IntPtr hwnd = Native.GetForegroundWindow();
            if (hwnd == IntPtr.Zero) hwnd = Native.WindowFromPoint(p);
            return CaptureAsync(hwnd, p.X, p.Y).GetAwaiter().GetResult();
        }
    }

    /// <summary>Outcome of one capture attempt, including the diagnostic detail log.</summary>
    public sealed class CaptureResult
    {
        public string Text { get; set; }

        public string Method { get; set; } = "none";

        public bool HasText => !string.IsNullOrWhiteSpace(Text);

        public string ProcessName { get; set; } = "";

        public string WindowTitle { get; set; } = "";

        public long ElapsedMs { get; set; }

        public string Detail { get; set; } = "";

        public bool NearClick { get; set; } = true;

        public int X { get; set; }

        public int Y { get; set; }

        public bool TextSurfaceDetected { get; set; }
    }
}
