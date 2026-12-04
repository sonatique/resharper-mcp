using System.Linq;
using System.Text;
using JetBrains.Application.Components;
using JetBrains.Application.Progress;
using JetBrains.DocumentManagers.Transactions;
using JetBrains.Lifetimes;
using JetBrains.ProjectModel;
using JetBrains.ReSharper.Feature.Services.Refactorings;
using JetBrains.ReSharper.Feature.Services.Refactorings.Conflicts;
using JetBrains.ReSharper.Psi;
using JetBrains.ReSharper.Psi.Naming.Impl;
using JetBrains.ReSharper.Refactorings.MoveTypeToOuterScope;
using JetBrains.Util;
using Newtonsoft.Json.Linq;

namespace ReSharperMcp.Tools
{
    /// <summary>
    /// ReSharper's Move Type to Outer Scope, run through its workflow without the dialog: a data provider holds the page's
    /// name, and a solution transaction makes a dry run, or a refusal on conflicts, leave no trace.
    /// </summary>
    public class MoveTypeToOuterScopeTool : IMcpSelfTransactingWriteTool, IMcpEditTool
    {
        private readonly ISolution _solution;
        private readonly IComponentContainer _components;

        public MoveTypeToOuterScopeTool(ISolution solution, IComponentContainer components)
        {
            _solution = solution;
            _components = components;
        }

        public string Name => "move_type_to_outer_scope";

        public string Description =>
            "Move a nested type out of its containing type, next to it, through ReSharper's Move Type to Outer Scope: "
            + "usages are updated, and members of the containing type it used become reachable. 'name' renames it. Conflicts "
            + "are reported as 'severity: description  path:line', and nothing changes while there are any. Set 'dryRun' to "
            + "see them without changing code. Provide symbolName or filePath+line+column of the nested type. Check with "
            + "inspect_code, minSeverity 'error', wait 60.";

        public object InputSchema => new
        {
            type = "object",
            properties = new
            {
                symbolName = new { type = "string", description = "Nested type to move (e.g. 'Order.Line'). Alternative to filePath+line+column." },
                filePath = new { type = "string", description = "Path to the file containing the symbol" },
                line = new { type = "integer", description = "1-based line number" },
                column = new { type = "integer", description = "1-based column number" },
                name = new { type = "string", description = "New name for the moved type. Default: its own." },
                dryRun = new { type = "boolean", description = "Report conflicts without changing any code. Default: false." }
            }
        };

        public object Execute(JObject arguments)
        {
            var dryRun = arguments["dryRun"]?.Value<bool>() ?? false;
            var (element, error) = PsiHelpers.ResolveFromArgs(
                _solution,
                arguments["symbolName"]?.ToString(),
                "type",
                arguments["filePath"]?.ToString(),
                arguments["line"]?.Value<int>() ?? 0,
                arguments["column"]?.Value<int>() ?? 0);
            if (error != null) return error;
            if (element is not ITypeElement type || type.GetContainingType() == null)
                return new { error = $"'{element.ShortName}' is not a nested type; Move Type to Outer Scope works on one." };
            var symbol = type.GetClrName().FullName;
            if (element.GetSourceFiles().IsEmpty)
                return new { error = $"'{symbol}' is compiled into a referenced assembly; only types declared in source can be moved." };
            var newName = arguments["name"]?.ToString().Trim();
            if (string.IsNullOrEmpty(newName)) newName = type.ShortName;
            if (newName.Contains('.') || !NamingUtil.IsValidQualifiedName(newName, element.PresentationLanguage, CLRDeclaredElementType.CLASS))
                return new { error = $"'{newName}' is not a type name." };

            using var context = CompilationContexts.For(type);
            using var lifetime = new LifetimeDefinition();
            var dataContext = HeadlessContext.Create(_solution, _components, type, lifetime.Lifetime, textControl: true);
            var workflow = new Workflow(_solution) { WorkflowExecuterLifetime = lifetime.Lifetime };
            // Sets the name and makes the workflow non-interactive: no navigation to the moved type afterwards.
            workflow.SetDataProvider(new MoveInnerClassTestDataProvider(newName, false));
            if (!workflow.IsAvailable(dataContext) || !workflow.Initialize(dataContext) || workflow.DataModel == null)
                return new { error = $"Move Type to Outer Scope is not available for '{symbol}': it needs a nested type declared in source." };
            if (!workflow.Validate())
                return new { error = $"ReSharper refuses to move '{symbol}'." };

            var (file, line) = PsiHelpers.Declaration(element);
            var text = new StringBuilder().Append("move type to outer scope ").Append(symbol)
                .Append(file != null ? $"  {SolutionRoot.Of(_solution).Relative(file)}:{line}" : "")
                .Append(" as ").AppendLine(newName);
            using var transaction = _solution.CreateTransactionCookie(DefaultAction.Rollback, "ReSharperMcp.move_type_to_outer_scope", NullProgressIndicator.Create());
            // The search runs the change once, and keeps it when nothing conflicts.
            ConflictSearchResult search = null;
            var kept = PsiHelpers.ExecuteConditionally(_solution.GetPsiServices(), () =>
            {
                search = workflow.ConflictSearcher?.SearchConflicts(NullProgressIndicator.Create(), !dryRun);
                return search?.PerformedRefactoring == true;
            }, "ReSharperMcp.move_type_to_outer_scope");
            var conflicts = RefactoringConflicts.Lines(search, _solution);
            if (conflicts == null)
                return text.Append("not moved: ReSharper did not complete the refactoring.").ToString();
            if (conflicts.Count > 0)
            {
                text.AppendLine($"conflicts ({conflicts.Count}):");
                foreach (var conflict in conflicts)
                    text.Append("  ").AppendLine(conflict);
            }

            if (dryRun)
                return text.Append("dry run: nothing changed.").ToString();
            if (!kept)
                return text.Append(conflicts.Count > 0 ? "not moved: resolve the conflicts first."
                    : "not moved: ReSharper did not complete the refactoring.").ToString();
            var committed = PsiHelpers.Committed(transaction.Commit(NullProgressIndicator.Create()));
            if (!committed.Successful)
                return text.Append($"not moved: the change could not be committed. {committed.EnsureWritableMessage}").ToString();

            workflow.SuccessfulFinish(NullProgressIndicator.Create());
            return text.Append("moved.").ToString();
        }

        /// <summary>The workflow without its page, whose choice is in the data provider.</summary>
        private sealed class Workflow : MoveTypeToOuterScopeWorkflow
        {
            public Workflow(ISolution solution) : base(solution, "ReSharperMcp.MoveTypeToOuterScope") { }

            public override IRefactoringPage FirstPendingRefactoringPage => null;
        }
    }
}
