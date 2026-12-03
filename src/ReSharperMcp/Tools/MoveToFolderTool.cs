using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using JetBrains.Application.Components;
using JetBrains.Application.Progress;
using JetBrains.DocumentManagers.Transactions;
using JetBrains.Lifetimes;
using JetBrains.ProjectModel;
using JetBrains.ReSharper.Feature.Services.Refactorings.Conflicts;
using JetBrains.ReSharper.Psi;
using JetBrains.ReSharper.Refactorings.Move.Common;
using JetBrains.ReSharper.Refactorings.Move.MoveToFolder;
using JetBrains.ReSharper.Refactorings.Move.MoveToFolder.Impl;
using JetBrains.Util;
using Newtonsoft.Json.Linq;

namespace ReSharperMcp.Tools
{
    /// <summary>
    /// ReSharper's Move to Folder, run through its workflow the way the refactoring executer does, without the dialog:
    /// the data provider supplies the target folder and options, conflicts go to the result, and a solution transaction
    /// makes a dry run, or a refusal on conflicts, leave no trace.
    /// </summary>
    public class MoveToFolderTool : IMcpSelfTransactingWriteTool, IMcpEditTool
    {
        private readonly ISolution _solution;
        private readonly IComponentContainer _components;

        public MoveToFolderTool(ISolution solution, IComponentContainer components)
        {
            _solution = solution;
            _components = components;
        }

        public string Name => "move_to_folder";

        public string Description =>
            "Move files of one project to another folder through ReSharper's Move to Folder: they move on "
            + "disk and in the project, their namespaces follow the new folder (unless 'fixNamespaces' is false), and "
            + "every file that uses their types gets the using directives it needs. A missing target folder is created; a "
            + "file name the target already has is refused. Conflicts (code that would lose access in another project) are "
            + "reported as 'severity: description  path:line', and nothing moves unless 'force' is true. Set 'dryRun' to "
            + "see them without changing anything. Check with inspect_code, minSeverity 'error', wait 60.";

        public object InputSchema => new
        {
            type = "object",
            properties = new
            {
                filePaths = new { type = "array", items = new { type = "string" }, description = "Files to move, all in one project." },
                filePath = new { type = "string", description = "A single file to move. Alternative to filePaths." },
                folder = new { type = "string", description = "Target folder, as a path (e.g. 'src/MyProject/Services'); in the same or another project." },
                fixNamespaces = new { type = "boolean", description = "Change the namespaces of the moved types to match the target folder. Default: true." },
                dryRun = new { type = "boolean", description = "Report conflicts without changing anything. Default: false." },
                force = new { type = "boolean", description = "Move even when ReSharper reports conflicts. Default: false." }
            },
            required = new[] { "folder" }
        };

        public object Execute(JObject arguments)
        {
            var dryRun = arguments["dryRun"]?.Value<bool>() ?? false;
            var force = arguments["force"]?.Value<bool>() ?? false;
            var fixNamespaces = arguments["fixNamespaces"]?.Value<bool>() ?? true;
            var root = SolutionRoot.Of(_solution);
            var paths = FileArguments.Of(arguments);
            var folder = arguments["folder"]?.ToString();
            if (paths.Count == 0)
                return new { error = "Pass 'filePaths': the files to move." };
            if (string.IsNullOrWhiteSpace(folder))
                return new { error = "Pass 'folder': the folder to move them to." };

            var items = new List<IProjectFile>();
            foreach (var path in paths)
            {
                var absolute = root.Absolute(path);
                var item = Item(absolute);
                if (item == null)
                    return new { error = Directory.Exists(absolute)
                        ? $"'{path}' is a folder; move_to_folder moves files: pass the files in it."
                        : $"'{path}' is not a file of a project in the solution." };
                items.Add(item);
            }

            if (items.Select(item => item.GetProject()).Distinct().Count() > 1)
                return new { error = "The files to move must all belong to one project; move each project's separately." };

