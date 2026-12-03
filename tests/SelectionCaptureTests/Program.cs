using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Windows;
using Interop.UIAutomationClient;
using System.Linq;
using WordLens.Core;

int failures = 0;
string temp = Path.Combine(AppContext.BaseDirectory, "capture-data-" + Guid.NewGuid().ToString("N"));
const string ChromiumRenderer = "Chrome_RenderWidgetHostHWND";
const string ChatTitle = "Synthetic document";
Directory.CreateDirectory(temp);
AppPaths.ClipboardFallbackMarker = Path.Combine(temp, "clipboard-fallback.pending");
try
{
    Test("Cold Chromium renderer publishes its TextPattern during the first click", null,
        "telescope", "uia", 0, process: "ChatGPT", title: ChatTitle, className: ChromiumRenderer,
        arrange: () => IUIAutomationElement.PointLookup = probe =>
            probe < 3 ? TextSurface(null) : TextSurface("telescope"),
        verifyProbes: probes => probes == 3);
    Test("Cold Chromium renderer populates initially empty TextPattern during the first click", null,
        "telescope", "uia", 0, process: "ChatGPT", title: ChatTitle, className: ChromiumRenderer,
        arrange: () => IUIAutomationElement.PointLookup = probe =>
            TextSurface(probe < 4 ? "" : "telescope"),
        verifyProbes: probes => probes == 4);
    Test("Warm Chromium renderer returns a word in one probe", TextSurface("telescope"),
        "telescope", "uia", 0, process: "ChatGPT", title: ChatTitle, className: ChromiumRenderer,
        verifyProbes: probes => probes == 1);
    Test("Chromium without TextPattern stops retrying and never copies", TextSurface(null),
        null, "none", 0, process: "ChatGPT", title: ChatTitle, className: ChromiumRenderer,
        verifyProbes: probes => probes >= 2, verifyDuration: ms => ms < 3600);
    var readiness = new Stopwatch();
    Test("One cold double-click survives a renderer that publishes TextPattern after 1150 ms", null,
        "telescope", "uia", 0, process: "desktopreader", title: ChatTitle, className: ChromiumRenderer,
        arrange: () => IUIAutomationElement.PointLookup = probe =>
        {
            readiness.Start();
            return TextSurface(readiness.ElapsedMilliseconds >= 1150 ? "telescope" : null);
        }, verifyDuration: ms => ms >= 1150 && ms < 3600);
    Test("One gesture still succeeds when the provider publishes the word 1774 ms later", null,
        "telescope", "uia", 0, process: "desktopreader", title: ChatTitle, className: ChromiumRenderer,
        arrange: () =>
        {
            readiness.Reset();
            IUIAutomationElement.PointLookup = probe =>
            {
                readiness.Start();
                return TextSurface(readiness.ElapsedMilliseconds >= 1774 ? "telescope" : "");
            };
        }, verifyDuration: ms => ms >= 1774 && ms < 3600);
    Test("A held second press produces the selection on release without another gesture", null,
        "telescope", "uia", 0, process: "desktopreader", title: ChatTitle, className: ChromiumRenderer,
        arrange: () =>
        {
            Native.MouseRelease = Stopwatch.GetTimestamp() + Stopwatch.Frequency * 7 / 10;
            IUIAutomationElement.PointLookup = probe => TextSurface(Native.IsDown(Native.VK_LBUTTON) ? "" : "telescope");
        }, verifyDuration: ms => ms < 3600);
    Test("A later selection is ignored when a cold capture loses foreground", null,
        null, "none", 0, process: "desktopreader", title: ChatTitle, className: ChromiumRenderer,
        arrange: () =>
        {
            readiness.Restart();
            IUIAutomationElement.PointLookup = probe =>
            {
                if (readiness.ElapsedMilliseconds < 600) return TextSurface(null);
                Native.Foreground = new IntPtr(2);
                return TextSurface("foreign");
            };
        }, verifyDuration: ms => ms >= 600 && ms < 1500);
    Test("Superseding input cancels the same cold gesture without exhausting its deadline", null,
        null, "none", 0, process: "desktopreader", title: ChatTitle, className: ChromiumRenderer,
        arrange: () => { readiness.Restart(); IUIAutomationElement.PointLookup = probe => TextSurface(null); },
        isCurrent: () => readiness.ElapsedMilliseconds < 600,
        verifyDuration: ms => ms >= 600 && ms < 1500);
#if !BEFORE_FIX
    TestPreparation();
    TestWarmMiss();
#endif
    Test("Chromium foreground change cancels retry even with a new readable selection", null,
        null, "none", 0, process: "ChatGPT", title: ChatTitle, className: ChromiumRenderer,
        arrange: () => IUIAutomationElement.PointLookup = probe =>
        {
            if (probe > 1) return TextSurface("foreign");
            Native.Foreground = new IntPtr(2);
            return TextSurface("");
        },
        verifyProbes: probes => probes == 1);
    Test("Superseded Chromium request stops before it reads the next selection", null,
        null, "none", 0, process: "ChatGPT", title: ChatTitle, className: ChromiumRenderer,
        arrange: () => IUIAutomationElement.PointLookup = probe =>
            TextSurface(probe == 1 ? "" : "superseded"),
        isCurrent: () => IUIAutomationElement.ProbeCount == 0,
        verifyProbes: probes => probes == 1);
    Test("Ordinary UIA no-pattern miss is still immediate", TextSurface(null),
        null, "none", 0, process: "notepad", title: "Synthetic editor", className: "Edit",
        verifyProbes: probes => probes == 1);

    Test("PDF with truncated UIA selection", Pdf("anuary", Near()), "January", "clipboard", 1,
        className: ChromiumRenderer, verifyProbes: probes => probes == 1);
    Test("PDF without a filename, stale UIA bounds", Pdf("previous", Far()), "January", "clipboard", 1,
        title: "Lecture slides");
    Test("PDF extension document, empty UIA selection", new IUIAutomationElement
        {
            Type = UIA_ControlTypeIds.UIA_DocumentControlTypeId, Name = "Lecture slides",
            Value = "chrome-extension://mhjfbmdgcfjbbpaeojofohoefgiehjai/edge_pdf/index.html",
            Text = ""
        }, "January", "clipboard", 1, title: "Lecture slides");
    Test("Edge PDF toolbar", new IUIAutomationElement
        {
            Type = UIA_ControlTypeIds.UIA_EditControlTypeId,
            Parent = Pdf(null, Near())
        }, null, "none", 0);
    Test("HTML with a PDF-related title", new IUIAutomationElement
        {
            Type = UIA_ControlTypeIds.UIA_DocumentControlTypeId, Value = "https://example.test/articles/pdf",
            Text = "passive", Bounds = Near()
        }, "passive", "uia", 0, title: "A PDF guide");
    Test("Stale selection in normal browser document", new IUIAutomationElement
        {
            Type = UIA_ControlTypeIds.UIA_DocumentControlTypeId, Value = "https://example.test/articles/pdf",
            Text = "previous", Bounds = Far()
        }, null, "none", 0, title: "Download manual.pdf");
    Test("Dedicated PDF reader with stale bounds", Pdf("previous", Far()), "January", "clipboard", 1,
        process: "SumatraPDF", title: "Lecture slides");
    Test("PDF title alone does not classify an HTML document", new IUIAutomationElement
        {
            Type = UIA_ControlTypeIds.UIA_DocumentControlTypeId, Name = "PDF Document", Value = "https://example.test/manual",
            Text = "passive", Bounds = Near()
        }, "passive", "uia", 0, title: "PDF Document");
    Test("Copy waits for mouse-up", Pdf("anuary", Near()), "January", "clipboard", 1,
        arrange: () => Native.MouseRelease = Stopwatch.GetTimestamp() + Stopwatch.Frequency / 9);
    Test("An empty clipboard returns to empty", Pdf("anuary", Near()), "January", "clipboard", 1,
        arrange: () => Native.ClipboardText = null, expectedClipboard: null);
    Test("Browser text and its HTML are restored after PDF selection", Pdf("anuary", Near()),
        "January", "clipboard", 1, arrange: () => Native.ClipboardHtml = "<b>original text</b>",
        expectedHtml: "<b>original text</b>");
    Test("Normal app still uses UIA", new IUIAutomationElement
        {
            Type = UIA_ControlTypeIds.UIA_EditControlTypeId, Text = "passive", Bounds = Near()
        }, "passive", "uia", 0, process: "notepad");
    Test("PDF with copy disabled", Pdf("January", Near()), "January", "uia", 0, mode: "off");
    Test("PDF blank click does not overwrite the clipboard", Pdf("previous", Far()),
        null, "none", 1, arrange: () => Native.CopiedText = null, expectedWrites: 0);
    Test("New clipboard entry is preserved", Pdf("previous", Far()), null, "none", 1,
        arrange: () => Native.CopyFromOtherApp = true, expectedClipboard: "new user text", expectedWrites: 0);
    Test("Existing non-text clipboard content is preserved", Pdf("previous", Far()),
        null, "none", 0, arrange: () => { Native.ClipboardText = null; Native.HasNonTextClipboard = true; },
        expectedClipboard: null, expectedWrites: 0);
    Test("Unsupported clipboard content with text is also preserved", Pdf("previous", Far()),
        null, "none", 0, arrange: () => Native.HasNonTextClipboard = true, expectedWrites: 0);
    Test("Foreground change prevents copy", Pdf("previous", Far()), null, "none", 0,
        arrange: () => Native.Foreground = new IntPtr(2), expectedWrites: 0);
    Test("Viewer's own partial copy is kept verbatim", Pdf("January", Near()), "anuary", "clipboard", 1,
        arrange: () => Native.CopiedText = "anuary");
}
finally
{
    File.Delete(AppPaths.ClipboardFallbackMarker);
    Directory.Delete(temp);
}
return failures == 0 ? 0 : 1;

