using System;
using System.Diagnostics;

namespace ReSharperMcp
{
    /// <summary>
    /// The IDE this backend serves. ReSharper in Visual Studio runs in devenv (in-process)
    /// or in ReSharper.Backend* (out-of-process); any other process is taken as Rider.
    /// </summary>
    public static class Host
    {
        public static readonly bool IsVisualStudio = DetectVisualStudio();

        public static string Name => IsVisualStudio ? "Visual Studio" : "Rider";

        private static bool DetectVisualStudio()
        {
            using var process = Process.GetCurrentProcess();
            var name = process.ProcessName;
            return name.Equals("devenv", StringComparison.OrdinalIgnoreCase)
                || name.StartsWith("ReSharper.Backend", StringComparison.OrdinalIgnoreCase);
        }
    }
}
