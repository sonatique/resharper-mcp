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
using JetBrains.ReSharper.Psi.Naming.Impl;
using JetBrains.ReSharper.Refactorings.InvertBool;
using JetBrains.Util;
using Newtonsoft.Json.Linq;

namespace ReSharperMcp.Tools
{
    /// <summary>
    /// ReSharper's Invert Boolean, run through its workflow without the dialog: the page's choices are set on its view
    /// model, and a solution transaction makes a dry run, or a refusal on conflicts, leave no trace.
    /// </summary>
    public class InvertBooleanTool : IMcpSelfTransactingWriteTool, IMcpEditTool
    {
        // The workflow keeps its view model, which the page edits, in a private field.
        private static readonly FieldInfo ModelField = typeof(InvertBoolWorkflow).GetField("myModel", BindingFlags.Instance | BindingFlags.NonPublic);

        private readonly ISolution _solution;
        private readonly IComponentContainer _components;

        public InvertBooleanTool(ISolution solution, IComponentContainer components)
        {
            _solution = solution;
            _components = components;
        }

        public string Name => "invert_boolean";

        public string Description =>
            "Invert a boolean field, property, method or local variable through ReSharper's Invert Boolean: it "
            + "gets the new 'name' and the opposite value, and every usage is negated so the code does the same. Conflicts "
            + "are reported as 'severity: description  path:line', and nothing changes while there are any. Set 'dryRun' to "
            + "see them without changing code. Provide symbolName or filePath+line+column. Check with inspect_code, "
            + "minSeverity 'error', wait 60.";

        public object InputSchema => new
        {
            type = "object",
            properties = new
            {
                symbolName = new { type = "string", description = "Boolean member to invert (e.g. 'Door.IsOpen'). Alternative to filePath+line+column." },
                filePath = new { type = "string", description = "Path to the file containing the symbol" },
                line = new { type = "integer", description = "1-based line number" },
                column = new { type = "integer", description = "1-based column number" },
                name = new { type = "string", description = "New name, for the inverted meaning (e.g. 'IsClosed')." },
                dryRun = new { type = "boolean", description = "Report conflicts without changing any code. Default: false." }
            },
            required = new[] { "name" }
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
            // ReSharper negates a parameter's uses in the body but not the arguments the calls pass.
            if (element is IParameter)
                return new { error = $"'{symbol}' is a parameter; Invert Boolean would leave the calls' arguments as they are. Invert a field, property, method or local variable." };
            if (element.GetSourceFiles().IsEmpty)
                return new { error = $"'{symbol}' is compiled into a referenced assembly; only symbols declared in source can be inverted." };
            var newName = arguments["name"]?.ToString().Trim();
            if (string.IsNullOrEmpty(newName) || newName.Contains('.') || !NamingUtil.IsValidQualifiedName(newName, element.PresentationLanguage, CLRDeclaredElementType.FIELD))
                return new { error = "Pass the new name, for the inverted meaning, in 'name'." };

            using var context = CompilationContexts.For(element);
            using var lifetime = new LifetimeDefinition();
            var dataContext = HeadlessContext.Create(_solution, _components, element, lifetime.Lifetime);
            var workflow = new Workflow(_solution) { WorkflowExecuterLifetime = lifetime.Lifetime };
            if (!workflow.IsAvailable(dataContext) || !workflow.Initialize(dataContext) || ModelField?.GetValue(workflow) is not InvertBoolViewModel model)
                return new { error = $"Invert Boolean is not available for '{symbol}': it works on a boolean field, property, method or local variable declared in source." };
            model.Name = newName;
            if (!workflow.Validate())
                return new { error = $"ReSharper refuses to invert '{symbol}'." };

            var (file, line) = PsiHelpers.Declaration(element);
            var text = new StringBuilder().Append("invert boolean ").Append(symbol)
                .Append(file != null ? $"  {SolutionRoot.Of(_solution).Relative(file)}:{line}" : "")
                .Append(" as ").AppendLine(newName);
            using var transaction = _solution.CreateTransactionCookie(DefaultAction.Rollback, "ReSharperMcp.invert_boolean", NullProgressIndicator.Create());
            // The search runs the change once, and keeps it when nothing conflicts.
            ConflictSearchResult search = null;
            var kept = PsiHelpers.ExecuteConditionally(_solution.GetPsiServices(), () =>
            {
                search = workflow.ConflictSearcher?.SearchConflicts(NullProgressIndicator.Create(), !dryRun);
                return search?.PerformedRefactoring == true;
            }, "ReSharperMcp.invert_boolean");
            var conflicts = RefactoringConflicts.Lines(search, _solution);
            if (conflicts == null)
                return text.Append("not inverted: ReSharper did not complete the refactoring.").ToString();
            if (conflicts.Count > 0)
            {
                text.AppendLine($"conflicts ({conflicts.Count}):");
                foreach (var conflict in conflicts)
                    text.Append("  ").AppendLine(conflict);
            }

            if (dryRun)
                return text.Append("dry run: nothing changed.").ToString();
            if (!kept)
                return text.Append(conflicts.Count > 0 ? "not inverted: resolve the conflicts first."
                    : "not inverted: ReSharper did not complete the refactoring.").ToString();
            var committed = PsiHelpers.Committed(transaction.Commit(NullProgressIndicator.Create()));
            if (!committed.Successful)
                return text.Append($"not inverted: the change could not be committed. {committed.EnsureWritableMessage}").ToString();

            workflow.SuccessfulFinish(NullProgressIndicator.Create());
            return text.Append("inverted.").ToString();
        }

        /// <summary>The workflow without its page, whose choices are set on the view model.</summary>
        private sealed class Workflow : InvertBoolWorkflow
        {
            public Workflow(ISolution solution) : base(solution, "ReSharperMcp.InvertBoolean") { }

            public override IRefactoringPage FirstPendingRefactoringPage => null;
        }
    }
}
