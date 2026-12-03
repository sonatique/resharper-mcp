using System;
using System.Text;
using JetBrains.Application.Components;
using JetBrains.Application.Progress;
using JetBrains.DocumentManagers.Transactions;
using JetBrains.Lifetimes;
using JetBrains.ProjectModel;
using JetBrains.ReSharper.Feature.Services.Refactorings;
using JetBrains.ReSharper.Psi;
using JetBrains.ReSharper.Psi.Naming.Impl;
using JetBrains.ReSharper.Refactorings.ChangeStaticness.ToStatic;
using JetBrains.Util;
using Newtonsoft.Json.Linq;

namespace ReSharperMcp.Tools
{
    /// <summary>
    /// ReSharper's Make Static, run through its workflow without the dialog: its page is committed with the choices
    /// given, and a solution transaction makes a dry run, or a refusal on conflicts, leave no trace.
    /// </summary>
    public class MakeStaticTool : IMcpSelfTransactingWriteTool, IMcpEditTool
    {
        private readonly ISolution _solution;
        private readonly IComponentContainer _components;

        public MakeStaticTool(ISolution solution, IComponentContainer components)
        {
            _solution = solution;
            _components = components;
        }

        public string Name => "make_static";

        public string Description =>
            "Make an instance method or property static through ReSharper's Make Static; its callers are updated. "
            + "'option' says what replaces the instance the body uses: 'addThis' (a parameter of the containing type, "
            + "'thisParameterName'), 'addParameters' (a parameter for each instance value the body uses) or 'noParameters' "
            + "(none: a body that uses the instance no longer compiles). Default: ReSharper's choice for the body. A property "
            + "is made static as is. Conflicts are reported as 'severity: description  path:line', and nothing changes "
            + "unless 'force' is true. Set 'dryRun' to check without changing code. Provide symbolName or "
            + "filePath+line+column. Check with inspect_code, minSeverity 'error', wait 60.";