static Rect[] Near() => new[] { new Rect(30, 30, 40, 20) };
static Rect[] Far() => new[] { new Rect(300, 300, 40, 20) };
static IUIAutomationElement TextSurface(string text) => new()
{
    Type = UIA_ControlTypeIds.UIA_TextControlTypeId, Text = text, Bounds = Near()
};

static IUIAutomationElement Pdf(string text, Rect[] bounds) => new()
{
    Type = UIA_ControlTypeIds.UIA_TextControlTypeId, Text = text, Bounds = bounds,
    Parent = new() { Type = UIA_ControlTypeIds.UIA_DocumentControlTypeId, Name = "PDF Document" }
};

#if !BEFORE_FIX
void TestPreparation()
{
    Native.Reset("desktopreader", ChatTitle, ChromiumRenderer);
    IUIAutomationElement.Reset(null);
    using var reached = new ManualResetEventSlim();
    int selected = 0;
    IUIAutomationElement.PointLookup = probe =>
    {
        reached.Set();
        return TextSurface(Volatile.Read(ref selected) == 0 ? "old" : "telescope");
    };
    using var capture = new SelectionCapture(new AppSettings());
    capture.PrepareForClick(new IntPtr(1), 40, 40);
    bool primed = reached.Wait(1000);
    Volatile.Write(ref selected, 1);
    CaptureResult result = capture.CaptureAsync(new IntPtr(1), 40, 40).GetAwaiter().GetResult();
    bool pass = primed && result.Text == "telescope" && result.Method == "uia" &&
        IUIAutomationTextPattern.Reads == 1 && Native.CopyRequests == 0 && Native.RestoreWrites == 0;
    if (!pass) failures++;
    Console.WriteLine((pass ? "[PASS] " : "[FAIL] ") +
        "First physical press prepares the provider without reading a selection; double-click reads it once" +
        " primed=" + primed + " selectionReads=" + IUIAutomationTextPattern.Reads);
}

