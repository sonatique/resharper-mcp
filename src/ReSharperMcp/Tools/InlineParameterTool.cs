using System.Linq;
using System.Text;
using JetBrains.Application.Components;
using JetBrains.Application.Progress;
using JetBrains.DocumentManagers.Transactions;
using JetBrains.Lifetimes;
using JetBrains.ProjectModel;
using JetBrains.ReSharper.Feature.Services.Refactorings.Conflicts;
using JetBrains.ReSharper.Psi;
using JetBrains.ReSharper.Refactorings.InlineParameter;
using JetBrains.ReSharper.Refactorings.InlineParameter.Data;
using JetBrains.Util;
using Newtonsoft.Json.Linq;

namespace ReSharperMcp.Tools
{
    /// <summary>
    /// ReSharper's Inline Parameter, run through its workflow without the dialog: a data provider makes the workflow skip
    /// the page, whose defaults the view model already holds, and a solution transaction makes a dry run, or a refusal on
    /// conflicts, leave no trace.
    /// </summary>
    public class InlineParameterTool : IMcpSelfTransactingWriteTool, IMcpEditTool
    {
        private readonly ISolution _solution;
        private readonly IComponentContainer _components;

        public InlineParameterTool(ISolution solution, IComponentContainer components)
        {
            _solution = solution;
            _components = components;
        }

        public string Name => "inline_parameter";

        public string Description =>
            "Remove a parameter of a method or constructor through ReSharper's Inline Parameter: the body uses the value "
            + "the callers pass instead, and the calls lose the argument, in overrides too. The value is the one every call passes, or the parameter's "
            + "default when no call passes one; calls passing different values are refused, and so are methods whose last "
            + "parameter is 'params'. Conflicts are reported as 'severity: description  path:line', and nothing changes "
            + "while there are any. Set 'dryRun' to see them "
            + "without changing code. Provide symbolName of the method and 'parameter', or filePath+line+column of the "
            + "parameter. Check with inspect_code, minSeverity 'error', wait 60.";

        public object InputSchema => new
        {
            type = "object",
            properties = new
            {
                symbolName = new { type = "string", description = "Method or constructor (e.g. 'Order.Ship'). Alternative to filePath+line+column." },
                parameter = new { type = "string", description = "Name of the parameter to inline, with symbolName." },
                filePath = new { type = "string", description = "Path to the file containing the parameter" },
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
            var parameterName = arguments["parameter"]?.ToString().Trim();
            if (element is IParametersOwner owner && element is IMethod or IConstructor)
            {
                if (string.IsNullOrEmpty(parameterName))
                    return new { error = $"Pass the parameter of '{PsiHelpers.MemberName(element)}' to inline in 'parameter'." };
                element = owner.Parameters.FirstOrDefault(p => p.ShortName == parameterName);
                if (element == null)
                    return new { error = $"'{PsiHelpers.MemberName(owner)}' has no parameter '{parameterName}': "
                                         + string.Join(", ", owner.Parameters.Select(p => p.ShortName)) + "." };
            }
            if (element is not IParameter parameter || parameter.ContainingParametersOwner is not (IMethod or IConstructor))
                return new { error = $"'{element.ShortName}' is not a parameter of a method or constructor; Inline Parameter works on one." };
            var name = PsiHelpers.MemberName(parameter.ContainingParametersOwner) + "(" + parameter.ShortName + ")";
            if (parameter.GetSourceFiles().IsEmpty)
                return new { error = $"'{name}' is compiled into a referenced assembly; only parameters declared in source can be inlined." };

            using var context = CompilationContexts.For(parameter);
            using var lifetime = new LifetimeDefinition();
            var dataContext = HeadlessContext.Create(_solution, _components, parameter, lifetime.Lifetime, textControl: true);
            var workflow = new InlineParameterWorkflow(_solution, "ReSharperMcp.InlineParameter") { WorkflowExecuterLifetime = lifetime.Lifetime };
            workflow.SetDataProvider(new NoPage());
            if (!workflow.IsAvailable(dataContext) || !workflow.Initialize(dataContext) || workflow.Model == null)
                return new { error = $"Inline Parameter is not available for '{name}': it works on parameters passed by value, of a method or constructor "
                                     + "declared in source whose last parameter is not 'params'." };
            var model = workflow.Model;
            if (model.HasError)
                return new { error = $"ReSharper cannot find the overrides of '{name}'." };
            if (workflow.FirstPendingRefactoringPage != null || !workflow.Validate())
                return new { error = $"ReSharper refuses to inline '{name}'." };

            var (file, line) = PsiHelpers.Declaration(parameter.ContainingParametersOwner);
            var index = parameter.ContainingParametersOwner.Parameters.IndexOf(parameter);
            // ReSharper inlines the first call's value and drops the others' without a conflict.
            var values = model.Usages.Select(usage => usage.GetArgumentOfParameter(index)?.GetText() ?? "its default value").Distinct().ToList();
            if (values.Count > 1)
                return new { error = $"The calls pass different values for '{name}': {string.Join(", ", values)}. Inline Parameter needs one value." };
            var value = values.FirstOrDefault() ?? (parameter.IsOptional ? "its default value" : null);
            var text = new StringBuilder().Append("inline parameter ").Append(name)
                .Append(file != null ? $"  {SolutionRoot.Of(_solution).Relative(file)}:{line}" : "").AppendLine()
                .Append("  value: ").AppendLine(value ?? "none: no call passes one")
                .Append("  calls: ").Append(model.Usages.Count()).AppendLine();
            using var transaction = _solution.CreateTransactionCookie(DefaultAction.Rollback, "ReSharperMcp.inline_parameter", NullProgressIndicator.Create());
            // The search runs the change once, and keeps it when nothing conflicts.
            ConflictSearchResult search = null;
            var kept = PsiHelpers.ExecuteConditionally(_solution.GetPsiServices(), () =>
            {
                search = workflow.ConflictSearcher?.SearchConflicts(NullProgressIndicator.Create(), !dryRun);
                return search?.PerformedRefactoring == true;
            }, "ReSharperMcp.inline_parameter");
            var conflicts = RefactoringConflicts.Lines(search, _solution);
            if (conflicts == null)
                return text.Append("not inlined: ReSharper did not complete the refactoring.").ToString();
            if (conflicts.Count > 0)
            {
                text.AppendLine($"conflicts ({conflicts.Count}):");
                foreach (var conflict in conflicts)
                    text.Append("  ").AppendLine(conflict);
            }

            if (dryRun)
                return text.Append("dry run: nothing changed.").ToString();
            if (!kept)
                return text.Append(conflicts.Count > 0 ? "not inlined: resolve the conflicts first."
                    : "not inlined: ReSharper did not complete the refactoring.").ToString();
            var committed = PsiHelpers.Committed(transaction.Commit(NullProgressIndicator.Create()));
            if (!committed.Successful)
                return text.Append($"not inlined: the change could not be committed. {committed.EnsureWritableMessage}").ToString();

            workflow.SuccessfulFinish(NullProgressIndicator.Create());
            return text.Append("inlined.").ToString();
        }

        /// <summary>Makes the workflow skip its page, whose choices the view model starts with.</summary>
        private sealed class NoPage : InlineParameterDataProviderBase
        {
            public override void CheckParameters(InlineParameterViewModel model) { }
        }
    }
}
