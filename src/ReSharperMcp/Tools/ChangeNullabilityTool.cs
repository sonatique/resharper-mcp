using System.Linq;
using System.Reflection;
using System.Text;
using JetBrains.Application.Components;
using JetBrains.Application.Progress;
using JetBrains.DocumentManagers.Transactions;
using JetBrains.Lifetimes;
using JetBrains.ProjectModel;
using JetBrains.ReSharper.Feature.Services.Refactorings;
using JetBrains.ReSharper.Feature.Services.Refactorings.Conflicts;
using JetBrains.ReSharper.Psi;
using JetBrains.ReSharper.Psi.CSharp;
using JetBrains.ReSharper.Refactorings.CSharp.ChangeNullability;
using JetBrains.Util;
using Newtonsoft.Json.Linq;

namespace ReSharperMcp.Tools
{
    /// <summary>
    /// ReSharper's Change Nullability, run through its workflow without the page that reviews the propagated changes: all
    /// of them apply, as when the page is accepted as it opens. A solution transaction makes a dry run, or a refusal on
    /// conflicts, leave no trace.
    /// </summary>
    public class ChangeNullabilityTool : IMcpSelfTransactingWriteTool, IMcpEditTool
    {
        private readonly ISolution _solution;
        private readonly IComponentContainer _components;

        public ChangeNullabilityTool(ISolution solution, IComponentContainer components)
        {
            _solution = solution;
            _components = components;
        }

        public string Name => "change_nullability";

        public string Description =>
            "Make the type of a field, property, method's return, parameter or local variable nullable through ReSharper's "
            + "Change Nullability: 'string' becomes 'string?'. As in ReSharper, implementations, overrides and code reading "
            + "the value are left as they are; fix the warnings that follow. C# with nullable reference types only. "
            + "Conflicts are reported as 'severity: description  path:line', and nothing changes while there are any. Set "
            + "'dryRun' to see them without changing code. Provide symbolName or filePath+line+column. Check with "
            + "inspect_code, minSeverity 'error', wait 60.";

        public object InputSchema => new
        {
            type = "object",
            properties = new
            {
                symbolName = new { type = "string", description = "Member whose type changes (e.g. 'Order.Note'). Alternative to filePath+line+column." },
                filePath = new { type = "string", description = "Path to the file containing the symbol" },
                line = new { type = "integer", description = "1-based line number" },
                column = new { type = "integer", description = "1-based column number" },
                dryRun = new { type = "boolean", description = "Report conflicts without changing any code. Default: false." }
            }
        };

        public object Execute(JObject arguments)
        {
            var dryRun = arguments["dryRun"]?.Value<bool>() ?? false;
            var (element, error) = PsiHelpers.ResolveFromArgs(
                _solution,
                arguments["symbolName"]?.ToString(),
                null,
                arguments["filePath"]?.ToString(),
                arguments["line"]?.Value<int>() ?? 0,
                arguments["column"]?.Value<int>() ?? 0);
            if (error != null) return error;
            var symbol = PsiHelpers.MemberName(element);
            if (element.GetSourceFiles().IsEmpty)
                return new { error = $"'{symbol}' is compiled into a referenced assembly; only symbols declared in source can change." };
            var type = (element as ITypeOwner)?.Type ?? (element as IParametersOwner)?.ReturnType;
            if (type != null && type.NullableAnnotation.IsAnyNullableCompiler())
                return new { error = $"'{symbol}' is already nullable; Change Nullability makes a type nullable, not the reverse." };

            using var context = CompilationContexts.For(element);
            using var lifetime = new LifetimeDefinition();
            var dataContext = HeadlessContext.Create(_solution, _components, element, lifetime.Lifetime, textControl: true);
            var workflow = new Workflow(_solution) { WorkflowExecuterLifetime = lifetime.Lifetime };
            if (type == null || !workflow.IsAvailable(dataContext) || !workflow.Initialize(dataContext))
                return new { error = $"Change Nullability is not available for '{symbol}': it needs a field, property, method, parameter or local "
                                     + "variable declared in C# source with nullable reference types enabled, of a reference type." };
            if (!workflow.Validate())
                return new { error = $"ReSharper refuses to change the nullability of '{symbol}'." };
            if (!workflow.EstimateChanges())
                return new { error = $"ReSharper could not work out how the change of '{symbol}' propagates." };

            var (file, line) = PsiHelpers.Declaration(element);
            var text = new StringBuilder().Append("change nullability of ").Append(symbol)
                .Append(file != null ? $"  {SolutionRoot.Of(_solution).Relative(file)}:{line}" : "")
                .Append(" from ").AppendLine(type.GetPresentableName(CSharpLanguage.Instance));
            using var transaction = _solution.CreateTransactionCookie(DefaultAction.Rollback, "ReSharperMcp.change_nullability", NullProgressIndicator.Create());
            // The search runs the change once, and keeps it when nothing conflicts.
            ConflictSearchResult search = null;
            var kept = PsiHelpers.ExecuteConditionally(_solution.GetPsiServices(), () =>
            {
                search = workflow.ConflictSearcher?.SearchConflicts(NullProgressIndicator.Create(), !dryRun);
                return search?.PerformedRefactoring == true;
            }, "ReSharperMcp.change_nullability");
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

        /// <summary>The workflow without its review page: every propagated change applies.</summary>
        private sealed class Workflow : ChangeNullabilityWorkflow
        {
            // The page runs the change once in a cancelled transaction to list what it propagates to; the change
            // itself applies that list, and without one only estimates.
            private static readonly MethodInfo Estimate = typeof(ChangeNullabilityWorkflow).GetMethod("EstimateTypeChanges", BindingFlags.Instance | BindingFlags.NonPublic);
            private static readonly PropertyInfo Estimated = typeof(ChangeNullabilityWorkflow).GetProperty(nameof(EstimatedTypeChanges));

            public Workflow(ISolution solution) : base(solution, "ReSharperMcp.ChangeNullability") { }

            public bool EstimateChanges()
            {
                var changes = Estimate?.Invoke(this, new object[] { NullProgressIndicator.Create() });
                if (changes == null || Estimated == null) return false;
                Estimated.SetValue(this, changes);
                return true;
            }

            public override IRefactoringPage FirstPendingRefactoringPage => null;
        }
    }
}
