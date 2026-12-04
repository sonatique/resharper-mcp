using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text;
using JetBrains.Application.Components;
using JetBrains.Application.Progress;
using JetBrains.DocumentManagers.Transactions;
using JetBrains.Lifetimes;
using JetBrains.ProjectModel;
using JetBrains.ReSharper.Psi;
using JetBrains.ReSharper.Psi.Resolve;
using JetBrains.ReSharper.Psi.Tree;
using JetBrains.ReSharper.Refactorings.SafeDeleteFolder;
using JetBrains.Util;
using Newtonsoft.Json.Linq;

namespace ReSharperMcp.Tools
{
    /// <summary>
    /// ReSharper's Safe Delete on folders and files, run through its workflow without the dialog: the usage search the
    /// page runs on commit is run here, and nothing is deleted while code outside them uses what they declare.
    /// </summary>
    public class SafeDeleteFolderTool : IMcpSelfTransactingWriteTool, IMcpEditTool
    {
        // The usages found outside the deleted items, by the element they use: the conflicts page lists them.
        private static readonly FieldInfo ConflictReferences = typeof(SafeDeleteFolderWorkflow).GetField("myConflictReferences", BindingFlags.Instance | BindingFlags.NonPublic);

        private readonly ISolution _solution;
        private readonly IComponentContainer _components;

        public SafeDeleteFolderTool(ISolution solution, IComponentContainer components)
        {
            _solution = solution;
            _components = components;
        }

        public string Name => "safe_delete_folder";

        public string Description =>
            "Delete folders and files of a project, from the project and from disk, through ReSharper's Safe Delete: refused "
            + "while code outside them uses a type or member they declare; each such usage is listed as 'path:line: code'. "
            + "Usings of namespaces left empty are removed. Set 'dryRun' to see the usages without deleting anything. "
            + "Check with inspect_code, minSeverity 'error', wait 60.";

        public object InputSchema => new
        {
            type = "object",
            properties = new
            {
                paths = new
                {
                    type = "array",
                    items = new { type = "string" },
                    description = "Folder and file paths (absolute or relative)."
                },
                dryRun = new { type = "boolean", description = "List the usages without deleting anything. Default: false." }
            },
            required = new[] { "paths" }
        };

        public object Execute(JObject arguments)
        {
            var dryRun = arguments["dryRun"]?.Value<bool>() ?? false;
            var paths = (arguments["paths"] as JArray)?.Select(item => item.ToString().Trim()).Where(item => item.Length > 0).ToList()
                        ?? new List<string>();
            if (paths.Count == 0)
                return new { error = "Pass 'paths': the folders or files to delete." };

            var root = SolutionRoot.Of(_solution);
            var items = new List<IProjectModelElement>();
            foreach (var item in paths)
            {
                var path = root.Absolute(item);
                var found = path == null
                    ? new List<IProjectItem>()
                    : _solution.FindProjectItemsByLocation(VirtualFileSystemPath.Parse(path, InteractionContext.SolutionContext))
                        .Where(element => element is IProjectFolder or IProjectFile && element.GetProject() is { } owner && ProjectUtil.IsProjectFromUserView(owner))
                        .ToList();
                if (found.Count == 0)
                    return new { error = $"'{item}' is not a folder or file of a project." };
                items.AddRange(found);
            }

            using var context = CompilationContextCookie.GetExplicitUniversalContextIfNotSet();
            using var lifetime = new LifetimeDefinition();
            var dataContext = HeadlessContext.Create(_solution, _components, items.Distinct().ToArray(), lifetime.Lifetime);
            var workflow = new SafeDeleteFolderWorkflow(_solution, "ReSharperMcp.SafeDeleteFolder") { WorkflowExecuterLifetime = lifetime.Lifetime };
            if (!workflow.IsAvailable(dataContext) || !workflow.Initialize(dataContext))
                return new { error = "Safe Delete is not available for these items." };

            var deleted = workflow.IncludedProjectFiles.Select(info => info.ProjectItem).Where(item => item.IsValid()).ToList();
            var text = new StringBuilder().AppendLine($"safe delete {deleted.Count} item{(deleted.Count == 1 ? "" : "s")}:");
            foreach (var item in deleted.Where(item => !deleted.Contains(item.ParentFolder)))
                text.Append("  ").AppendLine(root.Relative(item.Location.FullPath));

            // What the page runs on commit: the usage search, which returns the conflicts page when it finds any.
            var conflicts = workflow.CommitFirstPage(NullProgressIndicator.Create()) != null;
            var usages = (ConflictReferences?.GetValue(workflow) as OneToSetMap<IDeclaredElement, IReference>)?.Values
                .Select(reference => Usage(reference, root)).Where(line => line != null).Distinct().ToList() ?? new List<string>();
            if (conflicts)
            {
                text.AppendLine($"used elsewhere ({usages.Count}):");
                foreach (var usage in usages)
                    text.Append("  ").AppendLine(usage);
                return text.Append(dryRun ? "dry run: nothing changed." : "not deleted: remove these usages first.").ToString();
            }
            if (dryRun)
                return text.Append("dry run: nothing changed.").ToString();

            using var transaction = _solution.CreateTransactionCookie(DefaultAction.Rollback, "ReSharperMcp.safe_delete_folder", NullProgressIndicator.Create());
            if (!workflow.PreExecute(NullProgressIndicator.Create()))
                return text.Append("not deleted: ReSharper stopped before the change.").ToString();
            if (!PsiHelpers.ExecuteConditionally(_solution.GetPsiServices(), () => workflow.Execute(NullProgressIndicator.Create()), "ReSharperMcp.safe_delete_folder"))
                return text.Append("not deleted: ReSharper did not complete the refactoring.").ToString();
            // PostExecute removes the items, a project change outside the PSI transaction.
            if (!workflow.PostExecute(NullProgressIndicator.Create()))
                return text.Append("not deleted: ReSharper could not remove the items.").ToString();
            var committed = PsiHelpers.Committed(transaction.Commit(NullProgressIndicator.Create()));
            if (!committed.Successful)
                return text.Append($"not deleted: the change could not be committed. {committed.EnsureWritableMessage}").ToString();
            workflow.SuccessfulFinish(NullProgressIndicator.Create());
            return text.Append("deleted.").ToString();
        }

        private static string Usage(IReference reference, SolutionRoot root)
        {
            var node = reference.GetTreeNode();
            var file = node.GetSourceFile()?.GetLocation().FullPath;
            if (file == null) return null;
            var line = node.GetDocumentStartOffset().ToDocumentCoords().Line;
            var code = node.GetDocumentStartOffset().Document.GetLineText(line).Trim();
            return $"{root.Relative(file)}:{(int)line + 1}: {code}";
        }
    }
}
