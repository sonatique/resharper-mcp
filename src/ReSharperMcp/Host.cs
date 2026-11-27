using System;
using System.Diagnostics;
using JetBrains.Application.Components;

namespace ReSharperMcp
{
    /// <summary>
    /// The IDE this backend serves. ReSharper in Visual Studio runs in devenv (in-process)
    /// or in ReSharper.Backend* (out-of-process); any other process is taken as Rider.
    /// </summary>
    public static class Host
    {
        private static readonly string ProcessName = CurrentProcessName();

        public static readonly bool IsVisualStudio =
            IsDevenv || ProcessName.StartsWith("ReSharper.Backend", StringComparison.OrdinalIgnoreCase);

        public static string Name => IsVisualStudio ? "Visual Studio" : "Rider";

        private static bool IsDevenv => ProcessName.Equals("devenv", StringComparison.OrdinalIgnoreCase);

        /// <summary>
        /// Whether the solutions' PSI lives in this process. When ReSharper runs out of process, devenv only
        /// holds a frontend copy of the solution; the backend process serves the tools.
        /// </summary>
        /// <remarks>
        /// <c>OutOfProcessState</c> is looked up by name: Rider does not ship its assembly.
        /// </remarks>
        public static bool HostsPsi(IComponentContainer shell)
        {
            if (!IsDevenv)
                return true;

            var type = Type.GetType(
                "JetBrains.VsIntegration.Env.OutOfProcessState, JetBrains.Platform.VisualStudio.Core", false);
            var state = type == null ? null : shell.TryGetComponent(type);
            if (state == null)
                return true;

            // A reactive property of bool.
            var property = type.GetProperty("IsOutOfProcessSinceLatestShellStartup")?.GetValue(state);
            var outOfProcess = property?.GetType().GetProperty("Value")?.GetValue(property);
            return !(outOfProcess is true);
        }

        private static string CurrentProcessName()
        {
            using var process = Process.GetCurrentProcess();
            return process.ProcessName;
        }
    }
}
