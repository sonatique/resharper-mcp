using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using JetBrains.Application.Changes;
using JetBrains.Application.Components;
using JetBrains.Application.Parts;
using JetBrains.Application.Threading;
using JetBrains.DocumentManagers.impl;
using JetBrains.DocumentModel;
using JetBrains.DocumentModel.Storage;
using JetBrains.Lifetimes;
using JetBrains.ProjectModel;
using JetBrains.ReSharper.Feature.Services.CodeCleanup;
using JetBrains.ReSharper.Feature.Services.ValueTracking.Impl;
using JetBrains.ReSharper.Psi;
using JetBrains.ReSharper.Psi.Caches;
using JetBrains.ReSharper.Psi.Transactions;
using JetBrains.Util;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using ReSharperMcp.Disk;
using ReSharperMcp.Protocol;
using ReSharperMcp.Tools;

namespace ReSharperMcp
{
    [SolutionComponent(Instantiation.ContainerAsyncAnyThreadSafe)]
    public class McpServerComponent : IDisposable
    {
        private const int ToolTimeoutSeconds = 120;
        private static readonly TimeSpan SaveTimeout = TimeSpan.FromSeconds(10);
        private static readonly TimeSpan SavePoll = TimeSpan.FromMilliseconds(300);
        private static readonly TimeSpan CommitRetryDelay = TimeSpan.FromSeconds(2);
        private readonly McpShellComponent _shellComponent;
        private readonly string _solutionPath;
        private readonly SolutionRoot _root;
        private readonly ILogger _logger;
        private readonly Lifetime _lifetime;
        private readonly Lazy<IPsiCachesState> _caches;
        private readonly DiskChanges _diskChanges;
        private readonly DiskSync _diskSync;

