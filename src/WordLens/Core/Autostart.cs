using System;
using System.IO;

namespace WordLens.Core
{
    /// <summary>Per-user login startup, managed through explicit user actions.</summary>
    public static class Autostart
    {
        public const string StartupArgument = StartupRegistration.StartupArgument;
        private static string Executable => Path.Combine(AppPaths.ExeDir, "WordLens.exe");

        public static bool IsEnabled() => GetState() == StartupState.Enabled;

        internal static StartupState GetState()
        {
            try { return StartupRegistration.Read(Executable); }
            catch (Exception ex)
            {
                Log.Error("Autostart state could not be read", ex);
                return StartupState.Unavailable;
            }
        }

        public static bool SetEnabled(bool enabled) => SetEnabled(enabled, null);

        internal static bool SetEnabled(bool enabled, AppSettings settings)
        {
            try
            {
                if (enabled && !File.Exists(Executable)) return false;
                if (!StartupRegistration.SetEnabled(Executable, enabled)) return false;
            }
            catch (Exception ex)
            {
                Log.Error("Autostart update failed", ex);
                return false;
            }

            // Retain the preference in settings files for older WordLens versions.
            if (settings != null)
            {
                settings.Autostart = enabled;
                settings.Save();
            }
            return true;
        }

        internal static string Describe(StartupState state)
        {
            if (state == StartupState.DisabledInWindows) return "Windows 启动应用已禁用 WordLens。";
            if (state == StartupState.Unavailable) return "无法读取 Windows 的登录启动设置。";
            return "在当前用户登录 Windows 后，在通知区域静默启动 WordLens。";
        }
    }
}
