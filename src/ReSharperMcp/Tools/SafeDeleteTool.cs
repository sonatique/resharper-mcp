using System.Collections.Generic;
using System.Linq;
using System.Text;
using JetBrains.Application.Components;
using JetBrains.Application.Progress;
using JetBrains.DocumentManagers.Transactions;
using JetBrains.Lifetimes;
using JetBrains.ProjectModel;
using JetBrains.ReSharper.Psi;
using JetBrains.ReSharper.Refactorings.SafeDeleteTheSecond;
using JetBrains.ReSharper.Refactorings.SafeDeleteTheSecond.Impl;
using JetBrains.Util;
using Newtonsoft.Json.Linq;

namespace ReSharperMcp.Tools
{
    /// <summary>
    /// ReSharper's Safe Delete, run through its workflow the way the refactoring executer does, without the dialog:
    /// option pages keep their defaults, conflicts are searched before anything changes, and a solution transaction
    /// makes a dry run, or a refusal on conflicts, leave no trace.
    /// </summary>
    public class SafeDeleteTool : IMcpSelfTransactingWriteTool, IMcpEditTool
    {
        private readonly ISolution _solution;
        private readonly IComponentContainer _components;

        public SafeDeleteTool(ISolution solution, IComponentContainer components)
        {
            _solution = solution;
            _components = components;
        }

        public string Name => "safe_delete";

        public string Description =>
            "Delete a symbol through ReSharper's Safe Delete: a member, type, parameter or type parameter, and only "
            + "that one (not the members that override or implement it). A deleted parameter's arguments are removed at "
            + "every call; a deleted type's file is left empty. Usages that would break are reported as conflicts "
            + "('severity: description  path:line'), and nothing is deleted unless 'force' is true. Set 'dryRun' to see "
            + "the conflicts without changing code. Provide symbolName or filePath+line+column. Check the result with "
            + "get_file_errors.";

        public object InputSchema => new
        {
            type = "object",
            properties = new
            {
                symbolName = new { type = "string", description = "Symbol to delete (e.g. 'MyClass.Unused', 'MyClass'). Alternative to filePath+line+column." },
                kind = new { type = "string", description = "Filter by symbol kind when using symbolName: 'type', 'method', 'property', 'field', 'event'." },
                filePath = new { type = "string", description = "Path to the file containing the symbol" },
                line = new { type = "integer", description = "1-based line number" },
                column = new { type = "integer", description = "1-based column number" },
                dryRun = new { type = "boolean", description = "Report conflicts without changing any code. Default: false." },
                force = new { type = "boolean", description = "Delete even when ReSharper reports conflicts (usages that will break). Default: false." }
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
            if (element.GetSourceFiles().IsEmpty)
                return new { error = $"'{element.ShortName}' is compiled into a referenced assembly; only symbols declared in source can be deleted." };

            var name = PsiHelpers.MemberName(element);
            var (file, line) = PsiHelpers.Declaration(element);
            var location = $"{SolutionRoot.Of(_solution).Relative(file)}:{line}";
            using var context = CompilationContexts.For(element);
            using var lifetime = new LifetimeDefinition();
            var dataContext = HeadlessContext.Create(_solution, _components, element, lifetime.Lifetime);

            var workflow = new SafeDeleteWorkflow(_solution, "ReSharperMcp.SafeDelete") { WorkflowExecuterLifetime = lifetime.Lifetime };
            if (!workflow.IsAvailable(dataContext) || !workflow.Initialize(dataContext))
                return new { error = $"Safe Delete is not available for {element.GetElementType().PresentableName} '{name}'." };

            // Only the symbol itself: the pages read these choices instead of their defaults, which delete the whole
            // hierarchy of an overridable member.
            workflow.SetDataProvider(new SafeDeleteDataProvider(
                DeleteHierarchyMemberData.ProcessHierarchyMemberTypes.Single, false, DeleteClassData.UsagesProcessingTypes.None));
            for (var page = workflow.FirstPendingRefactoringPage; page != null; page = page.Commit(NullProgressIndicator.Create()))
                if (!page.Initialize(NullProgressIndicator.Create()))
                    return new { error = $"Safe Delete of '{name}' stopped at '{page.Title}'." };

            var text = new StringBuilder().Append("safe delete of ").Append(name).Append("  ").Append(location).AppendLine();
            using var transaction = _solution.CreateTransactionCookie(DefaultAction.Rollback, "ReSharperMcp.safe_delete", NullProgressIndicator.Create());
            var conflicts = RefactoringConflicts.Lines(workflow.ConflictSearcher?.SearchConflicts(NullProgressIndicator.Create(), false), _solution);
            if (conflicts == null)
                return text.Append("not deleted: ReSharper could not check for conflicts.").ToString();
            if (conflicts.Count > 0)
            {
                text.AppendLine($"conflicts ({conflicts.Count}):");
                foreach (var conflict in conflicts)
                    text.Append("  ").AppendLine(conflict);
            }

            if (dryRun)
                return text.Append("dry run: nothing changed.").ToString();
            if (conflicts.Count > 0 && !force)
                return text.Append("not deleted: resolve the conflicts first, or pass force: true.").ToString();

            // As ReSharper's executer does: the PSI changes roll back when Execute fails or throws.
            if (!PsiHelpers.ExecuteConditionally(_solution.GetPsiServices(), () => workflow.Execute(NullProgressIndicator.Create()), "ReSharperMcp.safe_delete"))
                return text.Append("not deleted: ReSharper did not complete the refactoring.").ToString();
            if (!workflow.PostExecute(NullProgressIndicator.Create()))
                return text.Append("not deleted: ReSharper stopped after the change, which was rolled back.").ToString();
            var committed = PsiHelpers.Committed(transaction.Commit(NullProgressIndicator.Create()));
            if (!committed.Successful)
                return text.Append($"not deleted: the change could not be committed. {committed.EnsureWritableMessage}").ToString();

            workflow.SuccessfulFinish(NullProgressIndicator.Create());
            return text.Append("deleted.").ToString();
        }
    }
}