        public McpServerComponent(
            Lifetime lifetime,
            ISolution solution,
            IShellLocks shellLocks,
            McpShellComponent shellComponent,
            CodeCleanupSettingsComponent cleanupSettings,
            IComponentContainer components,
            ILogger logger)
        {
            _lifetime = lifetime;
            _shellComponent = shellComponent;
            _logger = logger;
            if (!shellComponent.IsRunning)
                return;

            _caches = new Lazy<IPsiCachesState>(() => solution.TryGetComponent<IPsiCachesState>());
            _solutionPath = solution.SolutionFilePath?.FullPath ?? "";
            _root = SolutionRoot.Of(solution);
            _diskChanges = new DiskChanges();
            _diskSync = new DiskSync(solution, shellLocks, _diskChanges);
            lifetime.OnTermination(_diskChanges);

            // Watching a large tree can take a while on Linux (one inotify watch per directory).
            if (_root.Workspace != null)
                ThreadPool.QueueUserWorkItem(_ => _diskChanges.Watch(_root.Workspace));

            var solutionName = string.IsNullOrEmpty(_solutionPath)
                ? "Unknown"
                : Path.GetFileNameWithoutExtension(_solutionPath);

            var tools = new List<ToolDefinition>();
            var handlers = new Dictionary<string, Func<JObject, Action<string>, object>>();

            // Register all tools
            RegisterTool(new FindUsagesTool(solution), shellLocks, solution, tools, handlers);
            RegisterTool(new GetSymbolInfoTool(solution), shellLocks, solution, tools, handlers);
            RegisterTool(new FindImplementationsTool(solution), shellLocks, solution, tools, handlers);
            RegisterTool(new GetFileErrorsTool(solution), shellLocks, solution, tools, handlers);
            RegisterTool(new SearchSymbolTool(solution), shellLocks, solution, tools, handlers);
            RegisterTool(new GoToDefinitionTool(solution), shellLocks, solution, tools, handlers);
            RegisterTool(new GetSolutionStructureTool(solution), shellLocks, solution, tools, handlers);
            RegisterTool(new BrowseNamespaceTool(solution), shellLocks, solution, tools, handlers);
            RegisterTool(new ListSymbolsInFileTool(solution), shellLocks, solution, tools, handlers);
            RegisterTool(new FixUsingsTool(solution), shellLocks, solution, tools, handlers);
            RegisterTool(new FormatFileTool(solution, cleanupSettings), shellLocks, solution, tools, handlers);
            RegisterTool(new FlowTool(solution), shellLocks, solution, tools, handlers);

            // New agentic tools (v0.9.0)
            RegisterTool(new GetSymbolSourceTool(solution), shellLocks, solution, tools, handlers);
            RegisterTool(new GetCallHierarchyTool(solution), shellLocks, solution, tools, handlers);
            RegisterTool(new GetTypeHierarchyTool(solution), shellLocks, solution, tools, handlers);
            RegisterTool(new ValueTrackingTool(solution, ValueTrackingDirections.Up), shellLocks, solution, tools, handlers);
            RegisterTool(new ValueTrackingTool(solution, ValueTrackingDirections.Down), shellLocks, solution, tools, handlers);
            RegisterTool(new NavigateToTool(solution, components), shellLocks, solution, tools, handlers);
            RegisterTool(new SafeDeleteTool(solution, components), shellLocks, solution, tools, handlers);
            RegisterTool(new ChangeSignatureTool(solution), shellLocks, solution, tools, handlers);
            RegisterTool(new MoveToNamespaceTool(solution, components), shellLocks, solution, tools, handlers);
            RegisterTool(new MoveToFolderTool(solution, components), shellLocks, solution, tools, handlers);
            RegisterTool(new MoveToFileTool(solution, components), shellLocks, solution, tools, handlers);
            RegisterTool(new AdjustNamespacesTool(solution, components), shellLocks, solution, tools, handlers);
            RegisterTool(new MoveStaticMembersTool(solution, components), shellLocks, solution, tools, handlers);
            RegisterTool(new ExtractMethodTool(solution, components), shellLocks, solution, tools, handlers);
            RegisterTool(new InlineSymbolTool(solution, components), shellLocks, solution, tools, handlers);
            RegisterTool(new IntroduceSymbolTool(solution, components), shellLocks, solution, tools, handlers);
            RegisterTool(new PullMembersUpTool(solution, components), shellLocks, solution, tools, handlers);
            RegisterTool(new PushMembersDownTool(solution, components), shellLocks, solution, tools, handlers);
            RegisterTool(new ExtractInterfaceTool(solution, components), shellLocks, solution, tools, handlers);
            RegisterTool(new ExtractSuperclassTool(solution, components), shellLocks, solution, tools, handlers);
            RegisterTool(new EncapsulateFieldTool(solution, components), shellLocks, solution, tools, handlers);
            RegisterTool(new MakeStaticTool(solution, components), shellLocks, solution, tools, handlers);
            RegisterTool(new MakeNonStaticTool(solution, components), shellLocks, solution, tools, handlers);
            RegisterTool(new MoveInstanceMethodTool(solution, components), shellLocks, solution, tools, handlers);
            RegisterTool(new ExtractClassTool(solution, components), shellLocks, solution, tools, handlers);
            RegisterTool(new TransformParametersTool(solution, components), shellLocks, solution, tools, handlers);
            RegisterTool(new InlineParameterTool(solution, components), shellLocks, solution, tools, handlers);
            RegisterTool(new UseBaseTypeTool(solution, components), shellLocks, solution, tools, handlers);
            RegisterTool(new ConvertTool(solution, components), shellLocks, solution, tools, handlers);
            RegisterTool(new InvertBooleanTool(solution, components), shellLocks, solution, tools, handlers);
            RegisterTool(new CopyTypeTool(solution, components), shellLocks, solution, tools, handlers);
            RegisterTool(new MoveTypeToOuterScopeTool(solution, components), shellLocks, solution, tools, handlers);
            RegisterTool(new InlineClassTool(solution, components), shellLocks, solution, tools, handlers);
            RegisterTool(new ChangeNullabilityTool(solution, components), shellLocks, solution, tools, handlers);
            RegisterTool(new MoveIntoMatchingFilesTool(solution, components), shellLocks, solution, tools, handlers);
            RegisterTool(new ConvertUsingTool(solution, components), shellLocks, solution, tools, handlers);
            RegisterTool(new RenameFileTool(solution, components), shellLocks, solution, tools, handlers);
            RegisterTool(new SafeDeleteFolderTool(solution, components), shellLocks, solution, tools, handlers);
            RegisterTool(new GetDiagnosticsTool(solution), shellLocks, solution, tools, handlers);
            RegisterTool(new InspectCodeTool(solution), shellLocks, solution, tools, handlers);
            RegisterTool(new ListQuickFixesTool(solution), shellLocks, solution, tools, handlers);
            RegisterTool(new ApplyQuickFixTool(solution), shellLocks, solution, tools, handlers);
            RegisterTool(new ApplyContextActionTool(solution), shellLocks, solution, tools, handlers);
            RegisterTool(new RemoveUnusedReferencesTool(solution, components), shellLocks, solution, tools, handlers);
            RegisterTool(new RenameSymbolTool(solution), shellLocks, solution, tools, handlers);
            RegisterTool(new GenerateMembersTool(solution), shellLocks, solution, tools, handlers);
            RegisterTool(new CompleteAtTool(solution), shellLocks, solution, tools, handlers);

            // File-wide scoped quick-fix application (v0.10.0)
            RegisterTool(new ApplySuggestionsTool(solution), shellLocks, solution, tools, handlers);

            _shellComponent.RegisterSolution(solutionName, _solutionPath, tools, handlers, Health);

            lifetime.OnTermination(this);
        }

