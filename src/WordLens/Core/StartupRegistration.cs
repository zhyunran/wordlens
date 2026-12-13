using System;
using Microsoft.Win32;

namespace WordLens.Core
{
    internal enum StartupState
    {
        Disabled,
        Enabled,
        DisabledInWindows,
        Unavailable
    }

    // Shared with the installer, which is compiled with the .NET Framework C# compiler.
    internal static class StartupRegistration
    {
        internal const string StartupArgument = "--startup";
        internal const string PostInstallArgument = "--after-install";
        private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
        private const string ApprovalKey = @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run";
        private const string ValueName = "WordLens";

        internal static StartupState Read(string executable)
        {
            using (RegistryKey key = Registry.CurrentUser.OpenSubKey(RunKey))
            {
                if (key == null || !MatchesCommand(key.GetValue(ValueName), executable))
                    return StartupState.Disabled;
            }

            using (RegistryKey key = Registry.CurrentUser.OpenSubKey(ApprovalKey))
                return ReadApproval(key);
        }

        internal static void RegisterForInstall(string executable, bool upgrading, bool repairMissing)
        {
            if (upgrading)
            {
                object existing;
                using (RegistryKey key = Registry.CurrentUser.OpenSubKey(RunKey))
                    existing = key == null ? null : key.GetValue(ValueName);
                if (MatchesCommand(existing, executable)) return;
                if (existing == null)
                {
                    if (!repairMissing) return;
                    using (RegistryKey key = Registry.CurrentUser.OpenSubKey(ApprovalKey))
                    {
                        if (ReadApproval(key) != StartupState.Enabled) return;
                    }
                }
            }

            WriteCommand(executable);
        }

        internal static bool SetEnabled(string executable, bool enabled)
        {
            if (!enabled)
            {
                Remove();
            }
            else
            {
                StartupState approval;
                using (RegistryKey key = Registry.CurrentUser.OpenSubKey(ApprovalKey))
                    approval = ReadApproval(key);
                if (approval == StartupState.Unavailable) return false;

                if (approval == StartupState.DisabledInWindows)
                {
                    using (RegistryKey key = Registry.CurrentUser.OpenSubKey(ApprovalKey, true))
                    {
                        approval = ReadApproval(key);
                        if (approval == StartupState.Unavailable) return false;
                        WriteCommand(executable);
                        // An explicit request can clear the prior Windows opt-out for this entry.
                        if (approval == StartupState.DisabledInWindows) key.DeleteValue(ValueName, false);
                    }
                }
                else
                {
                    WriteCommand(executable);
                }
            }

            return Read(executable) == (enabled ? StartupState.Enabled : StartupState.Disabled);
        }

        internal static void Remove()
        {
            using (RegistryKey key = Registry.CurrentUser.OpenSubKey(RunKey, true))
            {
                if (key != null) key.DeleteValue(ValueName, false);
            }
        }

        private static string Command(string executable)
        {
            return "\"" + executable + "\" " + StartupArgument;
        }

        private static bool MatchesCommand(object value, string executable)
        {
            return string.Equals(value as string, Command(executable), StringComparison.OrdinalIgnoreCase);
        }

        private static void WriteCommand(string executable)
        {
            using (RegistryKey key = Registry.CurrentUser.CreateSubKey(RunKey))
            {
                if (key == null) throw new InvalidOperationException("Unable to open the per-user startup key.");
                if (!MatchesCommand(key.GetValue(ValueName), executable))
                    key.SetValue(ValueName, Command(executable), RegistryValueKind.String);
            }
        }

        private static StartupState ReadApproval(RegistryKey key)
        {
            object value = key == null ? null : key.GetValue(ValueName);
            if (value == null) return StartupState.Enabled;

            // Explorer stores a 32-bit state followed by an eight-byte timestamp on Windows 10/11.
            // Preserve unfamiliar encodings instead of overwriting them.
            byte[] bytes = value as byte[];
            if (bytes == null || bytes.Length != 12 || bytes[1] != 0 || bytes[2] != 0 || bytes[3] != 0)
                return StartupState.Unavailable;
            switch (bytes[0])
            {
                case 2:
                case 6:
                    return StartupState.Enabled;
                case 3:
                case 7:
                    return StartupState.DisabledInWindows;
                default:
                    return StartupState.Unavailable;
            }
        }
    }
}
