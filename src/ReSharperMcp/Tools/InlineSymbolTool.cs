using System;
using System.Collections.Generic;
using System.Reflection;
using System.Text;
using JetBrains.Application.Components;
using JetBrains.Application.DataContext;
using JetBrains.Application.Progress;
using JetBrains.DocumentManagers.Transactions;
using JetBrains.Lifetimes;
using JetBrains.ProjectModel;
using JetBrains.ReSharper.Feature.Services.Refactorings;
using JetBrains.ReSharper.Psi;
using JetBrains.ReSharper.Psi.Resolve;
using JetBrains.ReSharper.Psi.Search;
using JetBrains.ReSharper.Refactorings.Inline;
using JetBrains.ReSharper.Refactorings.InlineField;
using JetBrains.ReSharper.Refactorings.InlineVar;
using JetBrains.ReSharper.Refactorings.Workflow;
using JetBrains.Util;
using Newtonsoft.Json.Linq;

namespace ReSharperMcp.Tools
{
    /// <summary>
    /// ReSharper's Inline on a method, property, local function, field or local variable, run through its workflows
    /// without the editor: every usage is inlined and the declaration removed, as the dialog does by default.
    /// </summary>
    public class InlineSymbolTool : IMcpSelfTransactingWriteTool, IMcpEditTool
    {
        private readonly ISolution _solution;
        private readonly IComponentContainer _components;

        public InlineSymbolTool(ISolution solution, IComponentContainer components)
        {
            _solution = solution;
            _components = components;
        }

        public string Name => "inline_symbol";

        public string Description =>
            "Inline a method, property, local function, field or local variable through ReSharper's Inline: every usage "
            + "gets the body or the value, and the declaration is removed. Provide symbolName or filePath+line+column; a "
            + "local variable or function needs the position of its declaration or of a usage. Conflicts are reported "
            + "as 'severity: description  path:line', and nothing changes unless 'force' is true. Set 'dryRun' to check "
            + "without changing code. Check with inspect_code, minSeverity 'error', wait 60.";

        public object InputSchema => new
        {
            type = "object",
            properties = new
            {
                symbolName = new { type = "string", description = "Member to inline (e.g. 'MyClass.Helper'). Alternative to filePath+line+column." },
                kind = new { type = "string", description = "Filter for symbolName: 'method', 'property' or 'field'." },
                filePath = new { type = "string", description = "Path to the file containing the symbol" },
                line = new { type = "integer", description = "1-based line number" },
                column = new { type = "integer", description = "1-based column number" },
                dryRun = new { type = "boolean", description = "Report the conflicts without changing any code. Default: false." },
                force = new { type = "boolean", description = "Inline even when ReSharper reports conflicts. Default: false." }
            }
        };

        public object Execute(JObject arguments)
        {
            var dryRun = arguments["dryRun"]?.Value<bool>() ?? false;
            var force = arguments["force"]?.Value<bool>() ?? false;
            var (element, error) = PsiHelpers.ResolveFromArgs(
                _solution,
                arguments["symbolName"]?.ToString(),
                arguments["kind"]?.ToString(),
                arguments["filePath"]?.ToString(),
                arguments["line"]?.Value<int>() ?? 0,
                arguments["column"]?.Value<int>() ?? 0);
            if (error != null) return error;

            var kind = element.GetElementType().PresentableName;
            var name = PsiHelpers.MemberName(element);
            if (element.GetSourceFiles().IsEmpty)
                return new { error = $"'{name}' is compiled into a referenced assembly; only symbols declared in source can be inlined." };

            var (file, line) = PsiHelpers.Declaration(element);
            var root = SolutionRoot.Of(_solution);
            using var context = CompilationContexts.For(element);
            using var lifetime = new LifetimeDefinition();
            var dataContext = HeadlessContext.Create(_solution, _components, element, lifetime.Lifetime);

            DrivenRefactoringWorkflow workflow;
            if (element is ILocalVariable)
                workflow = new InlineVariable(_solution);
            else if (element is IField)
                workflow = new InlineFieldWorkflow(_solution, "ReSharperMcp.Inline");
            else
            {
                var method = new InlineMethodWorkflow(_solution, "ReSharperMcp.Inline");
                // With a data provider the workflow shows no page: all usages, declaration removed.
                method.SetInlineMethodDataProvider(new InlineMethodDataProvider(true, true));
                workflow = method;
            }