            var targetPath = root.Absolute(folder);
            var target = Folder(targetPath);
            var owner = target?.GetProject() ?? Owner(targetPath);
            if (owner == null)
                return new { error = $"'{folder}' is not inside a project directory." };
            // Files moved there could not be saved, and Visual Studio may stop to ask a question.
            if (target != null && !Directory.Exists(target.Location.FullPath))
                return new { error = $"'{root.Relative(targetPath)}' is a folder of project '{owner.Name}' but is missing on disk; create the directory, or remove the folder from the project, first." };
            if (target != null && items.FirstOrDefault(item => item.ParentFolder == target) is { } already)
                return new { error = $"'{root.Relative(already.Location.FullPath)}' is already in '{root.Relative(targetPath)}'." };

            // With force, ReSharper writes a moved file over a file of the same name in the target.
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var item in items)
            {
                var fileName = item.Location.Name;
                if (!names.Add(fileName))
                    return new { error = $"Two of the files are named '{fileName}'; a folder can hold only one." };
                var existing = Path.Combine(targetPath, fileName);
                if (File.Exists(existing) || Directory.Exists(existing)
                    || target != null && target.GetSubItems().Any(sub => string.Equals(sub.Name, fileName, StringComparison.OrdinalIgnoreCase)))
                    return new { error = $"'{root.Relative(targetPath)}' already has '{fileName}'; rename one of them first." };
            }

            var sources = items.Select(item => item.ParentFolder).Where(source => source is not null and not IProject).Distinct().ToList();
            using var context = CompilationContexts.For(items.Select(item => item.ToSourceFile()).FirstOrDefault(file => file != null));
            using var lifetime = new LifetimeDefinition();
            var dataContext = HeadlessContext.Create(_solution, _components, items.Cast<IProjectModelElement>().ToArray(), lifetime.Lifetime);
            var workflow = new MoveToFolderWorkflow(_solution, "ReSharperMcp.MoveToFolder") { WorkflowExecuterLifetime = lifetime.Lifetime };
            if (!workflow.IsAvailable(dataContext) || !workflow.Initialize(dataContext))
                return new { error = "Move to Folder is not available for these files." };

            var text = new StringBuilder().Append("move to folder ").Append(root.Relative(targetPath))
                .AppendLine(target == null ? " (new folder)" : "");
            foreach (var item in items)
                text.Append("  ").AppendLine(root.Relative(item.Location.FullPath));

            // A new folder joins the project inside the transaction, so a dry run or a refusal removes it again.
            using var transaction = _solution.CreateTransactionCookie(DefaultAction.Rollback, "ReSharperMcp.move_to_folder", NullProgressIndicator.Create());
            target ??= MoveUtil.CreateProjectFolderFromFullPath(_solution, ProjectPath(owner, targetPath));
            if (target == null)
                return new { error = $"'{root.Relative(targetPath)}' could not be created in project '{owner.Name}'." };
            if (workflow.DataModel.RootHierarchyItems.Select(item => item.GetCanMoveToProjectFolderError(target, workflow))
                    .FirstOrDefault(message => !string.IsNullOrEmpty(message)) is { } refused)
                return new { error = refused };

            // The provider takes the place of the dialog; with it, the first page commits itself and collects the conflicts.
            workflow.SetDataProvider(new MoveToFolderDataProvider(fixNamespaces, true, target, new List<string>(), new List<string>()));
            for (var page = workflow.FirstPendingRefactoringPage; page != null; page = page.Commit(NullProgressIndicator.Create()))
                if (!page.Initialize(NullProgressIndicator.Create()))
                    return text.Append($"not moved: Move to Folder stopped at '{page.Title}'.").ToString();

            var executer = workflow.Executer;
            var conflicts = RefactoringConflicts.Lines(executer?.Conflicts ?? Enumerable.Empty<IConflict>(), _solution);
            if (conflicts.Count > 0)
            {
                text.AppendLine($"conflicts ({conflicts.Count}):");
                foreach (var conflict in conflicts)
                    text.Append("  ").AppendLine(conflict);
            }