void TestWarmMiss()
{
    Native.Reset("desktopreader", ChatTitle, ChromiumRenderer);
    IUIAutomationElement.Reset(TextSurface("telescope"));
    using var capture = new SelectionCapture(new AppSettings());
    CaptureResult first = capture.CaptureAsync(new IntPtr(1), 40, 40).GetAwaiter().GetResult();
    IUIAutomationElement.Reset(TextSurface(null));
    var elapsed = Stopwatch.StartNew();
    CaptureResult next = capture.CaptureAsync(new IntPtr(1), 40, 40).GetAwaiter().GetResult();
    bool pass = first.Text == "telescope" && !next.HasText && Native.CopyRequests == 0 &&
        IUIAutomationElement.ProbeCount <= 5 && elapsed.ElapsedMilliseconds < 950;
    if (!pass) failures++;
    Console.WriteLine((pass ? "[PASS] " : "[FAIL] ") +
        "A later empty double-click in a previously successful renderer uses the short deadline" +
        " probes=" + IUIAutomationElement.ProbeCount + " ms=" + elapsed.ElapsedMilliseconds);
}
#endif

void Test(string name, IUIAutomationElement surface, string text, string method, int copies,
    string process = "msedge", string title = "sample.pdf - Browser", string mode = "pdf-only",
    Action arrange = null, string expectedClipboard = "original text", int? expectedWrites = null,
    string className = "", Func<int, bool> verifyProbes = null, Func<bool> isCurrent = null,
    string expectedHtml = null, Func<long, bool> verifyDuration = null)
{
    Native.Reset(process, title, className);
    IUIAutomationElement.Reset(surface);
    arrange?.Invoke();
    using var capture = new SelectionCapture(new AppSettings { ClipboardFallback = mode });
    var elapsed = Stopwatch.StartNew();
    CaptureResult result = capture.CaptureAsync(new IntPtr(1), 40, 40, isCurrent).GetAwaiter().GetResult();
    elapsed.Stop();
    int writes = expectedWrites ?? (copies == 1 ? 1 : 0);
    bool pass = result.Text == text && result.Method == method && Native.CopyRequests == copies &&
        Native.ClipboardText == expectedClipboard && Native.ClipboardHtml == expectedHtml &&
        Native.RestoreWrites == writes &&
        !File.Exists(AppPaths.ClipboardFallbackMarker) &&
        (verifyProbes?.Invoke(IUIAutomationElement.ProbeCount) ?? true) &&
        (verifyDuration?.Invoke(elapsed.ElapsedMilliseconds) ?? true) &&
        (!name.Contains("clipboard content") || Native.HasNonTextClipboard);
    if (!pass) failures++;
    Console.WriteLine((pass ? "[PASS] " : "[FAIL] ") + name + " => " + result.Method +
        " text=" + (result.Text ?? "<none>") + " probes=" + IUIAutomationElement.ProbeCount +
        " copy=" + Native.CopyRequests + " restore=" + Native.RestoreWrites + " ms=" + elapsed.ElapsedMilliseconds);
}

