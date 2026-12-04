using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using JetBrains.Application.Components;
using JetBrains.Application.Progress;
using JetBrains.DocumentManagers.Transactions;
using JetBrains.Lifetimes;
using JetBrains.ProjectModel;
using JetBrains.ReSharper.Psi;
using JetBrains.ReSharper.Refactorings.Move.Impl;
using JetBrains.ReSharper.Refactorings.Move.MoveIntoMatchingFile;
using JetBrains.ReSharper.Refactorings.Move.MoveIntoMatchingFile.Impl;
using JetBrains.Util;
using Newtonsoft.Json.Linq;

namespace ReSharperMcp.Tools
{
    /// <summary>
    /// ReSharper's Move Types into Matching Files, run through its workflow without the dialog: a data provider takes the
    /// place of the page, the collector the page sequence builds is built here, and a solution transaction makes a
    /// refusal on conflicts, or a failure, leave no trace.
    /// </summary>
    public class MoveIntoMatchingFilesTool : IMcpSelfTransactingWriteTool, IMcpEditTool
    {
        private readonly ISolution _solution;
        private readonly IComponentContainer _components;

        public MoveIntoMatchingFilesTool(ISolution solution, IComponentContainer components)
        {
            _solution = solution;
            _components = components;
        }

        public string Name => "move_into_matching_files";

        public string Description =>
            "Give each type its own file named after it, through ReSharper's Move Types into Matching Files: in the "
            + "projects, folders and files of 'scope', types sharing a file move to new files next to it, and a file "
            + "holding one type of another name is renamed. Nested types stay. Lists each move. Conflicts are reported, "
            + "and nothing changes while there are any. Set 'dryRun' to see the moves without changing anything. Check "
            + "with inspect_code, minSeverity 'error', wait 60.";

        public object InputSchema => new
        {
            type = "object",
            properties = new
            {
                scope = new
                {
                    type = "array",
                    items = new { type = "string" },
                    description = "Project names, or folder and file paths (absolute or relative)."
                },
                dryRun = new { type = "boolean", description = "List the moves and conflicts without changing anything. Default: false." }
            },
            required = new[] { "scope" }
        };

        public object Execute(JObject arguments)
        {
            var dryRun = arguments["dryRun"]?.Value<bool>() ?? false;
            var scope = (arguments["scope"] as JArray)?.Select(item => item.ToString().Trim()).Where(item => item.Length > 0).ToList()
                        ?? new List<string>();
            if (scope.Count == 0)
                return new { error = "Pass 'scope': the projects, folders or files whose types to move into matching files." };

            var root = SolutionRoot.Of(_solution);
            var elements = new List<IProjectModelElement>();
            foreach (var item in scope)
            {
                var project = _solution.GetAllProjects().Where(ProjectUtil.IsProjectFromUserView)
                    .FirstOrDefault(x => string.Equals(x.Name, item, StringComparison.OrdinalIgnoreCase));
                if (project != null)
                {
                    elements.Add(project);
                    continue;
                }

                var path = root.Absolute(item);
                var found = path == null
                    ? new List<IProjectItem>()
                    : _solution.FindProjectItemsByLocation(VirtualFileSystemPath.Parse(path, InteractionContext.SolutionContext))
                        .Where(element => element.GetProject() is { } owner && ProjectUtil.IsProjectFromUserView(owner))
                        .ToList();
                if (found.Count == 0)
                    return new { error = $"'{item}' is not a project, folder or file of the solution." };
                elements.AddRange(found);
            }

            using var lifetime = new LifetimeDefinition();
            var dataContext = HeadlessContext.Create(_solution, _components, elements.Distinct().ToArray(), lifetime.Lifetime);
            var workflow = new MoveIntoMatchingFilesWorkflow(_solution, "ReSharperMcp.MoveIntoMatchingFiles") { WorkflowExecuterLifetime = lifetime.Lifetime };
            // The page's defaults: types, enums and delegates move, and files are renamed.
            workflow.SetDataProvider(new MoveIntoMatchingFilesDataProvider(true, true, true, true, new List<string>()));
            // The scope has no one file to take the context from; ReSharper runs every action in this one.
            using var context = CompilationContextCookie.GetExplicitUniversalContextIfNotSet();
            if (!workflow.IsAvailable(dataContext) || !workflow.Initialize(dataContext))
                return new { error = "Move Types into Matching Files is not available for this scope: it needs files with types." };

            // What the page sequence does after the page.
            var collector = workflow.Collector = new MoveIntoMatchingFilesCollector(workflow);
            collector.Commit(workflow.DataModel.ProjectFiles, NullProgressIndicator.Create());
            collector.AssignProperLocations(NullProgressIndicator.Create());
            var moves = collector.AllImproperDelclarations().Where(move => move.ShouldBeMoved || move.MustRename).ToList();
            if (moves.Count == 0)
                return "Every type in scope is already in a file of its name.";

            var text = new StringBuilder().AppendLine($"move into matching files: {moves.Count} type{(moves.Count == 1 ? "" : "s")}");
            foreach (var move in moves)
                text.Append("  ").Append((move.TypeDeclaration.DeclaredElement as ITypeElement)?.GetClrName().FullName ?? move.TypeDeclaration.DeclaredName)
                    .Append("  ").Append(root.Relative(move.ProjectFile.Location.FullPath))
                    .Append(move.MustRename ? " renamed " : " to ")
                    .AppendLine(root.Relative((move.TargetLocation ?? move.ProjectFile.Location.Directory.Combine(move.ProperName)).FullPath));
            var conflicts = RefactoringConflicts.Lines(collector.GetConflicts(), _solution);
            if (conflicts.Count > 0)
            {
                text.AppendLine($"conflicts ({conflicts.Count}):");
                foreach (var conflict in conflicts)
                    text.Append("  ").AppendLine(conflict);
                return text.Append(dryRun ? "dry run: nothing changed." : "not moved: resolve the conflicts first.").ToString();
            }
            if (dryRun)
                return text.Append("dry run: nothing changed.").ToString();

            using var transaction = _solution.CreateTransactionCookie(DefaultAction.Rollback, "ReSharperMcp.move_into_matching_files", NullProgressIndicator.Create());
            // PreExecute creates the files and PostExecute renames them: project changes, outside the PSI transaction.
            if (!workflow.PreExecute(NullProgressIndicator.Create()))
                return text.Append("not moved: ReSharper could not create the files.").ToString();
            if (!PsiHelpers.ExecuteConditionally(_solution.GetPsiServices(), () => workflow.Execute(NullProgressIndicator.Create()), "ReSharperMcp.move_into_matching_files"))
                return text.Append("not moved: ReSharper did not complete the refactoring.").ToString();
            if (!workflow.PostExecute(NullProgressIndicator.Create()))
                return text.Append("not moved: ReSharper could not rename the files.").ToString();
            var committed = PsiHelpers.Committed(transaction.Commit(NullProgressIndicator.Create()));
            if (!committed.Successful)
                return text.Append($"not moved: the change could not be committed. {committed.EnsureWritableMessage}").ToString();

            workflow.SuccessfulFinish(NullProgressIndicator.Create());
            return text.Append("moved.").ToString();
        }
    }
}
