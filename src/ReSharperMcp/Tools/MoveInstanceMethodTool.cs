using System.Linq;
using System.Text;
using JetBrains.Application.Components;
using JetBrains.Application.DataContext;
using JetBrains.Application.Progress;
using JetBrains.DocumentManagers.Transactions;
using JetBrains.Lifetimes;
using JetBrains.ProjectModel;
using JetBrains.ReSharper.Feature.Services.Refactorings;
using JetBrains.ReSharper.Feature.Services.Refactorings.Conflicts;
using JetBrains.ReSharper.Psi;
using JetBrains.ReSharper.Refactorings.MoveInstanceMethod;
using JetBrains.Util;
using Newtonsoft.Json.Linq;

namespace ReSharperMcp.Tools
{
    /// <summary>
    /// ReSharper's Move Instance Method, run through its workflow without the dialog: the target the page would select
    /// is set as its data provider, and a solution transaction makes a dry run, or a refusal on conflicts, leave no trace.
    /// </summary>
    public class MoveInstanceMethodTool : IMcpSelfTransactingWriteTool, IMcpEditTool
    {
        private readonly ISolution _solution;
        private readonly IComponentContainer _components;

        public MoveInstanceMethodTool(ISolution solution, IComponentContainer components)
        {
            _solution = solution;
            _components = components;
        }

        public string Name => "move_instance_method";

        public string Description =>
            "Move an instance method to the type of one of its parameters, or of a field or property of its type, through "
            + "ReSharper's Move Instance Method: callers call it on that value, and what the body used from the old type "
            + "comes through a parameter, its non-public fields through new properties. Methods that can be overridden or "
            + "implement another member are refused. 'target' names the parameter, field or property; it defaults to the "
            + "first parameter that can receive it. Conflicts are reported as 'severity: description  path:line', and "
            + "nothing changes unless 'force' is true. Set 'dryRun' to check without changing code. Provide symbolName or "
            + "filePath+line+column. Check with inspect_code, minSeverity 'error', wait 60.";

        public object InputSchema => new
        {
            type = "object",
            properties = new
            {
                symbolName = new { type = "string", description = "Instance method to move (e.g. 'Order.Total'). Alternative to filePath+line+column." },
                filePath = new { type = "string", description = "Path to the file containing the method" },
                line = new { type = "integer", description = "1-based line number" },
                column = new { type = "integer", description = "1-based column number" },
                target = new { type = "string", description = "Name of the parameter, field or property whose type receives the method. Default: the first parameter that can receive it, else a field or property." },
                dryRun = new { type = "boolean", description = "Report the conflicts without changing any code. Default: false." },
                force = new { type = "boolean", description = "Move even when ReSharper reports conflicts. Default: false." }
            }
        };

        public object Execute(JObject arguments)
        {
            var dryRun = arguments["dryRun"]?.Value<bool>() ?? false;
            var force = arguments["force"]?.Value<bool>() ?? false;
            var (element, error) = PsiHelpers.ResolveFromArgs(
                _solution,
                arguments["symbolName"]?.ToString(),
                "method",
                arguments["filePath"]?.ToString(),
                arguments["line"]?.Value<int>() ?? 0,
                arguments["column"]?.Value<int>() ?? 0);
            if (error != null) return error;

            var name = PsiHelpers.MemberName(element);
            if (element.GetSourceFiles().IsEmpty)
                return new { error = $"'{name}' is compiled into a referenced assembly; only methods declared in source can be moved." };

            using var context = CompilationContexts.For(element);
            using var lifetime = new LifetimeDefinition();
            var dataContext = HeadlessContext.Create(_solution, _components, element, lifetime.Lifetime);
            var workflow = new Workflow(_solution) { WorkflowExecuterLifetime = lifetime.Lifetime };
            const string unavailable = "It works on instance methods declared in source, not abstract, extern or generic, in a non-generic type, "
                                       + "with a parameter, field or property whose type is a class or struct declared in source.";
            if (!workflow.IsAvailable(dataContext))
                return new { error = $"Move Instance Method is not available for '{name}'. {unavailable}" };
            if (!workflow.Initialize(dataContext))
                return new { error = $"Move Instance Method is not available for '{name}'. {unavailable}" };
            // ReSharper keeps such a method, delegating to the moved one: it throws on an expression body, and on a block body
            // it leaves the moved body using the old parameter and the delegating call without its return.
            if (workflow.Model.CopyOrDelegate || element is IOverridableMember member && member.HasImmediateSuperMembers())
                return new { error = $"'{name}' can be overridden or implements another member, which Move Instance Method does not handle: make it non-virtual, or move it by hand." };

