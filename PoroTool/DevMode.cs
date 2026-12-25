using System;

namespace PoroTool
{
    /// <summary>
    /// Test runs next to the real app: a Debug build started with
    /// POROTOOL_PROFILE set keeps its own settings and instance lock, talks to
    /// the client given in POROTOOL_LCU ("token:port:riotToken:riotPort")
    /// instead of looking for a real one, and leaves Discord, autostart, the
    /// update check and the League processes alone. Release builds contain
    /// none of this: Active is a constant false there.
    /// </summary>
    static class DevMode
    {
#if DEBUG
        public static readonly string Profile = Environment.GetEnvironmentVariable("POROTOOL_PROFILE") ?? "";
        public static readonly string StartTab = Environment.GetEnvironmentVariable("POROTOOL_TAB") ?? "";
        /// <summary>File the animation frame times are appended to.</summary>
        public static readonly string PerfLog = Environment.GetEnvironmentVariable("POROTOOL_PERF") ?? "";
        /// <summary>Opens the window behind all others (on a second screen if there is one), without taking focus.</summary>
        public static readonly bool Background = Environment.GetEnvironmentVariable("POROTOOL_BACKGROUND") == "1";
        public static bool Active => Profile.Length > 0;

        public static (string AuthToken, string Port, string RiotToken, string RiotPort)? Credentials
        {
            get
            {
                var parts = (Environment.GetEnvironmentVariable("POROTOOL_LCU") ?? "").Split(':');
                return parts.Length == 4 ? (parts[0], parts[1], parts[2], parts[3]) : null;
            }
        }
#else
        public const string Profile = "";
        public const string StartTab = "";
        public const string PerfLog = "";
        public const bool Background = false;
        public const bool Active = false;
        public static (string AuthToken, string Port, string RiotToken, string RiotPort)? Credentials => null;
#endif

        /// <summary>Folder under LocalAppData for settings, logs and the image cache.</summary>
        public static string DataFolder => Active ? "PoroTool-dev-" + Profile : "PoroTool";
    }
}