        private bool IsIndexing => _caches.Value is { } caches && !caches.IsIdle.Value;

        private JObject Health() => new JObject
        {
            ["indexing"] = IsIndexing,
            ["pendingDiskChanges"] = _diskSync.Pending,
        };

        private void RegisterTool(IMcpTool tool, IShellLocks shellLocks, ISolution solution,
            List<ToolDefinition> tools, Dictionary<string, Func<JObject, Action<string>, object>> handlers)
        {
            // Visual Studio gets the read-only tools and the edit tools tested there, which save what they change.
            if (Host.IsVisualStudio && tool is IMcpWriteTool or IMcpEditTool
                && tool is not (RenameSymbolTool or FixUsingsTool or SafeDeleteTool or ChangeSignatureTool or MoveToNamespaceTool
                    or MoveToFolderTool or MoveToFileTool or AdjustNamespacesTool or MoveStaticMembersTool or ExtractMethodTool or InlineSymbolTool
                    or IntroduceSymbolTool or PullMembersUpTool or PushMembersDownTool
                    or ExtractInterfaceTool or ExtractSuperclassTool or EncapsulateFieldTool or MakeStaticTool or MakeNonStaticTool
                    or FormatFileTool or GenerateMembersTool or ApplyQuickFixTool or ApplySuggestionsTool or MoveInstanceMethodTool or ExtractClassTool or TransformParametersTool or InlineParameterTool or UseBaseTypeTool or ConvertTool or InvertBooleanTool or CopyTypeTool or MoveTypeToOuterScopeTool or InlineClassTool or ChangeNullabilityTool or MoveIntoMatchingFilesTool or ConvertUsingTool or RenameFileTool or SafeDeleteFolderTool or ApplyContextActionTool or RemoveUnusedReferencesTool))
                return;

            tools.Add(new ToolDefinition
            {
                Name = tool.Name,
                Description = tool.Description,
                InputSchema = tool.InputSchema
            });
            handlers[tool.Name] = (args, progress) => ExecuteOnPsiThread(tool, args, progress, shellLocks, solution);
        }

        private object ExecuteOnPsiThread(IMcpTool tool, JObject args, Action<string> progress, IShellLocks shellLocks,
            ISolution solution)
        {
            return ExecuteAsync(tool, args, progress, shellLocks, solution).GetAwaiter().GetResult();
        }

