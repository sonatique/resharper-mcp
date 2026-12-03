using System.Collections.Generic;
using System.Text;
using JetBrains.Application.Components;
using JetBrains.Application.Progress;
using JetBrains.DocumentManagers.Transactions;
using JetBrains.Lifetimes;
using JetBrains.ProjectModel;
using JetBrains.ReSharper.Psi;
using JetBrains.ReSharper.Psi.Caches;
using JetBrains.ReSharper.Psi.Naming.Impl;
using JetBrains.ReSharper.Refactorings.Move.MoveToNamespace;
using JetBrains.Util;
using Newtonsoft.Json.Linq;

namespace ReSharperMcp.Tools
{
    /// <summary>
    /// ReSharper's Move to Namespace, run through its workflow without the dialog: the data provider supplies the
    /// target namespace, and a solution transaction makes a dry run, or a refusal on conflicts, leave no trace.
    /// </summary>
    public class MoveToNamespaceTool : IMcpSelfTransactingWriteTool, IMcpEditTool
    {
        private readonly ISolution _solution;
        private readonly IComponentContainer _components;

        public MoveToNamespaceTool(ISolution solution, IComponentContainer components)
        {
            _solution = solution;
            _components = components;
        }

        public string Name => "move_to_namespace";

        public string Description =>
            "Move a type to another namespace through ReSharper's Move to Namespace: its namespace declaration changes "
            + "where it is declared (all parts of a partial type), and every file that uses it gets the using "
            + "directives it needs. The file stays where it is. Conflicts are reported as 'severity: description  "
            + "path:line', and nothing moves unless 'force' is true. Set 'dryRun' to see the conflicts without changing "
            + "code. Provide symbolName or filePath+line+column. Check with inspect_code, minSeverity 'error', wait 60.";

        public object InputSchema => new
        {
            type = "object",
            properties = new
            {
                symbolName = new { type = "string", description = "Type to move (e.g. 'MyClass', 'Old.Namespace.MyClass'). Alternative to filePath+line+column." },
                filePath = new { type = "string", description = "Path to the file containing the type" },
                line = new { type = "integer", description = "1-based line number" },
                column = new { type = "integer", description = "1-based column number" },
                @namespace = new { type = "string", description = "Fully qualified target namespace (e.g. 'Company.Product.Feature')." },
                dryRun = new { type = "boolean", description = "Report conflicts without changing any code. Default: false." },
                force = new { type = "boolean", description = "Move even when ReSharper reports conflicts. Default: false." }
            },
            required = new[] { "namespace" }
        };

        public object Execute(JObject arguments)
        {
            var target = arguments["namespace"]?.ToString().Trim() ?? "";
            var dryRun = arguments["dryRun"]?.Value<bool>() ?? false;
            var force = arguments["force"]?.Value<bool>() ?? false;
            if (target.Length == 0)
                return new { error = "Pass 'namespace': the fully qualified namespace to move the type to." };
            var (element, error) = PsiHelpers.ResolveFromArgs(
                _solution,
                arguments["symbolName"]?.ToString(),
                "type",
                arguments["filePath"]?.ToString(),
                arguments["line"]?.Value<int>() ?? 0,
                arguments["column"]?.Value<int>() ?? 0);

            if (error != null) return error;
            if (element is not ITypeElement type)
                return new { error = $"'{element.ShortName}' is not a type; Move to Namespace moves types." };
            if (element.GetSourceFiles().IsEmpty)
                return new { error = $"'{element.ShortName}' is compiled into a referenced assembly; only types declared in source can be moved." };

            var current = type.GetContainingNamespace().QualifiedName;
            var name = type.GetClrName().FullName;
            if (target == current)
                return new { error = $"'{name}' is already in namespace '{target}'." };
            if (!NamingUtil.IsValidQualifiedName(target, element.PresentationLanguage, CLRDeclaredElementType.NAMESPACE))
                return new { error = $"'{target}' is not a valid namespace name." };

