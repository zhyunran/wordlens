#nullable enable
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using WordLens.Core;

internal static class Program
{
    private const int UserObjectFlags = 1;
    private const int UserObjectName = 2;
    private const int WindowStationVisible = 1;
    private const uint WindowStationClipboardDesktopAccess = 0x002E;
    private const uint CreateWindowStationOnly = 1;
    private const uint DesktopCreateAndRead = 0x0083;
    private const uint WindowPopup = 0x80000000;
    private const uint UnicodeText = 13;
    private const string PrivateDesktopName = "ClipboardTestDesktop";
    private const uint MoveableAndZeroed = 0x0042;
    private static nint station;
    private static nint desktop;
    private static nint owner;
    private static string stationName = "";
    private static bool isolated;

    private static int Main(string[] args)
    {
        // A main STA may already own COM's hidden message window. Windows only lets
        // a thread with no existing windows or hooks attach to a different desktop.
        int result = 2;
        var worker = new Thread(() => result = Run(args));
        worker.SetApartmentState(ApartmentState.MTA);
        worker.Start();
        worker.Join();
        return result;
    }

    private static int Run(string[] args)
    {
        try
        {
            bool disposableCi = args.Contains("--disposable-ci");
            if (disposableCi) VerifyHostedWindowsRunner();
            EnterPrivateClipboard(disposableCi);
        }
        catch (Exception error)
        {
            Console.Error.WriteLine("ISOLATION UNAVAILABLE: " + error.Message);
            if (error is Win32Exception nativeError)
                Console.Error.WriteLine($"Win32 error {nativeError.NativeErrorCode}: {new Win32Exception(nativeError.NativeErrorCode).Message}");
            return 2;
        }
#if ISOLATION_ONLY
        return 0;
#else
        if (args.Contains("--probe")) return 0;

        var cases = new (string Name, Action Run)[]
        {
            ("text, HTML, RTF and Chromium URL bytes are restored", RestoreRawFormats),
            ("initially empty clipboard is restored", RestoreEmpty),
            ("a newer clipboard sequence is never overwritten", KeepNewerClipboard),
            ("an unsupported format is refused without mutation", RejectUnsupportedFormat),
            ("manual TrySetText still works", ManualCopy)
        };
        int failures = 0;
        foreach (var test in cases)
        {
            try
            {
                RequireIsolation();
                test.Run();
                Console.WriteLine("[PASS] " + test.Name);
            }
            catch (Exception error)
            {
                failures++;
                Console.WriteLine("[FAIL] " + test.Name + " | " + error.Message);
            }
        }
        Console.WriteLine("RESULT: " + (cases.Length - failures) + "/" + cases.Length);
        return failures == 0 ? 0 : 1;
#endif
    }