        private async Task<object> ExecuteAsync(IMcpTool tool, JObject args, Action<string> progress, IShellLocks shellLocks,
            ISolution solution)
        {
            using var request = Lifetime.Define(_lifetime, $"ReSharperMcp.{tool.Name}");
            using var timer = new CancellationTokenSource();
            var properties = JObject.FromObject(tool.InputSchema)["properties"];
            // Only a tool that declares dryRun honours it; another one would edit without saving.
            var dryRun = args["dryRun"]?.Value<bool>() == true && properties?["dryRun"] != null;
            // A tool that declares wait may take that much longer.
            var limit = ToolTimeoutSeconds + (properties?["wait"] != null ? Wait(args) : 0);
            // Visual Studio keeps what an edit changes in its documents; Rider saves them by itself.
            (DocumentOperationsImpl Operations, List<EditedDocument> Edited, List<string> Kept)? saving = null;
            var execution = new McpToolExecution(request.Lifetime, shellLocks, solution, progress, Changing);
            var task = RunAsync();
            var timeout = Task.Delay(TimeSpan.FromSeconds(limit), timer.Token);

            if (await Task.WhenAny(task, timeout).ConfigureAwait(false) != task)
            {
                request.Terminate();
                _ = task.ContinueWith(completed => _logger.LogException(completed.Exception),
                    CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
                throw new TimeoutException(
                    $"Timed out after {limit}s processing '{tool.Name}'. "
                    + "The IDE may be busy indexing or performing another operation.");
            }

            timer.Cancel();

            return await task.ConfigureAwait(false);

            async Task<object> RunAsync()
            {
                // Files the caller named, not the ones an expansion added: only those deserve a note of their own.
                var requested = FileArguments.Absolute(args, _root);
                if (tool is IMcpExpandableTool expandable)
                    args = expandable.Expand(args);

                for (var attempt = 1; ; attempt++)
                {
                    var disk = await _diskSync.Run(request.Lifetime, execution, FileArguments.Absolute(args, _root))
                        .ConfigureAwait(false);

                    var refusal = Refusal(disk);
                    if (refusal != null)
                        return new { error = refusal };

                    object result;
                    try
                    {
                        result = await (tool switch
                        {
                            IMcpAsyncTool asyncTool => asyncTool.ExecuteAsync(args, execution),
                            IMcpWriteTool => ExecuteWriteAsync(),
                            _ => execution.Read(() => tool.Execute(args)),
                        }).ConfigureAwait(false);
                    }
                    // Visual Studio reloads a file for a while after it saved it, and refuses a commit meanwhile.
                    catch (PsiHelpers.CommitRefused refused)
                    {
                        saving = null;
                        if (attempt > 1)
                            return new { error = $"Not changed: {Host.Name} refused the change ({refused.Message}); re-run the call." };
                        await Task.Delay(CommitRetryDelay, timer.Token).ConfigureAwait(false);
                        continue;
                    }

                    if (saving is { } edits)
                        result = WithNotes(result, await SaveAsync(edits.Operations, edits.Edited, edits.Kept).ConfigureAwait(false));

                    return WithNotes(result, Notes(disk, requested));
                }
            }

            Task<object> ExecuteWriteAsync() =>
                shellLocks.ExecuteOrQueueReadLockAsync(request.Lifetime, $"ReSharperMcp.{tool.Name}", () =>
                {
                    object result = null;
                    // A tool that throws has its changes rolled back too, and those documents need their save as well.
                    using (Changing())
                    {
                        shellLocks.ExecuteWithWriteLock(() =>
                        {
                            if (!request.Lifetime.IsAlive)
                                throw new OperationCanceledException();

                            var psi = solution.GetPsiServices();
                            psi.Files.CommitAllDocuments();
                            var changed = new HashSet<IPsiSourceFile>();
                            var rolledBack = false;
                            var completed = false;
                            using var observing = Lifetime.Define(request.Lifetime);
                            psi.Transactions.Observe(observing.Lifetime, new PsiTransactionsObserver
                            {
                                OnTransactionRollback = _ => rolledBack = true,
                                OnTransactionAction = action => { if (action.SourceFile != null) changed.Add(action.SourceFile); }
                            });
                            try
                            {
                                if (tool is IMcpSelfTransactingWriteTool)
                                {
                                    result = tool.Execute(args);
                                }
                                else
                                {
                                    using var transaction = PsiTransactionCookie.CreateAutoCommitCookieWithCachesUpdate(
                                        psi, $"ReSharperMcp.{tool.Name}");
                                    result = tool.Execute(args);
                                }

                                completed = true;
                            }
                            finally
                            {
                                if (!completed || rolledBack)
                                    Reparse(psi, changed, all: !completed);
                            }
                        });
                    }

                    return result;
                });

            // A change on the main thread, whose documents Visual Studio leaves unsaved: they are saved after the call.
            IDisposable Changing()
            {
                if (!Host.IsVisualStudio || solution.TryGetComponent<IDocumentStorageHelpers>() is not DocumentOperationsImpl operations)
                    return null;
                saving ??= (operations, new List<EditedDocument>(), new List<string>());
                var (_, edited, kept) = saving.Value;
                // Visual Studio can list a document twice.
                var before = operations.GetUnsavedDocuments().Distinct()
                    .ToDictionary(document => document, document => document.LastModificationStamp);
                // The user's own edits: unsaved, not the disk's text, and not what this call changed before. A dry run
                // leaves documents flagged unsaved that still have the disk's text.
                var own = before.Keys
                    .Where(document => !DiskSync.HasText(FilePath(document, solution), document.GetText())
                                       && !edited.Any(mine => mine.Document == document && mine.Stamp == document.LastModificationStamp))
                    .ToList();
                return new Ending(() =>
                {
                    var touched = operations.GetUnsavedDocuments().Distinct()
                        .Where(document => !before.TryGetValue(document, out var stamp) || stamp != document.LastModificationStamp)
                        .ToList();
                    kept.AddRange(touched.Where(own.Contains).Select(document => FilePath(document, solution)).Except(kept).ToList());
                    foreach (var document in touched.Where(document => !own.Contains(document)))
                    {
                        var change = new EditedDocument(document, FilePath(document, solution));
                        edited.RemoveAll(mine => mine.Document == document);
                        // A rolled-back change (a dry run, a conflict search) leaves documents flagged unsaved with the
                        // disk's text, and Visual Studio stops reloading them from disk: each gets one save. Some keep the
                        // flag however often they are saved, so it is not repeated.
                        if (change.SameAsDisk)
                            operations.SaveDocument(document);
                        else if (!dryRun)
                            edited.Add(change);
                    }
                });
            }

            // A save reaches Visual Studio after the edit's own changes, and one sent too early is lost: repeat it
            // until the disk has the document's text. Stop for a file someone else writes, or the user edits, meanwhile.
            async Task<List<string>> SaveAsync(DocumentOperationsImpl operations, List<EditedDocument> edited, List<string> kept)
            {
                var saved = new List<string>();
                var written = new List<string>();
                var typed = new List<string>();
                var deadline = DateTime.UtcNow + SaveTimeout;
                var pending = edited;
                while (pending.Count > 0 && DateTime.UtcNow < deadline)
                {
                    pending = await shellLocks.ExecuteOrQueueReadLockAsync(request.Lifetime, "ReSharperMcp.Save", () =>
                    {
                        var left = new List<EditedDocument>();
                        foreach (var document in pending)
                        {
                            if (document.Document.LastModificationStamp != document.Stamp)
                                typed.Add(document.Path);
                            else if (DiskSync.HasText(document.Path, document.Document.GetText()))
                                saved.Add(document.Path);
                            // Rewritten with its old text is not another program: a save that reached Visual Studio before the edit.
                            else if (DiskSync.WriteTime(document.Path) != document.DiskTime
                                     && !DiskSync.HasText(document.Path, document.DiskText))
                                written.Add(document.Path);
                            else
                            {
                                operations.SaveDocument(document.Document);
                                left.Add(document);
                            }
                        }

                        return left;
                    }).ConfigureAwait(false);
                    if (pending.Count > 0)
                        await Task.Delay(SavePoll).ConfigureAwait(false);
                }

                var notes = new List<string>();
                if (saved.Count > 0)
                    notes.Add($"saved {Listed(saved)}");
                if (pending.Count > 0)
                    notes.Add($"note: could not save {Listed(pending.Select(document => document.Path).ToList())}");
                if (written.Count > 0)
                    notes.Add($"note: not saved, because another program wrote them meanwhile: {Listed(written)}");
                if (typed.Count > 0)
                    notes.Add($"note: not saved, because they were edited in {Host.Name} meanwhile: {Listed(typed)}");
                if (kept.Count > 0)
                    notes.Add($"note: changed but not saved, because they already had unsaved edits in {Host.Name}: {Listed(kept)}");
                return notes;
            }

            // An edit applied to the IDE's old copy of a file would be saved over the newer text on disk.
            string Refusal(DiskReport disk)
            {
                if (tool is not IMcpEditTool || dryRun)
                    return null;

                if (disk.Stale.Count == 0)
                    return null;

                return $"Refused: {tool.Name} edits {Host.Name}'s copy of files and saves it, and {Host.Name}'s copy "
                    + $"of these differs from disk (unsaved edits in {Host.Name}, or not reloaded yet):"
                    + string.Concat(disk.Stale.Select(x => $"\n  {x}"))
                    + $"\nSave or revert unsaved edits in {Host.Name}, or re-run in a few seconds.";
            }
        }

        /// <summary>The 'wait' argument in seconds, from 0 to <see cref="McpToolExecution.MaxWaitSeconds"/>.</summary>
        internal static int Wait(JObject args) =>
            args["wait"] is JValue { Type: JTokenType.Integer or JTokenType.Float } value
            && double.TryParse(value.ToString(CultureInfo.InvariantCulture), NumberStyles.Float, CultureInfo.InvariantCulture,
                out var seconds)
            && !double.IsNaN(seconds)
                ? (int)Math.Min(Math.Max(seconds, 0), McpToolExecution.MaxWaitSeconds)
                : 0;

        private sealed class Ending : IDisposable
        {
            private readonly Action _end;
            public Ending(Action end) => _end = end;
            public void Dispose() => _end();
        }

        /// <summary>An unsaved document after an edit, as it was right after the edit.</summary>
        private sealed class EditedDocument
        {
            public EditedDocument(IDocument document, string path)
            {
                Document = document;
                Path = path;
                Stamp = document.LastModificationStamp;
                DiskTime = DiskSync.WriteTime(path);
                DiskText = DiskSync.Text(path);
                SameAsDisk = DiskText != null && DiskText == document.GetText();
            }

            public IDocument Document { get; }
            /// <summary>Flagged unsaved with the disk's text: saving only clears the flag.</summary>
            public bool SameAsDisk { get; }
            public string Path { get; }
            public ModificationStamp Stamp { get; }
            public DateTime DiskTime { get; }
            public string DiskText { get; }
        }

        /// <summary>
        /// A change that fails halfway can leave a file's syntax tree out of step with its document, which the rollback
        /// does not repair, and a later edit of that tree would write wrong text: such trees are dropped, and ReSharper
        /// parses the documents again. After a failure every file the change touched; after a rollback, those whose
        /// tree no longer has their document's text, or whose document has changes not parsed yet, as ReSharper asserts
        /// on reading such a tree.
        /// </summary>
        private static void Reparse(IPsiServices psi, IEnumerable<IPsiSourceFile> files, bool all)
        {
            foreach (var file in files.Where(file => file.IsValid()))
                if (all || !psi.Files.IsCommitted(file) || PsiHelpers.GetPsiFile(file)?.GetText() != file.Document.GetText())
                    psi.Files.InvalidatePsiFilesCache(file);
        }

        private static string FilePath(IDocument document, ISolution solution) =>
            document.GetPsiSourceFile(solution)?.GetLocation().FullPath ?? document.Moniker;

        private List<string> Notes(DiskReport disk, IReadOnlyList<string> requested)
        {
            var notes = new List<string>();
            if (disk.Stale.Count > 0)
                notes.Add($"note: {Host.Name}'s copy of {Listed(disk.Stale)} differs from disk (unsaved edits in {Host.Name}, "
                    + $"or not reloaded yet); results reflect {Host.Name}'s copy");

            var absent = disk.Absent.Where(requested.Contains).ToList();
            if (absent.Count > 0)
                notes.Add($"note: {Listed(absent)} {(absent.Count == 1 ? "is" : "are")} on disk but in no project yet");

            if (IsIndexing)
                notes.Add("(index still building — results may be incomplete)");

            return notes;
        }

        private string Listed(IReadOnlyList<string> files)
        {
            const int shown = 3;
            var listed = string.Join(", ", files.Take(shown).Select(_root.Relative));

            return files.Count > shown ? $"{files.Count} files ({listed}, +{files.Count - shown} more)" : listed;
        }

        private static object WithNotes(object result, List<string> notes)
        {
            if (notes.Count == 0)
                return result;

            var text = result as string ?? JsonConvert.SerializeObject(result, Formatting.Indented);

            return $"{text}\n\n{string.Join("\n", notes)}";
        }

        public void Dispose()
        {
            _shellComponent.UnregisterSolution(_solutionPath);
        }
    }
}
