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
using JetBrains.ReSharper.Psi.Files;
using JetBrains.ReSharper.Psi.Tree;
using JetBrains.ReSharper.Refactorings.Move.AdjustNamespaces;
using JetBrains.ReSharper.Refactorings.Move.AdjustNamespaces.Impl;
using JetBrains.Util;
using Newtonsoft.Json.Linq;

namespace ReSharperMcp.Tools
{
    /// <summary>
    /// ReSharper's Adjust Namespaces, run through its workflow without the dialog: the data provider takes the place of
    /// the page and receives the conflicts, and the change is rolled back for a dry run or a refusal on conflicts.
    /// </summary>
    public class AdjustNamespacesTool : IMcpSelfTransactingWriteTool, IMcpEditTool
    {
        private readonly ISolution _solution;
        private readonly IComponentContainer _components;

        public AdjustNamespacesTool(ISolution solution, IComponentContainer components)
        {
            _solution = solution;
            _components = components;
        }

        public string Name => "adjust_namespaces";

        public string Description =>
            "Make namespaces match folders through ReSharper's Adjust Namespaces: in the projects, folders and files of "
            + "'scope', each namespace declaration that differs from its folder's namespace changes, and every file that "
            + "uses the types gets the using directives it needs. Lists each file with its namespaces before and after. "
            + "Conflicts (a partial type whose parts would end up in different namespaces) are listed, and nothing "
            + "changes unless 'force' is true. Set 'dryRun' to see it all without changing anything. Check with "
            + "inspect_code, minSeverity 'error', wait 60.";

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
                dryRun = new { type = "boolean", description = "Report the changes and conflicts without changing anything. Default: false." },
                force = new { type = "boolean", description = "Change even when ReSharper reports conflicts. Default: false." }
            },
            required = new[] { "scope" }
        };

        public object Execute(JObject arguments)
        {
            var dryRun = arguments["dryRun"]?.Value<bool>() ?? false;
            var force = arguments["force"]?.Value<bool>() ?? false;
            var scope = (arguments["scope"] as JArray)?.Select(item => item.ToString().Trim()).Where(item => item.Length > 0).ToList()
                        ?? new List<string>();
            if (scope.Count == 0)
                return new { error = "Pass 'scope': the projects, folders or files whose namespaces to adjust." };

            var root = SolutionRoot.Of(_solution);
            var elements = new List<IProjectModelElement>();
            foreach (var item in scope)
            {
                var project = Projects().FirstOrDefault(x => string.Equals(x.Name, item, StringComparison.OrdinalIgnoreCase));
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
            var provider = new AdjustNamespacesDataProvider(new List<string>());
            var workflow = new AdjustNamespacesWorkflow(_solution, "ReSharperMcp.AdjustNamespaces") { WorkflowExecuterLifetime = lifetime.Lifetime };
            workflow.SetDataProvider(provider);
            // The scope has no one file to take the context from; ReSharper runs every action in this one.
            using (CompilationContextCookie.GetExplicitUniversalContextIfNotSet())
                if (!workflow.IsAvailable(dataContext) || !workflow.Initialize(dataContext))
                    return new { error = "Adjust Namespaces is not available for this scope." };

            var files = workflow.Model.ProjectFilesWithProblems
                .Where(info => info.Included)
                .Select(info => info.ProjectItem)
                .OfType<IProjectFile>()
                .Distinct()
                .ToList();
            if (files.Count == 0)
                return "The namespaces in scope already match their folders.";

            var before = files.ToDictionary(file => file, Namespaces);
            var after = new Dictionary<IProjectFile, string>();
            using var context = CompilationContexts.For(files[0].ToSourceFile());
            using var transaction = _solution.CreateTransactionCookie(DefaultAction.Rollback, "ReSharperMcp.adjust_namespaces", NullProgressIndicator.Create());
            var executed = false;
            if (!workflow.PreExecute(NullProgressIndicator.Create()))
                return "not changed: ReSharper stopped before the change.";
            // The conflicts come with the change itself: it is rolled back unless it may stay.
            var kept = PsiHelpers.ExecuteConditionally(_solution.GetPsiServices(), () =>
            {
                executed = workflow.Execute(NullProgressIndicator.Create());
                foreach (var file in files)
                    after[file] = Namespaces(file);
                return executed && !dryRun && (force || provider.Conflicts.Count == 0);
            }, "ReSharperMcp.adjust_namespaces");

            var text = new StringBuilder().AppendLine($"adjust namespaces in {files.Count} file{(files.Count == 1 ? "" : "s")}:");
            foreach (var file in files)
                text.Append("  ").Append(root.Relative(file.Location.FullPath)).Append(": ").Append(before[file])
                    .Append(" becomes ").AppendLine(after.TryGetValue(file, out var names) ? names : "?");
            var conflicts = provider.Conflicts.Distinct().ToList();
            if (conflicts.Count > 0)
            {
                text.AppendLine($"conflicts ({conflicts.Count}):");
                foreach (var conflict in conflicts)
                    text.Append("  ").AppendLine(conflict);
            }

            if (!executed)
                return text.Append("not changed: ReSharper did not complete the refactoring.").ToString();
            if (dryRun)
                return text.Append("dry run: nothing changed.").ToString();
            if (!kept)
                return text.Append("not changed: resolve the conflicts first, or pass force: true.").ToString();
            if (!workflow.PostExecute(NullProgressIndicator.Create()))
                return text.Append("not changed: ReSharper stopped after the change, which was rolled back.").ToString();
            var committed = PsiHelpers.Committed(transaction.Commit(NullProgressIndicator.Create()));
            if (!committed.Successful)
                return text.Append($"not changed: the change could not be committed. {committed.EnsureWritableMessage}").ToString();

            workflow.SuccessfulFinish(NullProgressIndicator.Create());
            return text.Append("changed.").ToString();
        }

        private IEnumerable<IProject> Projects() => _solution.GetAllProjects().Where(ProjectUtil.IsProjectFromUserView);

        /// <summary>The namespaces a file declares, as ReSharper's tree has them now.</summary>
        private static string Namespaces(IProjectFile file)
        {
            var names = new List<string>();
            foreach (var source in file.ToSourceFiles())
            foreach (var psiFile in source.GetPsiFiles<KnownLanguage>(PsiLanguageCategories.Primary))
            foreach (var declaration in psiFile.Descendants<INamespaceDeclaration>())
                if (declaration.DeclaredElement?.QualifiedName is { Length: > 0 } name && !names.Contains(name))
                    names.Add(name);
            return names.Count == 0 ? "(global)" : string.Join(", ", names);
        }
    }
}