        public object InputSchema => new
        {
            type = "object",
            properties = new
            {
                symbolName = new { type = "string", description = "Method or property to make static (e.g. 'MyClass.Helper'). Alternative to filePath+line+column." },
                kind = new { type = "string", description = "Filter for symbolName: 'method' or 'property'." },
                filePath = new { type = "string", description = "Path to the file containing the member" },
                line = new { type = "integer", description = "1-based line number" },
                column = new { type = "integer", description = "1-based column number" },
                option = new { type = "string", @enum = new[] { "addThis", "addParameters", "noParameters" }, description = "What replaces the instance the body uses. Default: ReSharper's choice." },
                thisParameterName = new { type = "string", description = "Name of the parameter that replaces 'this'; implies option 'addThis'. Default: ReSharper's suggestion." },
                dryRun = new { type = "boolean", description = "Report the conflicts without changing any code. Default: false." },
                force = new { type = "boolean", description = "Make it static even when ReSharper reports conflicts. Default: false." }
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

            var name = PsiHelpers.MemberName(element);
            if (element.GetSourceFiles().IsEmpty)
                return new { error = $"'{name}' is compiled into a referenced assembly; only members declared in source can be made static." };
            MakeStaticOption? option = null;
            if (arguments["option"]?.ToString() is { } optionText)
            {
                if (!Enum.TryParse(optionText, true, out MakeStaticOption parsed) || !Enum.IsDefined(typeof(MakeStaticOption), parsed))
                    return new { error = $"'{optionText}' is not an option: use 'addThis', 'addParameters' or 'noParameters'." };
                option = parsed;
            }
            var thisName = arguments["thisParameterName"]?.ToString().Trim();
            if (!string.IsNullOrEmpty(thisName))
            {
                if (thisName.Contains(".") || !NamingUtil.IsValidQualifiedName(thisName, element.PresentationLanguage, CLRDeclaredElementType.PARAMETER))
                    return new { error = $"'{thisName}' is not a valid parameter name." };
                if (option is { } other && other != MakeStaticOption.AddThis)
                    return new { error = "thisParameterName goes with option 'addThis'." };
                option = MakeStaticOption.AddThis;
            }

            using var context = CompilationContexts.For(element);
            using var lifetime = new LifetimeDefinition();
            var dataContext = HeadlessContext.Create(_solution, _components, element, lifetime.Lifetime);
            var workflow = new MakeStaticWorkflow(_solution, "ReSharperMcp.MakeStatic", null) { WorkflowExecuterLifetime = lifetime.Lifetime };
            if (!workflow.IsAvailable(dataContext) || !workflow.Initialize(dataContext))
                return new { error = $"Make Static is not available for '{name}'. It works on instance methods and properties declared in source that are not virtual, abstract, override, extern or an interface implementation." };

            // A property gets no page: it is made static as is.
            IRefactoringPage pending = workflow.FirstPendingRefactoringPage;
            if (pending is MakeStaticPage page)
            {
                if (!page.Initialize(NullProgressIndicator.Create()))
                    return new { error = "Make Static stopped before the change." };
                if (option == MakeStaticOption.AddParameters && !page.CanHaveParameters
                    || option == MakeStaticOption.AddThis && page.ThisParameterName == null)
                    return new { error = $"ReSharper does not offer option '{option}' for '{name}'." };
                if (option is { } chosen)
                    page.Policy.Value = chosen;
                if (!string.IsNullOrEmpty(thisName))
                    page.ThisParameterName.Value = thisName;
            }
            else if (option is { } chosen && chosen != MakeStaticOption.NoParameters)
                return new { error = $"'{name}' can only be made static as is: pass no option." };
            for (; pending != null; pending = pending.Commit(NullProgressIndicator.Create())) { }
            if (!workflow.Validate())
                return new { error = $"ReSharper refuses to make '{name}' static." };

            var provider = workflow.DataProvider;
            var (file, line) = PsiHelpers.Declaration(element);
            var text = new StringBuilder().Append("make static ").Append(name)
                .Append(file != null ? $"  {SolutionRoot.Of(_solution).Relative(file)}:{line}" : "").AppendLine()
                .AppendLine(provider.Policy == MakeStaticOption.AddThis ? $"  parameter {provider.ThisParameterName} replaces 'this'"
                    : provider.Policy == MakeStaticOption.AddParameters ? "  a parameter for each instance value the body uses"
                    : workflow.Model.Collector?.EffectivelyStatic == false ? "  no parameters: the body uses the instance and will not compile"
                    : "  no parameters");
            using var transaction = _solution.CreateTransactionCookie(DefaultAction.Rollback, "ReSharperMcp.make_static", NullProgressIndicator.Create());
            if (!workflow.PreExecute(NullProgressIndicator.Create()))
                return text.Append("not made static: ReSharper stopped before the change.").ToString();
            var conflicts = RefactoringConflicts.Lines(workflow.ConflictSearcher?.SearchConflicts(NullProgressIndicator.Create(), false), _solution);
            if (conflicts == null)
                return text.Append("not made static: ReSharper could not check for conflicts.").ToString();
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
            }, "ReSharperMcp.make_static");

            if (!executed)
                return text.Append("not made static: ReSharper did not complete the refactoring.").ToString();
            if (dryRun)
                return text.Append("dry run: nothing changed.").ToString();
            if (!kept)
                return text.Append("not made static: resolve the conflicts first, or pass force: true.").ToString();
            if (!workflow.PostExecute(NullProgressIndicator.Create()))
                return text.Append("not made static: ReSharper stopped after the change, which was rolled back.").ToString();
            var committed = PsiHelpers.Committed(transaction.Commit(NullProgressIndicator.Create()));
            if (!committed.Successful)
                return text.Append($"not made static: the change could not be committed. {committed.EnsureWritableMessage}").ToString();

            workflow.SuccessfulFinish(NullProgressIndicator.Create());
            return text.Append("made static.").ToString();
        }
    }
}
