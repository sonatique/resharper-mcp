using System.Collections.Generic;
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
using JetBrains.ReSharper.Refactorings.TransformParameters;
using JetBrains.Util;
using Newtonsoft.Json.Linq;

namespace ReSharperMcp.Tools
{
    /// <summary>
    /// ReSharper's Transform Parameters, run through its workflow without the dialog: the page's choices are set on its
    /// view model, and a solution transaction makes a dry run, or a refusal on conflicts, leave no trace.
    /// </summary>
    public class TransformParametersTool : IMcpSelfTransactingWriteTool, IMcpEditTool
    {
        private static readonly Dictionary<string, ParametersEntityKind> Kinds = new()
        {
            ["class"] = ParametersEntityKind.CLASS_PROPERTIES,
            ["fields"] = ParametersEntityKind.CLASS_FIELDS,
            ["record"] = ParametersEntityKind.CLASS_RECORD
        };

        private readonly ISolution _solution;
        private readonly IComponentContainer _components;

        public TransformParametersTool(ISolution solution, IComponentContainer components)
        {
            _solution = solution;
            _components = components;
        }

        public string Name => "transform_parameters";

        public string Description =>
            "Replace parameters of a method or constructor with one parameter of a new type through ReSharper's Transform "
            + "Parameters: the new type holds them as properties ('class', the default), as fields, or as a record, and every "
            + "call and override follows. 'parameters' names the ones replaced (default: "
            + "every one passed by value). 'className' defaults to the method's name and 'Parameters'. Conflicts are "
            + "reported as 'severity: description  path:line', and nothing changes while there are any. Set 'dryRun' to see "
            + "them without changing code. Provide symbolName or filePath+line+column. Check with inspect_code, minSeverity "
            + "'error', wait 60.";