            workflow.WorkflowExecuterLifetime = lifetime.Lifetime;
            if (!workflow.IsAvailable(dataContext) || !workflow.Initialize(dataContext))
            {
                var reason = (workflow as InlineVariable)?.Failure;
                return new { error = reason != null
                    ? $"ReSharper cannot inline {kind} '{name}': {reason}"
                    : $"Inline is not available for {kind} '{name}'. It works on methods, properties and local functions with a body (not iterators), fields and local variables." };
            }

            var text = new StringBuilder().Append("inline ").Append(kind).Append(' ').Append(name)
                .Append(file != null ? $"  {root.Relative(file)}:{line}" : "").AppendLine();
            using var transaction = _solution.CreateTransactionCookie(DefaultAction.Rollback, "ReSharperMcp.inline_symbol", NullProgressIndicator.Create());
            var conflicts = RefactoringConflicts.Lines(workflow.ConflictSearcher?.SearchConflicts(NullProgressIndicator.Create(), false), _solution);
            if (conflicts == null)
                return text.Append("not inlined: ReSharper could not check for conflicts.").ToString();
            if (conflicts.Count > 0)
            {
                text.AppendLine($"conflicts ({conflicts.Count}):");
                foreach (var conflict in conflicts)
                    text.Append("  ").AppendLine(conflict);
            }

            // A dry run still runs the change, which is rolled back: some refusals only come from executing it.
            var executed = false;
            var kept = PsiHelpers.ExecuteConditionally(_solution.GetPsiServices(), () =>
            {
                executed = workflow.Execute(NullProgressIndicator.Create());
                return executed && !dryRun && (force || conflicts.Count == 0);
            }, "ReSharperMcp.inline_symbol");

            if (!executed)
                return text.Append("not inlined: ReSharper did not complete the refactoring.").ToString();
            if (dryRun)
                return text.Append("dry run: nothing changed.").ToString();
            if (!kept)
                return text.Append("not inlined: resolve the conflicts first, or pass force: true.").ToString();
            if (!workflow.PostExecute(NullProgressIndicator.Create()))
                return text.Append("not inlined: ReSharper stopped after the change, which was rolled back.").ToString();
            var committed = PsiHelpers.Committed(transaction.Commit(NullProgressIndicator.Create()));
            if (!committed.Successful)
                return text.Append($"not inlined: the change could not be committed. {committed.EnsureWritableMessage}").ToString();

            workflow.SuccessfulFinish(NullProgressIndicator.Create());
            return text.Append("inlined.").ToString();
        }

        /// <summary>
        /// Inline Variable without the editor: the workflow's own Initialize needs a text control, only to show its
        /// refusals as tooltips. This one keeps the refusal instead.
        /// </summary>
        private sealed class InlineVariable : InlineVarWorkflow
        {
            private static readonly Func<InlineVarWorkflow, IList<IReference>, IDataContext, IDeclaredElement, Pair<bool, string>> Analyse =
                typeof(InlineVarWorkflow).GetMethod("Analyse", BindingFlags.Instance | BindingFlags.NonPublic, null,
                    new[] { typeof(IList<IReference>), typeof(IDataContext), typeof(IDeclaredElement) }, null) is { } method
                    ? (Func<InlineVarWorkflow, IList<IReference>, IDataContext, IDeclaredElement, Pair<bool, string>>)Delegate.CreateDelegate(
                        typeof(Func<InlineVarWorkflow, IList<IReference>, IDataContext, IDeclaredElement, Pair<bool, string>>), method, false)
                    : null;

            public InlineVariable(ISolution solution) : base(solution, "ReSharperMcp.Inline") { }

            public string Failure { get; private set; }

            public override bool Initialize(IDataContext context)
            {
                var variable = context.GetData(RefactoringDataConstants.DeclaredElementWithoutSelection);
                if (variable == null || !IsAvailable(context))
                    return false;
                variable = RefactoringsHelper.GetHelper(variable.PresentationLanguage).GetPrimaryQueryElement(variable);
                var references = new List<IReference>(variable.GetPsiServices().Finder.FindReferences(
                    variable, variable.GetSearchDomain(true), NullProgressIndicator.Create(), false));
                if (references.Count == 0)
                    Failure = "it has no usages.";
                else if (Analyse == null)
                    Failure = "this ReSharper version has no Inline Variable analysis that can run without an editor.";
                else
                {
                    var result = Analyse(this, references, context, variable);
                    if (!result.First)
                        Failure = string.IsNullOrEmpty(result.Second) ? "ReSharper's analysis refused it." : result.Second;
                }

                return Failure == null;
            }
        }
    }
}
