using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using JetBrains.Application;
using JetBrains.ProjectModel;
using JetBrains.ReSharper.Daemon.SolutionAnalysis.RunInspection;
using JetBrains.ReSharper.Feature.Services.Daemon;
using JetBrains.ReSharper.Psi;
using JetBrains.ReSharper.Psi.GeneratedCode;
using JetBrains.ReSharper.Psi.Modules;
using JetBrains.Util;
using Newtonsoft.Json.Linq;

namespace ReSharperMcp.Tools
{
    /// <summary>
    /// ReSharper's Inspect Code over a scope: the files its own action picks, each run through the daemon in its own
    /// interruptible read, several at a time.
    /// </summary>
    public class InspectCodeTool : IMcpAsyncTool
    {
        private const int DefaultMaxIssues = 100;
        // Under the server's 120 s limit, with room for the disk sync before the call.
        private static readonly TimeSpan TimeLimit = TimeSpan.FromSeconds(90);
        private static readonly int Parallelism = Math.Max(1, Environment.ProcessorCount / 2);

        private readonly ISolution _solution;

        public InspectCodeTool(ISolution solution) => _solution = solution;

        public string Name => "inspect_code";

        public string Description =>
            "ReSharper's Inspect Code: runs its inspections over the whole solution, or over the projects, folders and "
            + "files in 'scope', and lists every issue at or above 'minSeverity' (default 'warning'), errors first, as "
            + "'path:line:column: severity inspectionId: message'. With minSeverity 'error' it is the solution-wide "
            + "compile check after an edit: it also finds callers in other files that the edit broke, and type errors "
            + "get_file_errors does not see. Skips files ReSharper's settings exclude, and generated code.";

        public object InputSchema => new
        {
            type = "object",
            properties = new
            {
                scope = new
                {
                    type = "array",
                    items = new { type = "string" },
                    description = "Project names, or folder and file paths (absolute or relative). Omit for the whole solution."
                },
                minSeverity = new
                {
                    type = "string",
                    description = "'error', 'warning', 'suggestion' or 'hint'. Default: 'warning'."
                },
                maxIssues = new
                {
                    type = "integer",
                    description = $"Maximum issues to list (the counts always cover all of them). Default: {DefaultMaxIssues}."
                }
            }
        };

        object IMcpTool.Execute(JObject arguments) =>
            throw new InvalidOperationException("Use the asynchronous tool dispatcher.");

        public async Task<object> ExecuteAsync(JObject arguments, McpToolExecution execution)
        {
            var watch = Stopwatch.StartNew();
            var severityText = arguments["minSeverity"]?.ToString();
            var minSeverity = string.IsNullOrEmpty(severityText) ? Severity.WARNING : GetDiagnosticsTool.ParseSeverity(severityText);
            if (minSeverity == null)
                return new { error = $"Unknown minSeverity '{severityText}': use 'error', 'warning', 'suggestion' or 'hint'." };
            var maxIssues = arguments["maxIssues"]?.Value<int>() is { } max && max > 0 ? max : DefaultMaxIssues;
            var scope = (arguments["scope"] as JArray)?.Select(item => item.ToString()).Where(item => item.Length > 0).ToList()
                        ?? new List<string>();

            var (files, skipped, error) = await execution.Read(() => Files(scope)).ConfigureAwait(false);
            if (error != null)
                return new { error };

            var issues = new ConcurrentBag<Issue>();
            var failures = new ConcurrentBag<string>();
            var next = -1;
            var inspected = 0;
            await Task.WhenAll(Enumerable.Range(0, Parallelism).Select(async _ =>
            {
                int index;
                while (watch.Elapsed < TimeLimit && (index = Interlocked.Increment(ref next)) < files.Count)
                {
                    var file = files[index];
                    var (found, failure) = await execution.Read(() => Inspect(file, minSeverity.Value)).ConfigureAwait(false);
                    foreach (var issue in found)
                        issues.Add(issue);
                    if (failure != null)
                        failures.Add(failure);
                    Interlocked.Increment(ref inspected);
                }
            })).ConfigureAwait(false);

            return Render(issues, files.Count, inspected, skipped, failures.ToList(), minSeverity.Value, maxIssues, watch.Elapsed);
        }

        /// <summary>The scope's files, each with its source file per target framework.</summary>
        private (List<List<IPsiSourceFile>> Files, List<string> Skipped, string Error) Files(List<string> scope)
        {
            var visitor = new CollectFilesVisitor(DaemonExcludedFilesManager.GetInstance(_solution), false);
            if (scope.Count == 0)
                visitor.VisitSolution(_solution);

            var root = SolutionRoot.Of(_solution);
            foreach (var item in scope)
            {
                var project = _solution.GetAllProjects().FirstOrDefault(x => string.Equals(x.Name, item, StringComparison.OrdinalIgnoreCase));
                if (project != null)
                {
                    project.Accept(visitor);
                    continue;
                }

                var path = root.Absolute(item);
                var elements = path == null
                    ? new List<IProjectItem>()
                    : _solution.FindProjectItemsByLocation(VirtualFileSystemPath.Parse(path, InteractionContext.SolutionContext)).ToList();
                if (elements.Count == 0)
                    return (null, null, $"'{item}' is not a project, folder or file of the solution.");
                foreach (var element in elements)
                    element.Accept(visitor);
            }

            var skipped = new List<string>();
            var files = new List<List<IPsiSourceFile>>();
            var unloaded = new Dictionary<IPsiModule, string>();
            foreach (var projectFile in visitor.Files.Distinct())
            {
                var sourceFiles = new List<IPsiSourceFile>();
                foreach (var sourceFile in projectFile.ToSourceFiles())
                {
                    // A project that is not restored resolves nothing: thousands of errors that say only that.
                    if (!unloaded.TryGetValue(sourceFile.PsiModule, out var reason))
                    {
                        reason = GetFileErrorsTool.UnloadedProject(sourceFile);
                        unloaded[sourceFile.PsiModule] = reason;
                        if (reason != null)
                            skipped.Add(reason);
                    }

                    if (reason == null)
                        sourceFiles.Add(sourceFile);
                }

                if (sourceFiles.Count > 0)
                    files.Add(sourceFiles);
            }

            return (files, skipped, null);
        }

