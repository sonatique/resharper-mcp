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
using JetBrains.DocumentModel;
using JetBrains.ProjectModel;
using JetBrains.ReSharper.Daemon;
using JetBrains.ReSharper.Daemon.SolutionAnalysis;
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
    /// ReSharper's Inspect Code over a scope: the files its own action picks. Solution-wide analysis answers at once
    /// when it is on; otherwise each file runs through the daemon in its own interruptible read, several at a time.
    /// </summary>
    public class InspectCodeTool : IMcpAsyncTool
    {
        private const int DefaultMaxIssues = 100;
        private const int ListedPending = 5;
        // Under the server's 120 s limit, with room for the disk sync before the call.
        private const int DefaultSeconds = 90;
        private static readonly TimeSpan Poll = TimeSpan.FromSeconds(1);
        private static readonly int Parallelism = Math.Max(1, Environment.ProcessorCount / 2);

        private readonly ISolution _solution;

        public InspectCodeTool(ISolution solution) => _solution = solution;

        public string Name => "inspect_code";

        public string Description =>
            "ReSharper's Inspect Code: lists every issue at or above 'minSeverity' (default 'warning') in the whole "
            + "solution, or in the projects, folders and files in 'scope', errors first, as "
            + "'path:line:column: severity inspectionId: message'. With minSeverity 'error' it is the solution-wide "
            + "compile check after an edit: it also finds callers in other files that the edit broke, and type errors "
            + "get_file_errors does not see. When ReSharper's solution-wide analysis is on, it answers at once from it, "
            + "with the share of files that are current; files still being analyzed are left out and listed, and "
            + "'wait' gives the analysis time to finish them. Otherwise it inspects the files itself, for up to "
            + $"{DefaultSeconds} s or 'wait'. Skips files ReSharper's settings exclude, and generated code.";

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
                inspectionIds = new
                {
                    type = "array",
                    items = new { type = "string" },
                    description = "Only issues whose inspection id starts with one of these, e.g. 'UnusedMember' or 'UnusedType.Global'."
                },
                maxIssues = new
                {
                    type = "integer",
                    description = $"Maximum issues to list (the counts always cover all of them). Default: {DefaultMaxIssues}."
                },
                wait = new
                {
                    type = "integer",
                    description = $"Seconds to give the analysis before answering, up to {McpToolExecution.MaxWaitSeconds}; "
                                  + "the answer comes as soon as it is complete. A long wait sends progress messages. "
                                  + $"Default: 0 with solution-wide analysis, else {DefaultSeconds}."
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
            var ids = (arguments["inspectionIds"] as JArray)?.Select(item => item.ToString().Trim()).Where(item => item.Length > 0).ToList()
                      ?? new List<string>();
            var maxIssues = arguments["maxIssues"]?.Value<int>() is { } max && max > 0 ? max : DefaultMaxIssues;
            var wait = TimeSpan.FromSeconds(McpServerComponent.Wait(arguments));
            var scope = (arguments["scope"] as JArray)?.Select(item => item.ToString()).Where(item => item.Length > 0).ToList()
                        ?? new List<string>();

            var (files, skipped, error) = await execution.Read(() => Files(scope)).ConfigureAwait(false);
            if (error != null)
                return new { error };

            var (analysis, reason) = await execution.Read(() => Analysis(minSeverity.Value)).ConfigureAwait(false);
            if (analysis != null)
                return await FromAnalysis(analysis, files, skipped, minSeverity.Value, maxIssues, ids, wait, watch, execution).ConfigureAwait(false);

            var limit = TimeSpan.FromSeconds(Math.Max(DefaultSeconds, wait.TotalSeconds));
            var issues = new ConcurrentBag<Issue>();
            var failures = new ConcurrentBag<string>();
            var next = -1;
            var inspected = 0;
            await Task.WhenAll(Enumerable.Range(0, Parallelism).Select(async _ =>
            {
                int index;
                while (watch.Elapsed < limit && (index = Interlocked.Increment(ref next)) < files.Count)
                {
                    var file = files[index];
                    var (found, failure) = await execution.Read(() => Inspect(file, minSeverity.Value)).ConfigureAwait(false);
                    foreach (var issue in found)
                        issues.Add(issue);
                    if (failure != null)
                        failures.Add(failure);
                    execution.Progress($"inspected {Interlocked.Increment(ref inspected)} of {files.Count} files");
                }
            })).ConfigureAwait(false);

            var notes = new List<string>();
            if (inspected < files.Count)
                notes.Add($"stopped after {limit.TotalSeconds:0} s: {files.Count - inspected} of {files.Count} files not "
                          + "inspected; narrow 'scope' or raise 'wait'");
            if (reason != null)
                notes.Add(reason);
            if (failures.Count > 0)
                notes.Add($"could not inspect {failures.Count} file{(failures.Count == 1 ? "" : "s")}; first: {failures.First()}");

            var header = $"inspected {inspected} file{(inspected == 1 ? "" : "s")} in {watch.Elapsed.TotalSeconds:0} s";
            return Render(header, issues, notes, skipped, minSeverity.Value, maxIssues, ids);
        }

        /// <returns>
        /// The solution-wide analysis when it can answer for this severity; otherwise null, and why, if the caller
        /// should hear it.
        /// </returns>
        private (SolutionAnalysisManager Manager, string Reason) Analysis(Severity minSeverity)
        {
            var configuration = SolutionAnalysisConfiguration.GetInstance(_solution);
            if (configuration == null || !configuration.Enabled.Value)
                return (null, $"solution-wide analysis is off in {Host.Name}; with it on, inspect_code answers at once, "
                              + "and unused non-private code is reported");
            if (!configuration.Loaded.Value)
                return (null, "solution-wide analysis is still loading; unused non-private code is reported once it has loaded");
            // The analysis keeps errors and warnings only.
            if (minSeverity < Severity.WARNING)
                return (null, SolutionAnalysisService.GetInstance(_solution)?.UsageChecker != null
                    ? "solution-wide analysis is on: unused non-private code is reported"
                    : "solution-wide analysis has no usages yet: unused non-private code is not reported");
            if (minSeverity == Severity.WARNING && configuration.WarningsMode.Value == SweaWarningsMode.DoNotShowAndDoNotRun)
                return (null, "solution-wide analysis does not collect warnings (its warnings setting)");

            var manager = SolutionAnalysisManager.GetInstance(_solution);
            return (manager?.IssueSet != null ? manager : null, null);
        }

        private async Task<object> FromAnalysis(SolutionAnalysisManager manager, List<List<IPsiSourceFile>> files,
            List<string> skipped, Severity minSeverity, int maxIssues, List<string> ids, TimeSpan wait, Stopwatch watch, McpToolExecution execution)
        {
            // Right after a change, files count as up to date until the analysis reaches them; Completed is false meanwhile.
            var configuration = SolutionAnalysisConfiguration.GetInstance(_solution);
            while (watch.Elapsed < wait && !configuration.Paused.Value)
            {
                var pending = await execution.Read(() => files.Count(file => !Current(manager, file))).ConfigureAwait(false);
                if (pending == 0 && configuration.Completed.Value)
                    break;
                execution.Progress(State(false, files.Count - pending, files.Count));
                await Task.Delay(Poll).ConfigureAwait(false);
            }

            var (issues, late, completed) = await execution.Read(() => Collect(manager, files, minSeverity)).ConfigureAwait(false);
            var root = SolutionRoot.Of(_solution);
            var notes = new List<string>();
            if (late.Count > 0)
                notes.Add($"still being analyzed, so not in this answer: {string.Join(", ", late.Take(ListedPending).Select(root.Relative))}"
                          + (late.Count > ListedPending ? $" (+{late.Count - ListedPending} more)" : ""));
            if (!completed)
                notes.Add(configuration.Paused.Value
                    ? $"the analysis is paused in {Host.Name}"
                    : (late.Count > 0 ? "other files may change too" : "files may still change") + "; 'wait' gives the analysis time to finish");

            return Render(State(completed, files.Count - late.Count, files.Count), issues, notes, skipped, minSeverity, maxIssues, ids);
        }

        private static string State(bool completed, int current, int total) =>
            $"solution-wide analysis{(completed ? "" : " still running")}: "
            + $"{(total == 0 ? 100 : current * 100 / total)}% of files current ({current} of {total})";

        private static bool Current(SolutionAnalysisManager manager, List<IPsiSourceFile> file) =>
            file.Where(x => x.IsValid()).All(manager.IsFileUpToDate);

        /// <returns>
        /// The issues of the files the analysis has finished, the paths of the others, and whether it has finished.
        /// </returns>
        private (List<Issue> Issues, List<string> Late, bool Completed) Collect(SolutionAnalysisManager manager,
            List<List<IPsiSourceFile>> files, Severity minSeverity)
        {
            var completed = SolutionAnalysisConfiguration.GetInstance(_solution).Completed.Value;
            var issues = new List<Issue>();
            var late = new List<string>();
            var all = manager.IssueSet.AllIssues;
            all.RunOperationWithLock(() =>
            {
                foreach (var file in files)
                {
                    var sourceFiles = file.Where(x => x.IsValid()).ToList();
                    if (sourceFiles.Count == 0)
                        continue;
                    if (!sourceFiles.All(manager.IsFileUpToDate))
                    {
                        late.Add(sourceFiles[0].GetLocation().FullPath);
                        continue;
                    }

                    foreach (var sourceFile in sourceFiles)
                    {
                        var document = sourceFile.Document;
                        var path = sourceFile.GetLocation().FullPath;
                        foreach (var issue in all.GetIssues(sourceFile.Ptr(), false))
                        {
                            var severity = issue.GetSeverity();
                            var offset = issue.Range?.StartOffset ?? issue.NavigationOffset;
                            if (severity == Severity.DO_NOT_SHOW || severity < minSeverity || !issue.IsValid
                                || offset < 0 || offset > document.GetTextLength())
                                continue;

                            var (line, column) = PsiHelpers.GetLineColumn(new DocumentOffset(document, offset));
                            issues.Add(new Issue(severity, path, line, column, issue.IssueType?.ConfigurableSeverityId, Clean(issue.Message)));
                        }
                    }
                }
            });

            return (issues, late, completed && late.Count == 0);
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

        private string Render(string header, IEnumerable<Issue> found, List<string> notes, List<string> skipped,
            Severity minSeverity, int maxIssues, List<string> inspectionIds)
        {
            // The same issue comes once per target framework.
            var issues = found.Distinct()
                .Where(x => inspectionIds.Count == 0 || x.Id != null && inspectionIds.Any(id => x.Id.StartsWith(id, StringComparison.OrdinalIgnoreCase)))
                .OrderByDescending(x => x.Severity).ThenBy(x => x.Path, StringComparer.OrdinalIgnoreCase).ThenBy(x => x.Line).ThenBy(x => x.Column)
                .ToList();
            var counts = issues.GroupBy(x => x.Severity).OrderByDescending(x => x.Key)
                .Select(x => $"{x.Count()} {GetDiagnosticsTool.SeverityToString(x.Key)}{(x.Count() == 1 ? "" : "s")}");

            var text = new StringBuilder()
                .Append($"{header}, minSeverity {GetDiagnosticsTool.SeverityToString(minSeverity)}: ")
                .AppendLine(issues.Count == 0 ? "no issues" : string.Join(", ", counts));
            foreach (var note in notes)
                text.AppendLine(note);
            foreach (var reason in skipped.Distinct())
                text.AppendLine($"skipped: {reason}");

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
                return Clean(highlighting.ToolTip ?? highlighting.ErrorStripeToolTip ?? highlighting.GetType().Name);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                return highlighting.GetType().Name;
            }
        }

        private static string Clean(string message) => Regex.Replace(message ?? "", @"\s+", " ").Trim();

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