        public object InputSchema => new
        {
            type = "object",
            properties = new
            {
                symbolName = new { type = "string", description = "Method or constructor (e.g. 'Order.Ship'). Alternative to filePath+line+column." },
                filePath = new { type = "string", description = "Path to the file containing the method" },
                line = new { type = "integer", description = "1-based line number" },
                column = new { type = "integer", description = "1-based column number" },
                parameters = new
                {
                    type = "array",
                    description = "Names of the parameters to replace, passed by value. Default: every one passed by value.",
                    items = new { type = "string" }
                },
                @as = new { type = "string", @enum = Kinds.Keys.ToArray(), description = "What replaces them: a class with properties, a class with fields, or a record. Default: class." },
                className = new { type = "string", description = "Name of the new type. Default: the method's name and 'Parameters'." },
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
            var name = PsiHelpers.MemberName(element);
            if (element is not (IMethod or IConstructor) || element is not IParametersOwner owner)
                return new { error = $"'{name}' is not a method or constructor; Transform Parameters works on one." };
            if (element.GetSourceFiles().IsEmpty)
                return new { error = $"'{name}' is compiled into a referenced assembly; only methods declared in source can be transformed." };

            var asText = arguments["as"]?.ToString().Trim() ?? "class";
            if (!Kinds.TryGetValue(asText, out var kind))
                return new { error = $"'as' must be one of {string.Join(", ", Kinds.Keys)}." };
            var className = arguments["className"]?.ToString().Trim();
            if (string.IsNullOrEmpty(className))
                className = (owner is IConstructor ? owner.GetContainingType()?.ShortName : owner.ShortName) + "Parameters";
            else if (className.Contains('.') || !NamingUtil.IsValidQualifiedName(className, element.PresentationLanguage, CLRDeclaredElementType.CLASS))
                return new { error = $"'{className}' is not a valid class name." };

            using var context = CompilationContexts.For(element);
            using var lifetime = new LifetimeDefinition();
            var dataContext = HeadlessContext.Create(_solution, _components, element, lifetime.Lifetime);
            var workflow = new Workflow(_solution) { WorkflowExecuterLifetime = lifetime.Lifetime };
            if (!workflow.IsAvailable(dataContext) || !workflow.Initialize(dataContext))
                return new { error = $"Transform Parameters is not available for '{name}': it works on methods and constructors declared in source, not local functions." };

            // The page's choices: the parameters checked, what replaces them, and the new type's name.
            var model = workflow.ViewModel;
            var infos = model.ParameterInfos;
            var names = arguments["parameters"] is JArray list ? list.Select(item => item.ToString().Trim()).ToList() : null;
            foreach (var missing in names?.Where(n => infos.All(info => info.Parameter.ShortName != n)) ?? Enumerable.Empty<string>())
                return new { error = $"'{name}' has no parameter '{missing}': " + string.Join(", ", infos.Select(info => info.Parameter.ShortName)) + "." };
            foreach (var info in infos)
                info.Included = names?.Contains(info.Parameter.ShortName) ?? info.Kind == TransformParameterKind.IN;
            foreach (var info in model.ReturnInfos)
                info.Included = false;
            var included = infos.Where(info => info.Included).ToList();
            if (included.Count == 0)
                return new { error = $"'{name}' has no parameter to transform." };
            if (included.FirstOrDefault(info => info.Kind != TransformParameterKind.IN) is { } byRef)
                return new { error = $"'{byRef.Parameter.ShortName}' is not passed by value, so it cannot go in the new type; leave it out of 'parameters'." };
            model.InEntityType = kind;
            model.InTargetClassName = className;
            model.OutEntityType = ParametersEntityKind.NONE;
            if (!workflow.Validate())
                return new { error = $"ReSharper refuses to transform the parameters of '{name}'." };

            var (file, line) = PsiHelpers.Declaration(element);
            var text = new StringBuilder().Append("transform parameters of ").Append(name)
                .Append(file != null ? $"  {SolutionRoot.Of(_solution).Relative(file)}:{line}" : "").AppendLine()
                .Append("  ").Append(string.Join(", ", included.Select(info => info.Parameter.ShortName)))
                .Append(" into ").Append(asText).Append(" ").Append(className).AppendLine();
            using var transaction = _solution.CreateTransactionCookie(DefaultAction.Rollback, "ReSharperMcp.transform_parameters", NullProgressIndicator.Create());
            // The search runs the change once, and keeps it when nothing conflicts.
            ConflictSearchResult search = null;
            var kept = PsiHelpers.ExecuteConditionally(_solution.GetPsiServices(), () =>
            {
                search = workflow.ConflictSearcher?.SearchConflicts(NullProgressIndicator.Create(), !dryRun);
                return search?.PerformedRefactoring == true;
            }, "ReSharperMcp.transform_parameters");
            var conflicts = RefactoringConflicts.Lines(search, _solution);
            if (conflicts == null)
                return text.Append("not transformed: ReSharper did not complete the refactoring.").ToString();
            if (conflicts.Count > 0)
            {
                text.AppendLine($"conflicts ({conflicts.Count}):");
                foreach (var conflict in conflicts)
                    text.Append("  ").AppendLine(conflict);
            }

            if (dryRun)
                return text.Append("dry run: nothing changed.").ToString();
            if (!kept)
                return text.Append(conflicts.Count > 0 ? "not transformed: resolve the conflicts first."
                    : "not transformed: ReSharper did not complete the refactoring.").ToString();
            var committed = PsiHelpers.Committed(transaction.Commit(NullProgressIndicator.Create()));
            if (!committed.Successful)
                return text.Append($"not transformed: the change could not be committed. {committed.EnsureWritableMessage}").ToString();

            workflow.SuccessfulFinish(NullProgressIndicator.Create());
            return text.Append("transformed.").ToString();
        }

        /// <summary>The workflow without its page, whose choices are set on the view model.</summary>
        private sealed class Workflow : TransformParametersWorkflow
        {
            public Workflow(ISolution solution) : base(solution, "ReSharperMcp.TransformParameters") { }

            public override IRefactoringPage FirstPendingRefactoringPage => null;
        }
    }
}