        /// <returns>The issues, and why the file could not be inspected, or null.</returns>
        private (List<Issue> Issues, string Failure) Inspect(List<IPsiSourceFile> sourceFiles, Severity minSeverity)
        {
            var issues = new List<Issue>();
            var settingsManager = _solution.GetComponent<HighlightingSettingsManager>();
            foreach (var sourceFile in sourceFiles.Where(x => x.IsValid()))
            {
                var path = sourceFile.GetLocation().FullPath;
                try
                {
                    using var context = CompilationContexts.For(sourceFile);
                    var settings = sourceFile.GetSettingsStoreWithEditorConfig(_solution);
                    foreach (var info in DaemonHighlightingCollector.Collect(_solution, sourceFile, settings))
                    {
                        var severity = settingsManager.GetSeverity(info.Highlighting, sourceFile, _solution, settings);
                        if (severity == Severity.DO_NOT_SHOW || severity < minSeverity || !info.Range.IsValid())
                            continue;

                        var (line, column) = PsiHelpers.GetLineColumn(info.Range.StartOffset);
                        issues.Add(new Issue(severity, path, line, column, Id(info.Highlighting), Message(info.Highlighting)));
                    }
                }
                catch (Exception exception) when (exception is not OperationCanceledException)
                {
                    Interruption.Current.CheckAndThrow();
                    return (issues, ToolFailure.Logged(exception, SolutionRoot.Of(_solution).Relative(path)));
                }
            }

            return (issues, null);
        }

        private string Render(IEnumerable<Issue> found, int total, int inspected, List<string> skipped, List<string> failures,
            Severity minSeverity, int maxIssues, TimeSpan elapsed)
        {
            // The same issue comes once per target framework.
            var issues = found.Distinct()
                .OrderByDescending(x => x.Severity).ThenBy(x => x.Path, StringComparer.OrdinalIgnoreCase).ThenBy(x => x.Line).ThenBy(x => x.Column)
                .ToList();
            var counts = issues.GroupBy(x => x.Severity).OrderByDescending(x => x.Key)
                .Select(x => $"{x.Count()} {GetDiagnosticsTool.SeverityToString(x.Key)}{(x.Count() == 1 ? "" : "s")}");

            var text = new StringBuilder()
                .Append($"inspected {inspected} file{(inspected == 1 ? "" : "s")} in {elapsed.TotalSeconds:0} s, minSeverity {GetDiagnosticsTool.SeverityToString(minSeverity)}: ")
                .AppendLine(issues.Count == 0 ? "no issues" : string.Join(", ", counts));
            if (inspected < total)
                text.AppendLine($"stopped after {TimeLimit.TotalSeconds:0} s: {total - inspected} of {total} files not inspected; narrow 'scope'");
            foreach (var reason in skipped.Distinct())
                text.AppendLine($"skipped: {reason}");
            if (failures.Count > 0)
                text.AppendLine($"could not inspect {failures.Count} file{(failures.Count == 1 ? "" : "s")}; first: {failures[0]}");

            var ids = issues.Where(x => x.Id != null).GroupBy(x => x.Id).OrderByDescending(x => x.Count()).ToList();
            if (ids.Count > 1)
                text.Append("by inspection: ")
                    .AppendLine(string.Join(", ", ids.Take(10).Select(x => $"{x.Key} {x.Count()}")) + (ids.Count > 10 ? $", +{ids.Count - 10} more" : ""));

            var root = SolutionRoot.Of(_solution);
            foreach (var issue in issues.Take(maxIssues))
                text.Append($"{root.Relative(issue.Path)}:{issue.Line}:{issue.Column}: {GetDiagnosticsTool.SeverityToString(issue.Severity)}")
                    .Append(issue.Id != null ? $" {issue.Id}" : "")
                    .Append(": ").AppendLine(issue.Message);
            if (issues.Count > maxIssues)
                text.AppendLine($"(+{issues.Count - maxIssues} more; raise maxIssues)");

            return text.ToString().TrimEnd();
        }

        private static string Id(IHighlighting highlighting)
        {
            try
            {
                return highlighting.GetConfigurableSeverityId();
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                return null;
            }
        }

        private static string Message(IHighlighting highlighting)
        {
            try
            {
                return Regex.Replace(highlighting.ToolTip ?? highlighting.ErrorStripeToolTip ?? highlighting.GetType().Name, @"\s+", " ").Trim();
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                return highlighting.GetType().Name;
            }
        }

        private sealed class Issue : IEquatable<Issue>
        {
            public Issue(Severity severity, string path, int line, int column, string id, string message)
            {
                Severity = severity;
                Path = path;
                Line = line;
                Column = column;
                Id = id;
                Message = message;
            }

            public Severity Severity { get; }
            public string Path { get; }
            public int Line { get; }
            public int Column { get; }
            public string Id { get; }
            public string Message { get; }

            public bool Equals(Issue other) =>
                other != null && Severity == other.Severity && Path == other.Path && Line == other.Line && Column == other.Column
                && Id == other.Id && Message == other.Message;

            public override bool Equals(object obj) => Equals(obj as Issue);

            public override int GetHashCode() => (Path, Line, Column, Message).GetHashCode();
        }
    }
}
