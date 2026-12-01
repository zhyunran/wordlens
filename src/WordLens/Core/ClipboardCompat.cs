using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace WordLens.Core
{
    /// <summary>
    /// Minimal, OLE-free clipboard access used for the Ctrl+C fallback.
    ///
    /// Snapshots are limited to known memory-backed text formats. Save and
    /// restore their bytes directly without serializing them through OLE.
    /// </summary>
    internal static class ClipboardCompat
    {
        private const uint CF_TEXT = 1;
        private const uint CF_OEMTEXT = 7;
        private const uint CF_UNICODETEXT = 13;
        private const uint CF_LOCALE = 16;
        private const uint GMEM_MOVEABLE = 0x0002;
        private const uint GMEM_ZEROINIT = 0x0040;
        private const int MaxTextChars = 4 * 1024 * 1024;
        private const int MaxSnapshotBytes = 16 * 1024 * 1024;
        private static readonly IntPtr MessageOnlyParent = new IntPtr(-3);

        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr CreateWindowEx(uint exStyle, string className, string windowName,
            uint style, int x, int y, int width, int height, IntPtr parent, IntPtr menu,
            IntPtr instance, IntPtr parameter);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool DestroyWindow(IntPtr hwnd);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool OpenClipboard(IntPtr hWndNewOwner);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool CloseClipboard();

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool EmptyClipboard();

        [DllImport("user32.dll")]
        private static extern IntPtr GetClipboardOwner();

        [DllImport("user32.dll", SetLastError = true)]
        private static extern IntPtr GetClipboardData(uint uFormat);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern IntPtr SetClipboardData(uint uFormat, IntPtr hMem);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern uint EnumClipboardFormats(uint format);

        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern int GetClipboardFormatName(uint format, StringBuilder name, int capacity);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool IsClipboardFormatAvailable(uint format);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr GlobalAlloc(uint uFlags, UIntPtr dwBytes);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr GlobalLock(IntPtr hMem);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GlobalUnlock(IntPtr hMem);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr GlobalFree(IntPtr hMem);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern UIntPtr GlobalSize(IntPtr hMem);

        public static PreparedWrite CaptureSnapshot(out uint sequence)
        {
            sequence = 0;
            for (int attempt = 0; attempt < 5; attempt++)
            {
                if (!OpenClipboard(IntPtr.Zero))
                {
                    Thread.Sleep(20);
                    continue;
                }
                List<(uint Format, byte[] Data)> formats;
                try
                {
                    formats = ReadSnapshotFormats();
                    sequence = Native.GetClipboardSequenceNumber();
                }
                finally
                {
                    CloseClipboard();
                }
                return formats == null || sequence == 0 ? null : PrepareWrite(formats);
            }
            return null;
        }

        private static List<(uint Format, byte[] Data)> ReadSnapshotFormats()
        {
            var ids = new List<uint>();
            for (uint format = EnumClipboardFormats(0); format != 0; format = EnumClipboardFormats(format))
            {
                if (!IsSupportedSnapshotFormat(format)) return null;
                ids.Add(format);
            }

            if (Marshal.GetLastWin32Error() != 0 ||
                (ids.Count != 0 && !IsClipboardFormatAvailable(CF_UNICODETEXT)))
                return null;

            var formats = new List<(uint Format, byte[] Data)>(ids.Count);
            int remaining = MaxSnapshotBytes;
            foreach (uint format in ids)
            {
                IntPtr handle = GetClipboardData(format);
                if (handle == IntPtr.Zero) return null;
                ulong size = GlobalSize(handle).ToUInt64();
                if (size == 0 || size > (ulong)remaining) return null;

                IntPtr pointer = GlobalLock(handle);
                if (pointer == IntPtr.Zero) return null;
                try
                {
                    var data = new byte[(int)size];
                    Marshal.Copy(pointer, data, 0, data.Length);
                    formats.Add((format, data));
                    remaining -= data.Length;
                }
                finally
                {
                    GlobalUnlock(handle);
                }
            }
            return formats;
        }

        private static bool IsSupportedSnapshotFormat(uint format)
        {
            if (format == CF_TEXT || format == CF_OEMTEXT || format == CF_UNICODETEXT ||
                format == CF_LOCALE)
                return true;
            if (format < 0xC000) return false;

            var name = new StringBuilder(128);
            if (GetClipboardFormatName(format, name, name.Capacity) == 0) return false;
            return name.ToString() is "HTML Format" or "Rich Text Format" or "Chromium internal source URL";
        }

        /// <summary>Reads the viewer's copy and its sequence while the clipboard is open.</summary>
        public static bool TryGetText(IntPtr source, out string text, out uint sequence)
        {
            text = null;
            sequence = 0;
            if (!OpenClipboard(IntPtr.Zero)) return false;
            try
            {
                IntPtr owner = GetClipboardOwner();
                if (owner == IntPtr.Zero) return false;
                int sourcePid = Native.PidOf(source);
                if (sourcePid == 0) return false;
                if (Native.PidOf(owner) != sourcePid)
                {
                    string process = Native.ProcessNameOf(source);
                    if (string.IsNullOrEmpty(process) || !string.Equals(process, Native.ProcessNameOf(owner),
                        StringComparison.OrdinalIgnoreCase))
                        return false;
                }

                bool hasText = IsClipboardFormatAvailable(CF_UNICODETEXT) && TryReadOpenClipboard(out text);
                sequence = Native.GetClipboardSequenceNumber();
                return hasText;
            }
            finally
            {
                CloseClipboard();
            }
        }

        private static bool TryReadOpenClipboard(out string text)
        {
            text = null;
            IntPtr handle = GetClipboardData(CF_UNICODETEXT);
            if (handle == IntPtr.Zero) return false;
            ulong size = GlobalSize(handle).ToUInt64();
            if (size < 2 || size > (MaxTextChars + 1UL) * sizeof(char)) return false;

            IntPtr pointer = GlobalLock(handle);
            if (pointer == IntPtr.Zero) return false;
            try
            {
                string value = Marshal.PtrToStringUni(pointer, (int)(size / sizeof(char)));
                int terminator = value.IndexOf('\0');
                if (terminator < 0) return false;
                text = value.Substring(0, terminator);
                return true;
            }
            finally
            {
                GlobalUnlock(handle);
            }
        }

        public static bool TrySetText(string text)
        {
            if (text == null) return false;
            using var write = PrepareWrite(new[] { (CF_UNICODETEXT, Encoding.Unicode.GetBytes(text + "\0")) });
            return write?.Write(null, 5) == true;
        }

        private static PreparedWrite PrepareWrite(IReadOnlyList<(uint Format, byte[] Data)> data)
        {
            var buffers = new List<(uint Format, IntPtr Memory)>(data.Count);
            IntPtr window = CreateWindowEx(0, "STATIC", "", 0, 0, 0, 0, 0, MessageOnlyParent,
                IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
            if (window == IntPtr.Zero) return null;

            try
            {
                foreach (var item in data)
                {
                    IntPtr memory = GlobalAlloc(GMEM_MOVEABLE | GMEM_ZEROINIT, (UIntPtr)item.Data.Length);
                    if (memory == IntPtr.Zero) return null;
                    buffers.Add((item.Format, memory));
                    IntPtr pointer = GlobalLock(memory);
                    if (pointer == IntPtr.Zero) return null;
                    try
                    {
                        Marshal.Copy(item.Data, 0, pointer, item.Data.Length);
                    }
                    finally
                    {
                        GlobalUnlock(memory);
                    }
                }
                var write = new PreparedWrite(window, buffers);
                window = IntPtr.Zero;
                return write;
            }
            finally
            {
                if (window != IntPtr.Zero) FreeWriteResources(window, buffers);
            }
        }

        private static void FreeWriteResources(IntPtr window, List<(uint Format, IntPtr Memory)> buffers)
        {
            foreach (var item in buffers)
                if (item.Memory != IntPtr.Zero) GlobalFree(item.Memory);
            DestroyWindow(window);
        }

        internal sealed class PreparedWrite : IDisposable
        {
            private IntPtr _window;
            private readonly List<(uint Format, IntPtr Memory)> _buffers;
            private bool _used;

            public PreparedWrite(IntPtr window, List<(uint Format, IntPtr Memory)> buffers)
            {
                _window = window;
                _buffers = buffers;
            }

            public bool Write(uint? expectedSequence, int attempts)
            {
                if (_window == IntPtr.Zero || _used) return false;
                for (int attempt = 0; attempt < attempts; attempt++)
                {
                    if (expectedSequence.HasValue && Native.GetClipboardSequenceNumber() != expectedSequence.Value)
                        return false;
                    if (!OpenClipboard(_window))
                    {
                        Thread.Sleep(20);
                        continue;
                    }
                    try
                    {
                        if (expectedSequence.HasValue && Native.GetClipboardSequenceNumber() != expectedSequence.Value)
                            return false;
                        if (!EmptyClipboard()) return false;

                        _used = true;
                        bool complete = true;
                        for (int i = 0; i < _buffers.Count; i++)
                        {
                            var item = _buffers[i];
                            if (SetClipboardData(item.Format, item.Memory) == IntPtr.Zero)
                                complete = false;
                            else
                                _buffers[i] = (item.Format, IntPtr.Zero); // Windows now owns it.
                        }
                        return complete;
                    }
                    finally
                    {
                        CloseClipboard();
                    }
                }
                return false;
            }

            public void Dispose()
            {
                if (_window == IntPtr.Zero) return;
                FreeWriteResources(_window, _buffers);
                _window = IntPtr.Zero;
            }
        }
    }
}
