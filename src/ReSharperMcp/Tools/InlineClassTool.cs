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
using JetBrains.ReSharper.Refactorings.InlineClass;
using JetBrains.Util;
using Newtonsoft.Json.Linq;

namespace ReSharperMcp.Tools
{
    /// <summary>
    /// ReSharper's Inline Class, run through its workflow, which has no page; a solution transaction makes a dry run, or a
    /// refusal on conflicts, leave no trace.
    /// </summary>
    public class InlineClassTool : IMcpSelfTransactingWriteTool, IMcpEditTool
    {
        private readonly ISolution _solution;
        private readonly IComponentContainer _components;

        public InlineClassTool(ISolution solution, IComponentContainer components)
        {
            _solution = solution;
            _components = components;
        }

        public string Name => "inline_class";

        public string Description =>
            "Inline a class into the type holding it through ReSharper's Inline Class: name the field or property whose "
            + "type is the class; its members move into the containing type, usages through the field call them directly, "
            + "and the class is deleted; its file stays, even when nothing else is in it. Conflicts are reported as 'severity: "
            + "description  path:line', and nothing changes while there are any. Set 'dryRun' to see them without changing "
            + "code. Provide symbolName or filePath+line+column of the field or property. Check with inspect_code, "
            + "minSeverity 'error', wait 60.";

        public object InputSchema => new
        {
            type = "object",
            properties = new
            {
                symbolName = new { type = "string", description = "Field or property holding the class to inline (e.g. 'Order._pricing'). Alternative to filePath+line+column." },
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
            if (element is not (IField or IProperty) || element is not ITypeOwner owner || (owner.Type as IDeclaredType)?.GetTypeElement() is not { } inlined)
                return new { error = $"'{symbol}' is not a field or property; Inline Class works on one whose type is the class to inline." };
            if (element.GetSourceFiles().IsEmpty)
                return new { error = $"'{symbol}' is compiled into a referenced assembly; only members declared in source can be used." };

            using var context = CompilationContexts.For(element);
            using var lifetime = new LifetimeDefinition();
            var dataContext = HeadlessContext.Create(_solution, _components, element, lifetime.Lifetime);
            var workflow = new InlineClassWorkflow(_solution, "ReSharperMcp.InlineClass") { WorkflowExecuterLifetime = lifetime.Lifetime };
            if (!workflow.IsAvailable(dataContext) || !workflow.Initialize(dataContext) || workflow.Analyzer == null)
                return new { error = $"Inline Class is not available for '{symbol}': it needs a field or property of a class or struct, with one "
                                     + "declaration in source, held by a class or struct." };
            if (workflow.FirstPendingRefactoringPage != null || !workflow.Validate())
                return new { error = $"ReSharper refuses to inline the class of '{symbol}'." };

            var (file, line) = PsiHelpers.Declaration(element);
            var text = new StringBuilder().Append("inline class ").Append(inlined.GetClrName().FullName)
                .Append(" into ").Append(symbol)
                .Append(file != null ? $"  {SolutionRoot.Of(_solution).Relative(file)}:{line}" : "").AppendLine();
            using var transaction = _solution.CreateTransactionCookie(DefaultAction.Rollback, "ReSharperMcp.inline_class", NullProgressIndicator.Create());
            // The search runs the change once, and keeps it when nothing conflicts.
            ConflictSearchResult search = null;
            var kept = PsiHelpers.ExecuteConditionally(_solution.GetPsiServices(), () =>
            {
                search = workflow.ConflictSearcher?.SearchConflicts(NullProgressIndicator.Create(), !dryRun);
                return search?.PerformedRefactoring == true;
            }, "ReSharperMcp.inline_class");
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
    }
}
