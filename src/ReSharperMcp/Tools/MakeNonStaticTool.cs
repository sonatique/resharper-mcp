using System.Linq;
using System.Text;
using JetBrains.Application.Components;
using JetBrains.Application.Progress;
using JetBrains.DocumentManagers.Transactions;
using JetBrains.Lifetimes;
using JetBrains.ProjectModel;
using JetBrains.ReSharper.Psi;
using JetBrains.ReSharper.Psi.Resolve;
using JetBrains.ReSharper.Refactorings.ChangeStaticness.ToNonStatic;
using JetBrains.ReSharper.Refactorings.ChangeStaticness.ToNonStatic.Model;
using JetBrains.Util;
using Newtonsoft.Json.Linq;

namespace ReSharperMcp.Tools
{
    /// <summary>
    /// ReSharper's Make Non-Static, run through its workflow without the dialog: a data provider without UI names the
    /// parameter the page would select, and a solution transaction makes a dry run, or a refusal on conflicts, leave
    /// no trace.
    /// </summary>
    public class MakeNonStaticTool : IMcpSelfTransactingWriteTool, IMcpEditTool
    {
        private readonly ISolution _solution;
        private readonly IComponentContainer _components;

        public MakeNonStaticTool(ISolution solution, IComponentContainer components)
        {
            _solution = solution;
            _components = components;
        }

        public string Name => "make_non_static";

        public string Description =>
            "Make a static method an instance method through ReSharper's Make Non-Static: the method moves to the type of "
            + "'thisParameter', that parameter becomes 'this', and the callers call it on the argument. 'thisParameter' "
            + "defaults to the first parameter whose type is a class, struct or interface declared in source. Conflicts, "
            + "such as a member of that signature in the target type, are reported as 'severity: description  path:line', "
            + "and nothing changes unless 'force' is true. Set 'dryRun' to check without changing code. Provide symbolName "
            + "or filePath+line+column. Check with inspect_code, minSeverity 'error', wait 60.";

        public object InputSchema => new
        {
            type = "object",
            properties = new
            {
                symbolName = new { type = "string", description = "Static method to make non-static (e.g. 'Helpers.Area'). Alternative to filePath+line+column." },
                filePath = new { type = "string", description = "Path to the file containing the method" },
                line = new { type = "integer", description = "1-based line number" },
                column = new { type = "integer", description = "1-based column number" },
                thisParameter = new { type = "string", description = "Name of the parameter that becomes 'this'. Default: the first that can." },
                dryRun = new { type = "boolean", description = "Report the conflicts without changing any code. Default: false." },
                force = new { type = "boolean", description = "Make it non-static even when ReSharper reports conflicts. Default: false." }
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
                return new { error = $"'{name}' is compiled into a referenced assembly; only methods declared in source can be made non-static." };

            using var context = CompilationContexts.For(element);
            using var lifetime = new LifetimeDefinition();
            var dataContext = HeadlessContext.Create(_solution, _components, element, lifetime.Lifetime);
            var workflow = new MakeNonStaticWorkflow(_solution, "ReSharperMcp.MakeNonStatic") { WorkflowExecuterLifetime = lifetime.Lifetime };
            if (!workflow.IsAvailable(dataContext) || !workflow.Initialize(dataContext))
                return new { error = $"Make Non-Static is not available for '{name}'. It works on static methods declared in source with a parameter whose type is a class, struct or interface declared in source." };

            var parameters = workflow.ParametersOwner.Parameters;
            var thisName = arguments["thisParameter"]?.ToString().Trim();
            var parameter = string.IsNullOrEmpty(thisName) ? parameters.FirstOrDefault(CanBeThis) : parameters.FirstOrDefault(p => p.ShortName == thisName);
            if (parameter == null || !CanBeThis(parameter))
                return new { error = $"'{thisName}' cannot become 'this' of '{name}': pass one of "
                                     + string.Join(", ", parameters.Where(CanBeThis).Select(p => p.ShortName)) + "." };
            // Without UI the workflow shows no page.
            workflow.DataProvider = new MakeNonStaticDataProvider(parameters.IndexOf(parameter), false);
            if (!workflow.Validate())
                return new { error = $"ReSharper refuses to make '{name}' non-static." };

            var target = ((IDeclaredType)parameter.Type).GetTypeElement();
            var (file, line) = PsiHelpers.Declaration(element);
            var text = new StringBuilder().Append("make non-static ").Append(name)
                .Append(file != null ? $"  {SolutionRoot.Of(_solution).Relative(file)}:{line}" : "").AppendLine()
                .Append("  parameter ").Append(parameter.ShortName).Append(" becomes 'this'; the method moves to ")
                .AppendLine(target?.GetClrName().FullName);
            using var transaction = _solution.CreateTransactionCookie(DefaultAction.Rollback, "ReSharperMcp.make_non_static", NullProgressIndicator.Create());
            var conflicts = RefactoringConflicts.Lines(workflow.ConflictSearcher?.SearchConflicts(NullProgressIndicator.Create(), false), _solution);
            if (conflicts == null)
                return text.Append("not made non-static: ReSharper could not check for conflicts.").ToString();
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
            }, "ReSharperMcp.make_non_static");

            if (!executed)
                return text.Append("not made non-static: ReSharper did not complete the refactoring.").ToString();
            if (dryRun)
                return text.Append("dry run: nothing changed.").ToString();
            if (!kept)
                return text.Append("not made non-static: resolve the conflicts first, or pass force: true.").ToString();
            if (!workflow.PostExecute(NullProgressIndicator.Create()))
                return text.Append("not made non-static: ReSharper stopped after the change, which was rolled back.").ToString();
            var committed = PsiHelpers.Committed(transaction.Commit(NullProgressIndicator.Create()));
            if (!committed.Successful)
                return text.Append($"not made non-static: the change could not be committed. {committed.EnsureWritableMessage}").ToString();

            workflow.SuccessfulFinish(NullProgressIndicator.Create());
            return text.Append("made non-static.").ToString();
        }

        /// <summary>The parameters the dialog's page lists: by value, of a class, struct or interface declared in source.</summary>
        private static bool CanBeThis(IParameter parameter) =>
            parameter.Kind == ParameterKind.VALUE && parameter.Type is IDeclaredType type
            && type.GetTypeElement() is { } target && (target is IClass || target is IStruct || target is IInterface)
            && type.GetSubstitution().IsIdempotentAll(type.GetSubstitution().Domain)
            && target.GetDeclarations().Count > 0;
    }
}