            if (executer == null)
                return text.Append("not moved: ReSharper did not prepare the move.").ToString();
            if (dryRun)
                return text.Append("dry run: nothing changed.").ToString();
            if (conflicts.Count > 0 && !force)
                return text.Append("not moved: resolve the conflicts first, or pass force: true.").ToString();

            // As ReSharper's executer does: files move first, then the code changes in a PSI transaction.
            if (!workflow.PreExecute(NullProgressIndicator.Create()))
                return text.Append("not moved: ReSharper stopped before moving the files.").ToString();
            if (!PsiHelpers.ExecuteConditionally(_solution.GetPsiServices(), () => workflow.Execute(NullProgressIndicator.Create()), "ReSharperMcp.move_to_folder"))
                return text.Append("not moved: ReSharper did not complete the refactoring.").ToString();
            if (!workflow.PostExecute(NullProgressIndicator.Create()))
                return text.Append("not moved: ReSharper stopped after the change, which was rolled back.").ToString();
            var committed = PsiHelpers.Committed(transaction.Commit(NullProgressIndicator.Create()));
            if (!committed.Successful)
                return text.Append($"not moved: the change could not be committed. {committed.EnsureWritableMessage}").ToString();

            workflow.SuccessfulFinish(NullProgressIndicator.Create());
            text.Append("moved.");
            foreach (var emptied in sources.Where(source => source.IsValid() && source.GetSubItems().Count == 0))
                text.AppendLine().Append($"note: '{root.Relative(emptied.Location.FullPath)}' is empty now; it stays in the project.");
            return text.ToString();
        }

        // ponytail: files only. A folder keeps its hierarchy only through ReSharper's hierarchical executer, which moves
        // files through Visual Studio's project system; there its save request timed out. A folder's files can be passed.
        private IProjectFile Item(string path) =>
            path == null
                ? null
                : _solution.FindProjectItemsByLocation(VirtualFileSystemPath.Parse(path, InteractionContext.SolutionContext))
                    .OfType<IProjectFile>()
                    .FirstOrDefault(file => file.GetProject() is { } project && ProjectUtil.IsProjectFromUserView(project));

        private IProjectFolder Folder(string path) =>
            path == null
                ? null
                : _solution.FindProjectItemsByLocation(VirtualFileSystemPath.Parse(path, InteractionContext.SolutionContext))
                      .OfType<IProjectFolder>()
                      .FirstOrDefault()
                  ?? Projects().FirstOrDefault(project => Same(project.Location.FullPath, path));

        /// <summary>The project whose directory holds <paramref name="path"/>, the innermost one.</summary>
        private IProject Owner(string path) =>
            path == null
                ? null
                : Projects()
                    .Where(project => !project.Location.IsEmpty && Within(path, project.Location.FullPath))
                    .OrderByDescending(project => project.Location.FullPath.Length)
                    .FirstOrDefault();

        private IEnumerable<IProject> Projects() => _solution.GetAllProjects().Where(ProjectUtil.IsProjectFromUserView);

        /// <summary>The target as the dialog writes it: the project's name, then the folders under it.</summary>
        private static string ProjectPath(IProject project, string path)
        {
            var relative = path.Substring(project.Location.FullPath.TrimEnd(Path.DirectorySeparatorChar).Length)
                .Trim(Path.DirectorySeparatorChar);
            return relative.Length == 0 ? project.Name : project.Name + Path.DirectorySeparatorChar + relative;
        }

        private static bool Within(string path, string directory) =>
            Same(path, directory)
            || path.StartsWith(directory.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

        private static bool Same(string a, string b) =>
            string.Equals(a.TrimEnd(Path.DirectorySeparatorChar), b.TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase);
    }
}