    private static void VerifyHostedWindowsRunner()
    {
        if (Environment.GetEnvironmentVariable("GITHUB_ACTIONS") != "true" ||
            Environment.GetEnvironmentVariable("RUNNER_ENVIRONMENT") != "github-hosted" ||
            Environment.GetEnvironmentVariable("RUNNER_OS") != "Windows" ||
            !OperatingSystem.IsWindows())
            throw new InvalidOperationException("--disposable-ci requires a GitHub-hosted Windows runner.");

        using var identity = WindowsIdentity.GetCurrent();
        if (!new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator))
            throw new InvalidOperationException("The hosted runner must be able to create a private named window station.");
    }

    private static void EnterPrivateClipboard(bool disposableCi)
    {
        nint originalStation = GetProcessWindowStation();
        Check(originalStation != 0, "get original window station");
        string originalName = ObjectName(originalStation);
        uint originalSequence = Native.GetClipboardSequenceNumber();

        // Administrators can name a new station. The local probe uses the logon-session-derived name.
        string? requestedName = disposableCi ? "WordLens_ClipboardTest_" + Guid.NewGuid().ToString("N") : null;
        station = CreateWindowStationW(requestedName, CreateWindowStationOnly, WindowStationClipboardDesktopAccess, 0);
        Check(station != 0, "create a distinct window station");
        Check(station != originalStation, "created station handle differs from original");
        stationName = ObjectName(station);
        Check(requestedName == null || stationName == requestedName, "verify requested private station name");
        Check(!string.Equals(stationName, originalName, StringComparison.OrdinalIgnoreCase) &&
            (Flags(station) & WindowStationVisible) == 0, "private station identity and non-visible state");
        Check(SetProcessWindowStation(station), "attach test process to private station");
        Check(GetProcessWindowStation() == station, "verify process station handle");
        Check(ObjectName(GetProcessWindowStation()) != originalName, "verify station name differs from original");

        desktop = CreateDesktopW(PrivateDesktopName, null, 0, 0, DesktopCreateAndRead, 0);
        Check(desktop != 0, "create private desktop");
        Check(SetThreadDesktop(desktop), "attach test thread to private desktop");
        Check(GetThreadDesktop(GetCurrentThreadId()) == desktop, "verify thread desktop handle");
        Check(ObjectName(desktop) == PrivateDesktopName, "verify private desktop name");

        uint privateSequence = Native.GetClipboardSequenceNumber();
        // A fresh hosted VM may have the same initial sequence on both stations.
        // The unique station name and CWF_CREATE_ONLY establish station separation in that case.
        Check(disposableCi || privateSequence != originalSequence, "verify distinct initial clipboard sequence");
        Check(GetClipboardOwner() == 0, "private clipboard has no owner");
        owner = CreateWindowExW(0, "STATIC", "WordLens isolated clipboard owner", WindowPopup,
            0, 0, 1, 1, 0, 0, 0, 0);
        Check(owner != 0, "create hidden owner on private desktop");
        Check(OpenClipboard(owner), "open private clipboard for empty check");
        try
        {
            uint firstFormat = EnumClipboardFormats(0);
            Check(firstFormat == 0 && Marshal.GetLastPInvokeError() == 0, "private clipboard is initially empty");
        }
        finally { Check(CloseClipboard(), "close empty probe"); }
        Check(Native.GetClipboardSequenceNumber() == privateSequence, "probing did not alter clipboard sequence");
        isolated = true;
        RequireIsolation();
        Console.WriteLine($"ISOLATION PASS: {stationName} is non-interactive; private clipboard was empty, sequence {privateSequence}; original station sequence {originalSequence}.");
    }

    private static void RequireIsolation()
    {
        Check(isolated && GetProcessWindowStation() == station &&
            GetThreadDesktop(GetCurrentThreadId()) == desktop &&
            ObjectName(station) == stationName && (Flags(station) & WindowStationVisible) == 0, "verify isolated non-interactive station");
    }

    private static string ObjectName(nint handle)
    {
        var data = new StringBuilder(256);
        Check(GetUserObjectInformationName(handle, UserObjectName, data, 512, out _), "read object name");
        return data.ToString();
    }

    private static int Flags(nint handle)
    {
        Check(GetUserObjectInformationFlags(handle, UserObjectFlags, out var flags, 12, out _), "read station flags");
        return flags.Flags;
    }

