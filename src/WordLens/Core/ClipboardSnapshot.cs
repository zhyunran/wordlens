using System;

namespace WordLens.Core
{
    /// <summary>
    /// Bounded snapshot of supported text formats, with its restore buffers prepared before copy.
    /// </summary>
    public sealed class ClipboardSnapshot : IDisposable
    {
        private readonly ClipboardCompat.PreparedWrite _backup;

        public bool Captured => _backup != null;

        public uint Sequence { get; }

        private ClipboardSnapshot(ClipboardCompat.PreparedWrite backup, uint sequence)
        {
            _backup = backup;
            Sequence = sequence;
        }

        public static ClipboardSnapshot Take()
        {
            var backup = ClipboardCompat.CaptureSnapshot(out uint sequence);
            return new ClipboardSnapshot(backup, sequence);
        }

        public bool Restore(uint expectedSequence)
        {
            return _backup?.Write(expectedSequence, 20) == true;
        }

        public void Dispose() => _backup?.Dispose();
    }
}
