using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using JetBrains.Application.Components;
using JetBrains.Application.Progress;
using JetBrains.DocumentManagers.Transactions;
using JetBrains.Lifetimes;
using JetBrains.ProjectModel;
using JetBrains.ReSharper.Feature.Services.Occurrences;
using JetBrains.ReSharper.Features.Inspections.AnalyzeReferences.RemoveUnused;
using JetBrains.ReSharper.Psi;
using JetBrains.Util;
using Newtonsoft.Json.Linq;

namespace ReSharperMcp.Tools
{
    /// <summary>
    /// ReSharper's Remove Unused References, run through its workflow without the page: the search the page starts,
    /// then the references it lists, all checked unless the call names some.
    /// </summary>
    public class RemoveUnusedReferencesTool : IMcpSelfTransactingWriteTool, IMcpEditTool
    {
        private readonly ISolution _solution;
        private readonly IComponentContainer _components;

        public RemoveUnusedReferencesTool(ISolution solution, IComponentContainer components)
        {
            _solution = solution;
            _components = components;
        }

        public string Name => "remove_unused_references";

        public string Description =>
            "Find the assembly, project and NuGet package references that no code of a project uses, and remove them, "
            + "through ReSharper's Remove Unused References. Set 'dryRun' to only list them, as 'project: kind name'. "
            + "'references' limits the removal to the names given. Check with inspect_code, minSeverity 'error', wait 60.";

        public object InputSchema => new
        {
            type = "object",
            properties = new
            {
                projects = new
                {
                    type = "array",
                    items = new { type = "string" },
                    description = "Project names. Omit for every project of the solution."
                },
                references = new
                {
                    type = "array",
                    items = new { type = "string" },
                    description = "Names of the references to remove, as the list shows them. Omit to remove every unused reference found."
                },
                dryRun = new { type = "boolean", description = "List the unused references without removing anything. Default: false." }
            }
        };

        public object Execute(JObject arguments)
        {
            var dryRun = arguments["dryRun"]?.Value<bool>() ?? false;
            var names = Strings(arguments["projects"]);
            var chosen = Strings(arguments["references"]);

            var all = _solution.GetAllProjects().Where(ProjectUtil.IsProjectFromUserView).ToList();
            var projects = names.Count == 0
                ? all
                : all.Where(project => names.Contains(project.Name, StringComparer.OrdinalIgnoreCase)).ToList();
            var unknown = names.Where(name => all.All(project => !project.Name.Equals(name, StringComparison.OrdinalIgnoreCase))).ToList();
            if (unknown.Count > 0)
                return new { error = $"No project named {string.Join(", ", unknown.Select(name => $"'{name}'"))}." };
            if (projects.Count == 0)
                return new { error = "The solution has no project." };

            using var context = CompilationContextCookie.GetExplicitUniversalContextIfNotSet();
            using var lifetime = new LifetimeDefinition();
            var dataContext = HeadlessContext.Create(_solution, _components, projects.Cast<IProjectModelElement>().ToArray(), lifetime.Lifetime);
            var workflow = new RemoveUnusedReferencesWorkflow(_solution, "ReSharperMcp.RemoveUnusedReferences") { WorkflowExecuterLifetime = lifetime.Lifetime };
            if (!workflow.IsAvailable(dataContext) || !workflow.Initialize(dataContext))
                return new { error = "Remove Unused References is not available for these projects." };
            // What the page runs when it opens.
            if (!workflow.SearchUnusedModules(NullProgressIndicator.Create()))
                return new { error = "ReSharper stopped the search for unused references." };

            var unused = workflow.AllUnusedAssemblyReferencePresentations.Select(occurrence => (Occurrence: occurrence, Line: Line(occurrence)))
                .Where(item => item.Line != null).ToList();
            var text = new StringBuilder().AppendLine($"{unused.Count} unused reference{(unused.Count == 1 ? "" : "s")} in {projects.Count} project{(projects.Count == 1 ? "" : "s")}:");
            foreach (var item in unused.OrderBy(item => item.Line.Project).ThenBy(item => item.Line.Kind).ThenBy(item => item.Line.Name))
                text.AppendLine($"  {item.Line.Project}: {item.Line.Kind} {item.Line.Name}");
            if (dryRun || unused.Count == 0)
                return text.Append(dryRun ? "dry run: nothing changed." : "nothing to remove.").ToString();

            var selected = chosen.Count == 0
                ? unused
                : unused.Where(item => chosen.Contains(item.Line.Name, StringComparer.OrdinalIgnoreCase)).ToList();
            var missing = chosen.Where(name => unused.All(item => !item.Line.Name.Equals(name, StringComparison.OrdinalIgnoreCase))).ToList();
            if (missing.Count > 0)
                return text.Append($"not removed: not in the list: {string.Join(", ", missing)}.").ToString();
            workflow.SelectedOccurrences = selected.Select(item => item.Occurrence).ToList();

            using var transaction = _solution.CreateTransactionCookie(DefaultAction.Rollback, "ReSharperMcp.remove_unused_references", NullProgressIndicator.Create());
            if (!workflow.PreExecute(NullProgressIndicator.Create()))
                return text.Append("not removed: ReSharper stopped before the change.").ToString();
            if (!PsiHelpers.ExecuteConditionally(_solution.GetPsiServices(), () => workflow.Execute(NullProgressIndicator.Create()), "ReSharperMcp.remove_unused_references"))
                return text.Append("not removed: ReSharper did not complete the refactoring.").ToString();
            // PostExecute removes the references, a project change outside the PSI transaction.
            if (!workflow.PostExecute(NullProgressIndicator.Create()))
                return text.Append("not removed: ReSharper could not remove the references.").ToString();
            var committed = PsiHelpers.Committed(transaction.Commit(NullProgressIndicator.Create()));
            if (!committed.Successful)
                return text.Append($"not removed: the change could not be committed. {committed.EnsureWritableMessage}").ToString();
            return text.Append($"removed {selected.Count}.").ToString();
        }

        private static List<string> Strings(JToken token) =>
            (token as JArray)?.Select(item => item.ToString().Trim()).Where(item => item.Length > 0).ToList() ?? new List<string>();

        private sealed class Entry
        {
            public string Project, Kind, Name;
        }

        private static Entry Line(IOccurrence occurrence) => occurrence switch
        {
            PackageReferenceOccurrence package when package.GetProject() is { } project =>
                new Entry { Project = project.Name, Kind = "package", Name = package.PackageId.ToString() },
            ModuleReferenceOccurrence module when module.Reference?.GetProject() is { } project =>
                new Entry { Project = project.Name, Kind = module.Reference is IProjectToProjectReference ? "project" : "assembly", Name = module.Name },
            _ => null
        };
    }
}