#if !ISOLATION_ONLY
    private static void RestoreRawFormats()
    {
        uint html = Format("HTML Format");
        uint rtf = Format("Rich Text Format");
        uint url = Format("Chromium internal source URL");
        var formats = new[]
        {
            (html, Encoding.UTF8.GetBytes("<html><body>synthetic clipboard content</body></html>\0")),
            (rtf, Encoding.ASCII.GetBytes(@"{\rtf1\ansi synthetic clipboard content}" + "\0")),
            (url, Encoding.UTF8.GetBytes("https://example.test/synthetic-clipboard\0"))
        };
        var original = new[] { (UnicodeText, TextBytes("original Ω 中文")) }.Concat(formats).ToArray();
        Put(original);
        var expected = original.Select(item => (item.Item1, Read(item.Item1))).ToArray();
        uint before = Native.GetClipboardSequenceNumber();
        using var snapshot = ClipboardSnapshot.Take();
        Check(snapshot.Captured, "capture known text formats");
        Check(snapshot.Sequence == Native.GetClipboardSequenceNumber() && snapshot.Sequence >= before, "capture current sequence");
        Put((UnicodeText, TextBytes("selected text")));
        uint replacement = Native.GetClipboardSequenceNumber();
        Check(replacement != snapshot.Sequence, "isolated replacement changed sequence");
        RequireIsolation();
        Check(snapshot.Restore(replacement), "restore known formats");
        foreach (var item in expected)
            Check(Read(item.Item1).SequenceEqual(item.Item2), "restore identical raw bytes for format " + item.Item1);
    }

    private static void RestoreEmpty()
    {
        Put((UnicodeText, TextBytes("prior seed")));
        Put();
        using var snapshot = ClipboardSnapshot.Take();
        Check(snapshot.Captured, "capture empty clipboard");
        Put((UnicodeText, TextBytes("temporary selected text")));
        RequireIsolation();
        Check(snapshot.Restore(Native.GetClipboardSequenceNumber()), "restore empty clipboard");
        Check(FormatCount() == 0, "restored clipboard has no formats");
    }

    private static void KeepNewerClipboard()
    {
        Put((UnicodeText, TextBytes("original")));
        using var snapshot = ClipboardSnapshot.Take();
        Check(snapshot.Captured, "capture current clipboard");
        Put((UnicodeText, TextBytes("temporary selected text")));
        uint expectedSequence = Native.GetClipboardSequenceNumber();
        Put((UnicodeText, TextBytes("new user copy")));
        uint newerSequence = Native.GetClipboardSequenceNumber();
        RequireIsolation();
        Check(!snapshot.Restore(expectedSequence), "refuse stale restore");
        Check(Native.GetClipboardSequenceNumber() == newerSequence, "refused restore left sequence alone");
        Check(ReadText() == "new user copy", "retain new content");
    }

    private static void RejectUnsupportedFormat()
    {
        uint unknown = Format("WordLens synthetic unknown clipboard format");
        Put((UnicodeText, TextBytes("plain coexistence")), (unknown, new byte[] { 0x12, 0x00, 0x34, 0x99 }));
        byte[] raw = Read(unknown);
        uint sequence = Native.GetClipboardSequenceNumber();
        using var snapshot = ClipboardSnapshot.Take();
        Check(!snapshot.Captured, "refuse unknown format");
        Check(Native.GetClipboardSequenceNumber() == sequence, "leave sequence intact");
        Check(ReadText() == "plain coexistence" && Read(unknown).SequenceEqual(raw), "leave all bytes intact");
    }

    private static void ManualCopy()
    {
        Put((UnicodeText, TextBytes("previous clipboard")));
        RequireIsolation();
        Check(ClipboardCompat.TrySetText("manually copied 望远镜"), "write through production manual copy API");
        Check(ReadText() == "manually copied 望远镜", "manual copy was written");
    }

    private static uint Format(string name)
    {
        RequireIsolation();
        uint format = RegisterClipboardFormatW(name);
        Check(format != 0, "register raw format in private station");
        return format;
    }

    private static int FormatCount()
    {
        RequireIsolation();
        Check(OpenClipboard(owner), "open for counting formats");
        try
        {
            int count = 0;
            for (uint format = EnumClipboardFormats(0); format != 0; format = EnumClipboardFormats(format))
                count++;
            return count;
        }
        finally { Check(CloseClipboard(), "close after counting formats"); }
    }

    private static byte[] TextBytes(string text) => Encoding.Unicode.GetBytes(text + "\0");

    private static string ReadText() => Encoding.Unicode.GetString(Read(UnicodeText)).TrimEnd('\0');

    private static byte[] Read(uint format)
    {
        RequireIsolation();
        Check(OpenClipboard(owner), "open for raw read");
        try
        {
            nint handle = GetClipboardData(format);
            Check(handle != 0, "read format " + format);
            int size = checked((int)GlobalSize(handle));
            Check(size > 0, "read raw format size");
            nint pointer = GlobalLock(handle);
            Check(pointer != 0, "lock raw format");
            try
            {
                var bytes = new byte[size];
                Marshal.Copy(pointer, bytes, 0, size);
                return bytes;
            }
            finally { GlobalUnlock(handle); }
        }
        finally { Check(CloseClipboard(), "close after raw read"); }
    }

    private static void Put(params (uint Format, byte[] Bytes)[] items)
    {
        RequireIsolation();
        Check(OpenClipboard(owner), "open private clipboard for fixture write");
        try
        {
            Check(EmptyClipboard(), "empty isolated fixture");
            foreach (var item in items)
            {
                nint handle = GlobalAlloc(MoveableAndZeroed, (nuint)item.Bytes.Length);
                Check(handle != 0, "allocate fixture format");
                try
                {
                    nint pointer = GlobalLock(handle);
                    Check(pointer != 0, "lock fixture allocation");
                    try { Marshal.Copy(item.Bytes, 0, pointer, item.Bytes.Length); }
                    finally { GlobalUnlock(handle); }
                    Check(SetClipboardData(item.Format, handle) != 0, "write fixture format " + item.Format);
                    handle = 0;
                }
                finally { if (handle != 0) GlobalFree(handle); }
            }
        }
        finally { Check(CloseClipboard(), "close after fixture write"); }
    }