namespace WordLens.Core
{
    public sealed class AppSettings { public string ClipboardFallback { get; set; } = "pdf-only"; }
    public static class AppPaths { public static string ClipboardFallbackMarker { get; set; } }
    public static class Log
    {
        public static void Info(string message) { }
        public static void Warn(string message) { }
        public static void Error(string message, Exception error) => Console.Error.WriteLine(message + " " + error);
    }
    public static class TextUtil { public static string SafeShort(string text, int max) => text; }
    public static class Native
    {
        public const int VK_LBUTTON = 1;
        internal static string Process, Title, WindowClass, CopiedText, ClipboardText, ClipboardHtml;
        internal static bool CopyFromOtherApp, HasNonTextClipboard;
        internal static int CopyRequests, RestoreWrites;
        internal static uint Sequence;
        internal static long MouseRelease;
        internal static IntPtr Foreground;
        internal static void Reset(string process, string title, string className)
        {
            Process = process;
            Title = title;
            WindowClass = className;
            CopyRequests = RestoreWrites = 0;
            CopyFromOtherApp = HasNonTextClipboard = false;
            ClipboardText = "original text";
            ClipboardHtml = null;
            CopiedText = "January";
            Sequence = 1;
            MouseRelease = 0;
            Foreground = new IntPtr(1);
        }
        public static string TitleOf(IntPtr hwnd) => Title;
        public static string ClassOf(IntPtr hwnd) => WindowClass;
        public static IntPtr GetAncestor(IntPtr hwnd, int flag) => hwnd;
        public static string ProcessNameOf(IntPtr hwnd) => Process;
        public static bool IsClipboardAvailable() => true;
        public static bool SendCtrlC()
        {
            CopyRequests++;
            if (IsDown(VK_LBUTTON)) return false;
            if (CopiedText != null)
            {
                Sequence++;
                ClipboardText = CopyFromOtherApp ? "new user text" : CopiedText;
                ClipboardHtml = null;
            }
            return true;
        }
        public static uint GetClipboardSequenceNumber() => Sequence;
        public static IntPtr GetForegroundWindow() => Foreground;
        public static bool IsDown(int key) => Stopwatch.GetTimestamp() < MouseRelease;
        public static bool AnyModifierDown() => false;
        public struct POINT { public int X, Y; }
        public static void GetCursorPos(out POINT p) => p = default;
        public static IntPtr WindowFromPoint(POINT p) => Foreground;
    }
    internal static class ClipboardCompat
    {
        public static PreparedWrite CaptureSnapshot(out uint sequence)
        {
            sequence = Native.Sequence;
            return Native.HasNonTextClipboard ? null : new PreparedWrite(Native.ClipboardText, Native.ClipboardHtml);
        }
        public static bool TryGetText(IntPtr source, out string text, out uint sequence)
        {
            text = Native.CopyFromOtherApp ? null : Native.ClipboardText;
            sequence = Native.CopyFromOtherApp ? 0 : Native.Sequence;
            return text != null;
        }
        public sealed class PreparedWrite(string text, string html) : IDisposable
        {
            public bool Write(uint? expectedSequence, int attempts)
            {
                if (expectedSequence.HasValue && expectedSequence.Value != Native.Sequence) return false;
                Native.Sequence++;
                Native.RestoreWrites++;
                Native.ClipboardText = text;
                Native.ClipboardHtml = html;
                Native.HasNonTextClipboard = false;
                return true;
            }
            public void Dispose() { }
        }
    }
}

