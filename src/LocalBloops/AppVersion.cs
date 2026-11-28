using System.Reflection;

namespace LocalBloops
{
    /// <summary>The app's version (from &lt;Version&gt; in the csproj) and build configuration.</summary>
    public static class AppVersion
    {
        public static string Version { get; } = Read();

#if DEBUG
        public const bool IsDebug = true;
#else
        public const bool IsDebug = false;
#endif

        /// <summary>e.g. "LocalBloops v0.2.3" or "LocalBloops v0.2.3 (Debug build)".</summary>
        public static string Label { get; } = "LocalBloops v" + Version + (IsDebug ? " (Debug build)" : "");

        private static string Read()
        {
            var v = typeof(AppVersion).Assembly.GetName().Version;
            return v == null ? "?" : $"{v.Major}.{v.Minor}.{v.Build}";
        }
    }
}
