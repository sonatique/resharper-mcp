using System.Linq;
using System.Text;
using JetBrains.Application.Components;
using JetBrains.Application.Progress;
using JetBrains.DocumentManagers.Transactions;
using JetBrains.Lifetimes;
using JetBrains.ProjectModel;
using JetBrains.ReSharper.Psi;
using JetBrains.ReSharper.Psi.Naming.Impl;
using JetBrains.ReSharper.Refactorings.CopyType;
using JetBrains.ReSharper.Refactorings.CopyType.Model;
using JetBrains.Util;
using Newtonsoft.Json.Linq;

namespace ReSharperMcp.Tools
{
    /// <summary>
    /// ReSharper's Copy Type, run through its workflow without the dialog: a non-interactive data provider holds the
    /// page's choices, and a solution transaction makes a dry run, or a refusal on conflicts, leave no trace.
    /// </summary>
    public class CopyTypeTool : IMcpSelfTransactingWriteTool, IMcpEditTool
    {
        private readonly ISolution _solution;
        private readonly IComponentContainer _components;

        public CopyTypeTool(ISolution solution, IComponentContainer components)
        {
            _solution = solution;
            _components = components;
        }

        public string Name => "copy_type";

        public string Description =>
            "Copy a type under a new 'name' through ReSharper's Copy Type: a new file next to each of its files holds the "
            + "copy, with its usings; 'namespace' moves the copy to another namespace. Nested types are copied within "
            + "their containing type. Conflicts are reported as 'severity: description  path:line', and nothing changes "
            + "while there are any. Set 'dryRun' to see them without changing code. Provide symbolName or "
            + "filePath+line+column of the type. Check with inspect_code, minSeverity 'error', wait 60.";

        public object InputSchema => new
        {
            type = "object",
            properties = new
            {
                symbolName = new { type = "string", description = "Type to copy (e.g. 'Order'). Alternative to filePath+line+column." },
                filePath = new { type = "string", description = "Path to the file containing the type" },
                line = new { type = "integer", description = "1-based line number" },
                column = new { type = "integer", description = "1-based column number" },
                name = new { type = "string", description = "Name of the copy (e.g. 'OrderDraft')." },
                @namespace = new { type = "string", description = "Namespace of the copy. Default: the type's own." },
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
                "type",
                arguments["filePath"]?.ToString(),
                arguments["line"]?.Value<int>() ?? 0,
                arguments["column"]?.Value<int>() ?? 0);
            if (error != null) return error;
            if (element is not ITypeElement type)
                return new { error = $"'{element.ShortName}' is not a type; Copy Type works on one." };
            var symbol = type.GetClrName().FullName;
            if (element.GetSourceFiles().IsEmpty)
                return new { error = $"'{symbol}' is compiled into a referenced assembly; only types declared in source can be copied." };
            var newName = arguments["name"]?.ToString().Trim();
            if (string.IsNullOrEmpty(newName) || newName.Contains('.') || !NamingUtil.IsValidQualifiedName(newName, element.PresentationLanguage, CLRDeclaredElementType.CLASS))
                return new { error = "Pass the name of the copy in 'name'." };
            var namespaceName = arguments["namespace"]?.ToString().Trim();
            if (!string.IsNullOrEmpty(namespaceName) && !NamingUtil.IsValidQualifiedName(namespaceName, element.PresentationLanguage, CLRDeclaredElementType.NAMESPACE))
                return new { error = $"'{namespaceName}' is not a namespace name." };

            using var context = CompilationContexts.For(type);
            using var lifetime = new LifetimeDefinition();
            var dataContext = HeadlessContext.Create(_solution, _components, type, lifetime.Lifetime, textControl: true);
            var workflow = new CopyTypeWorkflow(_solution, "ReSharperMcp.CopyType") { WorkflowExecuterLifetime = lifetime.Lifetime };
            if (!workflow.IsAvailable(dataContext) || !workflow.Initialize(dataContext) || workflow.DataProvider == null)
                return new { error = $"Copy Type is not available for '{symbol}': it needs a type declared in source." };
            var suggested = workflow.DataProvider;
            if (!string.IsNullOrEmpty(namespaceName) && !suggested.CanSetNamespace)
                return new { error = $"'{symbol}' is nested; its copy stays in the containing type, so 'namespace' does not apply." };
            // The page's choices, as its Commit sets them.
            workflow.DataProvider = new CopyTypeDataProvider(string.IsNullOrEmpty(namespaceName) ? suggested.NamespaceName : namespaceName, newName)
            {
                CanSetNamespace = suggested.CanSetNamespace,
                NonInteractive = true
            };
            if (workflow.FirstPendingRefactoringPage != null || !workflow.Validate())
                return new { error = $"ReSharper refuses to copy '{symbol}'." };

            var (file, line) = PsiHelpers.Declaration(type);
            var target = string.IsNullOrEmpty(workflow.DataProvider.NamespaceName) ? newName : workflow.DataProvider.NamespaceName + "." + newName;
            var text = new StringBuilder().Append("copy type ").Append(symbol)
                .Append(file != null ? $"  {SolutionRoot.Of(_solution).Relative(file)}:{line}" : "")
                .Append(" as ").AppendLine(suggested.CanSetNamespace ? target : newName);
            var conflicts = RefactoringConflicts.Lines(workflow.ConflictSearcher?.SearchConflicts(NullProgressIndicator.Create(), false), _solution);
            if (conflicts?.Count > 0)
            {
                text.AppendLine($"conflicts ({conflicts.Count}):");
                foreach (var conflict in conflicts)
                    text.Append("  ").AppendLine(conflict);
                return text.Append(dryRun ? "dry run: nothing changed." : "not copied: resolve the conflicts first.").ToString();
            }

            using var transaction = _solution.CreateTransactionCookie(DefaultAction.Rollback, "ReSharperMcp.copy_type", NullProgressIndicator.Create());
            // PreExecute copies the files, outside a PSI transaction; the solution transaction removes them again.
            if (!workflow.PreExecute(NullProgressIndicator.Create()))
                return text.Append("not copied: a type of that name already exists, or ReSharper could not copy the file.").ToString();
            if (!PsiHelpers.ExecuteConditionally(_solution.GetPsiServices(),
                    () => workflow.Execute(NullProgressIndicator.Create()) && workflow.PostExecute(NullProgressIndicator.Create()), "ReSharperMcp.copy_type"))
                return text.Append("not copied: ReSharper did not complete the refactoring.").ToString();
            var files = workflow.DataModel.NewFiles.Values.Select(f => f.GetSourceFile()?.GetLocation().FullPath).Where(p => p != null && p != file).Distinct().ToList();
            foreach (var path in files)
                text.Append("  new file ").AppendLine(SolutionRoot.Of(_solution).Relative(path));
            if (dryRun)
                return text.Append("dry run: nothing changed.").ToString();
            var committed = PsiHelpers.Committed(transaction.Commit(NullProgressIndicator.Create()));
            if (!committed.Successful)
                return text.Append($"not copied: the change could not be committed. {committed.EnsureWritableMessage}").ToString();
            return text.Append("copied.").ToString();
        }
    }
}