namespace System.Windows
{
    public readonly record struct Point(double X, double Y);
    public readonly record struct Rect(double Left, double Top, double Width, double Height)
    {
        public double Right => Left + Width;
        public double Bottom => Top + Height;
        public bool Contains(double x, double y) => x >= Left && x <= Right && y >= Top && y <= Bottom;
    }
}

namespace Interop.UIAutomationClient
{
    public static class UIA_ControlTypeIds
    {
        public const int UIA_DocumentControlTypeId = 50030, UIA_EditControlTypeId = 50004,
            UIA_MenuItemControlTypeId = 50011, UIA_TabItemControlTypeId = 50019,
            UIA_TextControlTypeId = 50020, UIA_ToolBarControlTypeId = 50021;
    }
    public static class UIA_PatternIds { public const int UIA_TextPatternId = 10014; }
    public static class UIA_PropertyIds { public const int UIA_ValueValuePropertyId = 30045; }
    public struct tagPOINT { public int x, y; }
    public interface IUIAutomation
    {
        IUIAutomationElement GetRootElement();
        IUIAutomationElement GetFocusedElement();
        IUIAutomationElement ElementFromPoint(tagPOINT point);
        IUIAutomationTreeWalker ControlViewWalker { get; }
    }
    public sealed class CUIAutomation8 : IUIAutomation
    {
        public IUIAutomationElement GetRootElement() => new();
        public IUIAutomationElement GetFocusedElement() => null;
        public IUIAutomationElement ElementFromPoint(tagPOINT point) => IUIAutomationElement.FromPoint();
        public IUIAutomationTreeWalker ControlViewWalker { get; } = new();
    }
    public sealed class IUIAutomationElement
    {
        private static IUIAutomationElement _pointElement;
        public static Func<int, IUIAutomationElement> PointLookup;
        public static int ProbeCount { get; private set; }

        public static void Reset(IUIAutomationElement pointElement)
        {
            _pointElement = pointElement;
            PointLookup = null;
            ProbeCount = 0;
            IUIAutomationTextPattern.Reads = 0;
        }

        public static IUIAutomationElement FromPoint()
        {
            ProbeCount++;
            return PointLookup == null ? _pointElement : PointLookup(ProbeCount);
        }

        public IUIAutomationElement Parent;
        public string Name = "", ClassName = "", Text, Value;
        public Rect[] Bounds = Array.Empty<Rect>();
        public int Type;
        public int CurrentControlType => Type;
        public string CurrentName => Name;
        public string CurrentClassName => ClassName;
        public object GetCurrentPropertyValueEx(int property, int ignoreDefaultValue) =>
            property == UIA_PropertyIds.UIA_ValueValuePropertyId ? Value : null;
        public object GetCurrentPattern(int pattern) =>
            pattern == UIA_PatternIds.UIA_TextPatternId && Text != null ? new IUIAutomationTextPattern(Text, Bounds) : null;
    }

    public sealed class IUIAutomationTreeWalker
    {
        public IUIAutomationElement GetParentElement(IUIAutomationElement element) => element.Parent;
    }
    public sealed class IUIAutomationTextPattern(string text, Rect[] bounds)
    {
        public static int Reads;
        public IUIAutomationTextRangeArray GetSelection()
        {
            Interlocked.Increment(ref Reads);
            return new IUIAutomationTextRangeArray(new IUIAutomationTextRange(text, bounds));
        }
    }
    public sealed class IUIAutomationTextRangeArray(IUIAutomationTextRange range)
    {
        public int Length => 1;
        public IUIAutomationTextRange GetElement(int index) => index == 0 ? range : throw new ArgumentOutOfRangeException();
    }
    public sealed record IUIAutomationTextRange(string Text, Rect[] Bounds)
    {
        public string GetText(int length) => length < 0 || length >= Text.Length ? Text : Text[..length];
        public double[] GetBoundingRectangles() =>
            Bounds.SelectMany(rect => new[] { rect.Left, rect.Top, rect.Width, rect.Height }).ToArray();
    }
}