            var targets = workflow.Model.Targets.Select(node => node.DeclaredElement).OfType<ITypeOwner>().OrderBy(t => t is IParameter ? 0 : 1).ToList();
            var targetName = arguments["target"]?.ToString().Trim();
            var target = string.IsNullOrEmpty(targetName) ? targets.FirstOrDefault() : targets.FirstOrDefault(t => t.ShortName == targetName);
            if (target == null)
                return new { error = $"'{targetName}' cannot receive '{name}': pass one of " + string.Join(", ", targets.Select(t => t.ShortName)) + "." };
            workflow.SetDataProvider(target);
            if (!workflow.Validate())
                return new { error = $"ReSharper refuses to move '{name}'." };

            var targetType = (target.Type as IDeclaredType)?.GetTypeElement();
            var (file, line) = PsiHelpers.Declaration(element);
            var text = new StringBuilder().Append("move instance method ").Append(name)
                .Append(file != null ? $"  {SolutionRoot.Of(_solution).Relative(file)}:{line}" : "").AppendLine()
                .Append("  to ").Append(targetType?.GetClrName().FullName).Append(", the type of ")
                .Append(target is IParameter ? "parameter " : target is IProperty ? "property " : "field ").AppendLine(target.ShortName);
            using var transaction = _solution.CreateTransactionCookie(DefaultAction.Rollback, "ReSharperMcp.move_instance_method", NullProgressIndicator.Create());
            // The search runs the change once, and keeps it when nothing conflicts. Running it again on the same workflow
            // reuses what the first run left in the data model: arguments added twice, properties rolled back.
            ConflictSearchResult search = null;
            var kept = PsiHelpers.ExecuteConditionally(_solution.GetPsiServices(), () =>
            {
                search = workflow.ConflictSearcher?.SearchConflicts(NullProgressIndicator.Create(), !dryRun);
                if (search == null || search.Failed || search.PerformedRefactoring || dryRun || !force || !search.Conflicts.Any())
                    return search?.PerformedRefactoring == true;
                return workflow.PreExecute(NullProgressIndicator.Create()) && workflow.Execute(NullProgressIndicator.Create())
                                                                           && workflow.PostExecute(NullProgressIndicator.Create());
            }, "ReSharperMcp.move_instance_method");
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
                return text.Append(conflicts.Count > 0 && !force ? "not moved: resolve the conflicts first, or pass force: true."
                    : "not moved: ReSharper did not complete the refactoring.").ToString();
            var committed = PsiHelpers.Committed(transaction.Commit(NullProgressIndicator.Create()));
            if (!committed.Successful)
                return text.Append($"not moved: the change could not be committed. {committed.EnsureWritableMessage}").ToString();

            workflow.SuccessfulFinish(NullProgressIndicator.Create());
            return text.Append("moved.").ToString();
        }

        /// <summary>
        /// The workflow without its page, whose only choice, the target, is set as the data provider. Initialize does what
        /// the base does without the message box it shows for a method that can be overridden or implements another.
        /// </summary>
        private sealed class Workflow : MoveInstanceMethodWorkflow
        {
            public Workflow(ISolution solution) : base(solution, "ReSharperMcp.MoveInstanceMethod") { }

            public override IRefactoringPage FirstPendingRefactoringPage => null;

            public override bool Initialize(IDataContext context)
            {
                IMethod method;
                if (!IsAvailableEx(context, out method) || !Helper[method.PresentationLanguage].IsLanguageSupported || !Model.AnalyzeDeclaration())
                    return false;
                Model.RemoveUnavailableTargets();
                return Model.Targets.Any();
            }
        }
    }
}
