using System.Linq;
using System.Text;
using JetBrains.Application.Components;
using JetBrains.Application.Progress;
using JetBrains.DocumentManagers.Transactions;
using JetBrains.Lifetimes;
using JetBrains.ProjectModel;
using JetBrains.ReSharper.Feature.Services.Refactorings.Conflicts;
using JetBrains.ReSharper.Psi;
using JetBrains.ReSharper.Refactorings.UseBaseType;
using JetBrains.Util;
using Newtonsoft.Json.Linq;

namespace ReSharperMcp.Tools
{
    /// <summary>
    /// ReSharper's Use Base Type where Possible, run through its workflow without the dialog: a data provider makes the
    /// workflow skip the page, the model gets the base type the page would select, and a solution transaction makes a dry
    /// run, or a refusal on conflicts, leave no trace.
    /// </summary>
    public class UseBaseTypeTool : IMcpSelfTransactingWriteTool, IMcpEditTool
    {
        private readonly ISolution _solution;
        private readonly IComponentContainer _components;

        public UseBaseTypeTool(ISolution solution, IComponentContainer components)
        {
            _solution = solution;
            _components = components;
        }

        public string Name => "use_base_type";

        public string Description =>
            "Replace a type with one of its base types or interfaces wherever the code allows, through ReSharper's Use Base "
            + "Type where Possible: variables, parameters, fields and return types that use only what the base type has. "
            + "'baseType' names it; with one candidate it is the default. 'changeIs' and 'changeTypeOf' also change 'is' "
            + "checks and typeof. Conflicts are reported as 'severity: description  path:line', and nothing changes while "
            + "there are any. Set 'dryRun' to see them without changing code. Provide symbolName or filePath+line+column of "
            + "the type. Check with inspect_code, minSeverity 'error', wait 60.";

        public object InputSchema => new
        {
            type = "object",
            properties = new
            {
                symbolName = new { type = "string", description = "Type whose usages change (e.g. 'FileLogger'). Alternative to filePath+line+column." },
                filePath = new { type = "string", description = "Path to the file containing the type" },
                line = new { type = "integer", description = "1-based line number" },
                column = new { type = "integer", description = "1-based column number" },
                baseType = new { type = "string", description = "Base class or interface to use (e.g. 'ILogger'). Default: the only one there is." },
                changeIs = new { type = "boolean", description = "Also change 'is' checks. Default: false." },
                changeTypeOf = new { type = "boolean", description = "Also change typeof expressions. Default: false." },
                dryRun = new { type = "boolean", description = "Report conflicts without changing any code. Default: false." }
            }
        };

        public object Execute(JObject arguments)
        {
            var dryRun = arguments["dryRun"]?.Value<bool>() ?? false;
            var changeIs = arguments["changeIs"]?.Value<bool>() ?? false;
            var changeTypeOf = arguments["changeTypeOf"]?.Value<bool>() ?? false;
            var (element, error) = PsiHelpers.ResolveFromArgs(
                _solution,
                arguments["symbolName"]?.ToString(),
                "type",
                arguments["filePath"]?.ToString(),
                arguments["line"]?.Value<int>() ?? 0,
                arguments["column"]?.Value<int>() ?? 0);
            if (error != null) return error;
            if (element is not ITypeElement type)
                return new { error = $"'{element.ShortName}' is not a type; Use Base Type works on one." };
            if (element.GetSourceFiles().IsEmpty)
                return new { error = $"'{element.ShortName}' is compiled into a referenced assembly; only types declared in source can be replaced here." };

            using var context = CompilationContexts.For(type);
            using var lifetime = new LifetimeDefinition();
            var dataContext = HeadlessContext.Create(_solution, _components, type, lifetime.Lifetime);
            var workflow = new UseBaseTypeWorkflow(_solution, "ReSharperMcp.UseBaseType") { WorkflowExecuterLifetime = lifetime.Lifetime };
            var baseName = arguments["baseType"]?.ToString().Trim();
            // 'Ns.Type' as agents write it.
            var shortName = baseName?.Split('.').Last();
            workflow.SetMyDataProvider(new UseBaseTypeDataProvider(shortName, changeIs, changeTypeOf));
            if (!workflow.IsAvailable(dataContext) || !workflow.Initialize(dataContext))
                return new { error = $"Use Base Type is not available for '{type.GetClrName().FullName}': it needs a type declared in source with a base type other than object." };

            // The page's choice: one of the base types it lists.
            var model = workflow.Model;
            var candidates = model.BaseElements.Where(node => node.DeclaredElement is ITypeElement candidate && !candidate.GetClrName().FullName.Equals("System.Object")).ToList();
            var names = string.Join(", ", candidates.Select(node => ((ITypeElement)node.DeclaredElement).GetClrName().FullName));
            if (string.IsNullOrEmpty(shortName) && candidates.Count != 1)
                return new { error = $"Pass the base type to use in 'baseType': {names}." };
            var chosen = candidates.Where(node => string.IsNullOrEmpty(shortName) || node.DeclaredElement.ShortName == shortName
                                                  && (!baseName.Contains('.') || ((ITypeElement)node.DeclaredElement).GetClrName().FullName.EndsWith(baseName))).ToList();
            if (chosen.Count != 1)
                return new { error = chosen.Count == 0 ? $"'{baseName}' is not a base type of '{type.GetClrName().FullName}': {names}."
                                                       : $"'{baseName}' matches several base types; qualify it: {names}." };
            model.Selected = chosen[0];
            if (workflow.FirstPendingRefactoringPage != null || !workflow.Validate())
                return new { error = $"ReSharper refuses to replace '{type.GetClrName().FullName}'." };

            var (file, line) = PsiHelpers.Declaration(type);
            var text = new StringBuilder().Append("use base type ").Append(model.BaseTypeElement.GetClrName().FullName)
                .Append(" for ").Append(type.GetClrName().FullName)
                .Append(file != null ? $"  {SolutionRoot.Of(_solution).Relative(file)}:{line}" : "").AppendLine();
            using var transaction = _solution.CreateTransactionCookie(DefaultAction.Rollback, "ReSharperMcp.use_base_type", NullProgressIndicator.Create());
            // The search runs the change once, and keeps it when nothing conflicts.
            ConflictSearchResult search = null;
            var kept = PsiHelpers.ExecuteConditionally(_solution.GetPsiServices(), () =>
            {
                search = workflow.ConflictSearcher?.SearchConflicts(NullProgressIndicator.Create(), !dryRun);
                return search?.PerformedRefactoring == true;
            }, "ReSharperMcp.use_base_type");
            var conflicts = RefactoringConflicts.Lines(search, _solution);
            if (conflicts == null)
                return text.Append("not changed: ReSharper did not complete the refactoring.").ToString();
            if (conflicts.Count > 0)
            {
                text.AppendLine($"conflicts ({conflicts.Count}):");
                foreach (var conflict in conflicts)
                    text.Append("  ").AppendLine(conflict);
            }

            if (dryRun)
                return text.Append("dry run: nothing changed.").ToString();
            if (!kept)
                return text.Append(conflicts.Count > 0 ? "not changed: resolve the conflicts first."
                    : "not changed: ReSharper did not complete the refactoring.").ToString();
            var committed = PsiHelpers.Committed(transaction.Commit(NullProgressIndicator.Create()));
            if (!committed.Successful)
                return text.Append($"not changed: the change could not be committed. {committed.EnsureWritableMessage}").ToString();

            workflow.SuccessfulFinish(NullProgressIndicator.Create());
            return text.Append("changed.").ToString();
        }
    }
}