            var (file, line) = PsiHelpers.Declaration(element);
            var location = $"{SolutionRoot.Of(_solution).Relative(file)}:{line}";
            using var context = CompilationContexts.For(element);
            using var lifetime = new LifetimeDefinition();
            var dataContext = HeadlessContext.Create(_solution, _components, element, lifetime.Lifetime);

            // The data model takes the target from the provider when the workflow initializes, and no page is shown.
            var workflow = new MoveToNamespaceWorkflow(_solution, "ReSharperMcp.MoveToNamespace") { WorkflowExecuterLifetime = lifetime.Lifetime };
            workflow.SetDataProvider(new MoveToNamespaceDataProvider(target));
            if (!workflow.IsAvailable(dataContext) || !workflow.Initialize(dataContext))
                return new { error = $"Move to Namespace is not available for '{name}' (a nested type moves with its containing type)." };
            var invalid = workflow.GetErrorMessageText(target)?.Text;
            if (!string.IsNullOrEmpty(invalid))
                return new { error = invalid };

            var text = new StringBuilder().Append("move of ").Append(name).Append(" to namespace ")
                .Append(target).Append("  ").Append(location).AppendLine();
            using var transaction = _solution.CreateTransactionCookie(DefaultAction.Rollback, "ReSharperMcp.move_to_namespace", NullProgressIndicator.Create());
            var searcher = workflow.ConflictSearcher;
            var conflicts = searcher == null ? new List<string>() : RefactoringConflicts.Lines(searcher.SearchConflicts(NullProgressIndicator.Create(), false), _solution);
            if (conflicts == null)
                return text.Append("not moved: ReSharper could not check for conflicts.").ToString();
            // ReSharper's own search lets a type join a namespace that already declares that name.
            var simpleName = current.Length == 0 ? name : name.Substring(current.Length + 1);
            var scope = _solution.GetPsiServices().Symbols.GetSymbolScope(LibrarySymbolScope.FULL, element.CaseSensitiveName);
            if (scope.GetTypeElementByCLRName($"{target}.{simpleName}") is { } clash)
                conflicts.Add($"error: namespace '{target}' already has a type '{clash.ShortName}'{Where(clash)}");
            if (scope.GetTypeElementByCLRName(target) is { } sameName)
                conflicts.Add($"error: '{target}' is a type, so it cannot also be a namespace{Where(sameName)}");

            if (conflicts.Count > 0)
            {
                text.AppendLine($"conflicts ({conflicts.Count}):");
                foreach (var conflict in conflicts)
                    text.Append("  ").AppendLine(conflict);
            }

            if (dryRun)
                return text.Append("dry run: nothing changed.").ToString();
            if (conflicts.Count > 0 && !force)
                return text.Append("not moved: resolve the conflicts first, or pass force: true.").ToString();

            // As ReSharper's executer does: the PSI changes roll back when Execute fails or throws.
            if (!PsiHelpers.ExecuteConditionally(_solution.GetPsiServices(), () => workflow.Execute(NullProgressIndicator.Create()), "ReSharperMcp.move_to_namespace"))
                return text.Append("not moved: ReSharper did not complete the refactoring.").ToString();
            if (!workflow.PostExecute(NullProgressIndicator.Create()))
                return text.Append("not moved: ReSharper stopped after the change, which was rolled back.").ToString();
            var committed = PsiHelpers.Committed(transaction.Commit(NullProgressIndicator.Create()));
            if (!committed.Successful)
                return text.Append($"not moved: the change could not be committed. {committed.EnsureWritableMessage}").ToString();

            workflow.SuccessfulFinish(NullProgressIndicator.Create());
            return text.Append("moved.").ToString();
        }

        private string Where(IDeclaredElement element)
        {
            var (file, line) = PsiHelpers.Declaration(element);
            return file != null ? $"  {SolutionRoot.Of(_solution).Relative(file)}:{line}" : "";
        }
    }
}