#endif

    private static void Check(bool condition, string operation)
    {
        if (!condition)
            throw new Win32Exception(Marshal.GetLastWin32Error(), operation);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct UserFlags
    {
        public int Inherit;
        public int Reserved;
        public int Flags;
    }

    [DllImport("user32.dll")] private static extern nint GetProcessWindowStation();
    [DllImport("user32.dll", EntryPoint = "CreateWindowStationW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint CreateWindowStationW(string? name, uint flags, uint access, nint security);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool SetProcessWindowStation(nint windowStation);
    [DllImport("user32.dll", EntryPoint = "CreateDesktopW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint CreateDesktopW(string desktopName, string? device, nint mode, uint flags, uint access, nint security);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool SetThreadDesktop(nint desktopHandle);
    [DllImport("user32.dll", SetLastError = true)] private static extern nint GetThreadDesktop(uint threadId);
    [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
    [DllImport("user32.dll", EntryPoint = "GetUserObjectInformationW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool GetUserObjectInformationName(nint handle, int index, StringBuilder value, uint size, out uint needed);
    [DllImport("user32.dll", EntryPoint = "GetUserObjectInformationW", SetLastError = true)]
    private static extern bool GetUserObjectInformationFlags(nint handle, int index, out UserFlags value, uint size, out uint needed);
    [DllImport("user32.dll", EntryPoint = "CreateWindowExW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint CreateWindowExW(uint exstyle, string className, string name, uint style,
        int x, int y, int w, int h, nint parent, nint menu, nint instance, nint parameter);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool OpenClipboard(nint handle);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool CloseClipboard();
    [DllImport("user32.dll", SetLastError = true)] private static extern bool EmptyClipboard();
    [DllImport("user32.dll")] private static extern nint GetClipboardOwner();
    [DllImport("user32.dll", SetLastError = true)] private static extern uint EnumClipboardFormats(uint format);
    [DllImport("user32.dll", EntryPoint = "RegisterClipboardFormatW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint RegisterClipboardFormatW(string name);
    [DllImport("user32.dll", SetLastError = true)] private static extern nint GetClipboardData(uint format);
    [DllImport("user32.dll", SetLastError = true)] private static extern nint SetClipboardData(uint format, nint data);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern nint GlobalAlloc(uint flags, nuint size);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern nuint GlobalSize(nint handle);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern nint GlobalLock(nint handle);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool GlobalUnlock(nint handle);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern nint GlobalFree(nint handle);
}

namespace WordLens.Core
{
    internal static class Native
    {
        [DllImport("user32.dll")] internal static extern uint GetClipboardSequenceNumber();
        [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint window, out uint pid);

        internal static int PidOf(nint window)
        {
            GetWindowThreadProcessId(window, out uint pid);
            return (int)pid;
        }

        internal static string ProcessNameOf(nint window)
        {
            try { return Process.GetProcessById(PidOf(window)).ProcessName; }
            catch { return ""; }
        }
    }

    internal static class Log
    {
        internal static void Warn(string message) => Console.WriteLine("WARN: " + message);
    }
}
