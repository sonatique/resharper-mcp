using System.Collections.Generic;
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
using JetBrains.ReSharper.Psi.CSharp;
using JetBrains.ReSharper.Psi.CSharp.Tree;
using JetBrains.ReSharper.Psi.Files;
using JetBrains.ReSharper.Psi.Tree;
using JetBrains.ReSharper.Refactorings.CSharp.GlobalUsings.ConvertToGlobalUsing;
using JetBrains.ReSharper.Refactorings.CSharp.GlobalUsings.ConvertToNonGlobalUsing;
using JetBrains.Util;
using Newtonsoft.Json.Linq;

namespace ReSharperMcp.Tools
{
    /// <summary>
    /// ReSharper's Convert to Global Using and Convert to Non-Global Using, run through their workflows with data providers
    /// instead of the dialog; a solution transaction makes a dry run, or a refusal on conflicts, leave no trace.
    /// </summary>
    public class ConvertUsingTool : IMcpSelfTransactingWriteTool, IMcpEditTool
    {
        private static readonly MethodInfo GetPage = typeof(ConvertToGlobalUsingWorkflow).GetMethod("GetPage", BindingFlags.Instance | BindingFlags.NonPublic);

        private readonly ISolution _solution;
        private readonly IComponentContainer _components;

        public ConvertUsingTool(ISolution solution, IComponentContainer components)
        {
            _solution = solution;
            _components = components;
        }

        public string Name => "convert_using";

        public string Description =>
            "Turn a using directive into a global using, or back, through ReSharper's Convert to Global Using and Convert to "
            + "Non-Global Using. to 'global': the using of 'namespace' in 'filePath' becomes a global using in the "
            + "project's global usings file ('fileName', created when missing), and every file of the project loses the "
            + "same using. to 'local': the global using of 'namespace' in 'filePath' is removed, and each file that needs "
            + "it gets a using. Conflicts are reported as 'severity: description  path:line', and nothing changes while "
            + "there are any. Set 'dryRun' to see them without changing code. C# 10 and later. Check with inspect_code, "
            + "minSeverity 'error', wait 60.";

        public object InputSchema => new
        {
            type = "object",
            properties = new
            {
                filePath = new { type = "string", description = "File holding the using directive" },
                @namespace = new { type = "string", description = "Namespace the using imports (e.g. 'System.Text'), or the alias of a using alias." },
                to = new { type = "string", @enum = new[] { "global", "local" }, description = "'global' makes the using global; 'local' turns a global using into usings in the files that need it." },
                fileName = new { type = "string", description = "With to 'global': the project's global usings file, in the project folder. Default: GlobalUsings.cs." },
                dryRun = new { type = "boolean", description = "Report conflicts without changing any code. Default: false." }
            },
            required = new[] { "filePath", "namespace", "to" }
        };

        public object Execute(JObject arguments)
        {
            var dryRun = arguments["dryRun"]?.Value<bool>() ?? false;
            var to = arguments["to"]?.ToString().Trim().ToLowerInvariant();
            if (to != "global" && to != "local")
                return new { error = "Pass 'to': 'global' or 'local'." };
            var name = arguments["namespace"]?.ToString().Trim();
            if (string.IsNullOrEmpty(name))
                return new { error = "Pass the namespace the using imports in 'namespace'." };
            var resolved = PsiHelpers.ResolveFile(_solution, arguments["filePath"]?.ToString());
            if (!resolved.IsFound)
                return new { error = resolved.Error };
            var sourceFile = resolved.SourceFile;
            var root = SolutionRoot.Of(_solution);
            var path = root.Relative(sourceFile.GetLocation().FullPath);
            if (sourceFile.GetDominantPsiFile<CSharpLanguage>() is not ICSharpFile file)
                return new { error = $"'{path}' is not a C# file." };

            var global = to == "local";
            var directives = new List<IUsingDirective>();
            foreach (var directive in file.Descendants<IUsingDirective>())
                if (directive.IsGlobal == global && Imports(directive) == name)
                    directives.Add(directive);
            if (directives.Count == 0)
                return new { error = $"'{path}' has no {(global ? "global " : "")}using of '{name}'." };

            var text = new StringBuilder().Append("convert ").Append(global ? "global using " : "using ").Append(name)
                .Append("  ").Append(path).Append(':').Append((int)directives[0].GetDocumentStartOffset().ToDocumentCoords().Line + 1)
                .AppendLine(global ? " to usings in the files that need it" : " to a global using");
            using var context = CompilationContexts.For(sourceFile);
            using var lifetime = new LifetimeDefinition();
            var dataContext = HeadlessContext.Create(_solution, _components, new IProjectModelElement[] { sourceFile.ToProjectFile() }, lifetime.Lifetime);
            return global ? ToLocal(directives, dataContext, lifetime.Lifetime, text, dryRun)
                : ToGlobal(directives, arguments["fileName"]?.ToString().Trim(), dataContext, lifetime.Lifetime, text, dryRun);
        }

        private object ToLocal(List<IUsingDirective> directives, JetBrains.Application.DataContext.IDataContext dataContext, Lifetime lifetime, StringBuilder text, bool dryRun)
        {
            var workflow = new ConvertToNonGlobalUsingWorkflow(_solution, "ReSharperMcp.ConvertUsing") { WorkflowExecuterLifetime = lifetime };
            workflow.SetDataProvider(new ConvertToNonGlobalUsingDataProvider(directives));
            if (!workflow.IsAvailable(dataContext) || !workflow.Initialize(dataContext) || workflow.FirstPendingRefactoringPage != null || !workflow.Validate())
                return new { error = "ReSharper cannot convert this global using." };

            using var transaction = _solution.CreateTransactionCookie(DefaultAction.Rollback, "ReSharperMcp.convert_using", NullProgressIndicator.Create());
            // The search runs the change once, and keeps it when nothing conflicts.
            ConflictSearchResult search = null;
            var kept = PsiHelpers.ExecuteConditionally(_solution.GetPsiServices(), () =>
            {
                search = workflow.ConflictSearcher?.SearchConflicts(NullProgressIndicator.Create(), !dryRun);
                return search?.PerformedRefactoring == true;
            }, "ReSharperMcp.convert_using");
            var conflicts = RefactoringConflicts.Lines(search, _solution);
            if (conflicts == null)
                return text.Append("not converted: ReSharper did not complete the refactoring.").ToString();
            return Finish(workflow, transaction, kept, conflicts, text, dryRun);
        }

        private object ToGlobal(List<IUsingDirective> directives, string fileName, JetBrains.Application.DataContext.IDataContext dataContext, Lifetime lifetime, StringBuilder text, bool dryRun)
        {
            if (!string.IsNullOrEmpty(fileName) && (fileName.IndexOfAny(System.IO.Path.GetInvalidFileNameChars()) >= 0 || fileName.Contains('/')))
                return new { error = $"'{fileName}' is not a file name." };
            var conflictTexts = new List<string>();
            var workflow = new ConvertToGlobalUsingWorkflow(_solution, "ReSharperMcp.ConvertUsing") { WorkflowExecuterLifetime = lifetime };
            workflow.SetDataProvider(new ConvertToGlobalUsingDataProvider(directives, conflictTexts));
            if (!workflow.IsAvailable(dataContext) || !workflow.Initialize(dataContext) || workflow.DataModel == null)
                return new { error = "ReSharper cannot convert this using: global usings need C# 10 or later in every target framework of the project." };
            // The page sequence fills the model's list, the given usings checked, before it shows the page.
            if (GetPage == null || GetPage.Invoke(workflow, new object[] { NullProgressIndicator.Create() }) == null)
                return new { error = "ReSharper could not list the usings of the project." };
            if (!string.IsNullOrEmpty(fileName))
                workflow.DataModel.GlobalUsingsFileName = System.IO.Path.HasExtension(fileName) ? fileName : fileName + ".cs";
            if (!workflow.DataModel.HasValidUsings() || !workflow.Validate())
                return new { error = "ReSharper refuses to convert this using." };
            text.Append("  global usings file: ").AppendLine(workflow.DataModel.GlobalUsingsFileName);

            using var transaction = _solution.CreateTransactionCookie(DefaultAction.Rollback, "ReSharperMcp.convert_using", NullProgressIndicator.Create());
            // PreExecute adds the global usings file when missing, outside the PSI transaction; the solution transaction removes it again.
            if (!workflow.PreExecute(NullProgressIndicator.Create()))
                return text.Append("not converted: ReSharper could not find or create the global usings file.").ToString();
            // The change reads the new file, which must be parsed first.
            _solution.GetPsiServices().Files.CommitAllDocuments();
            var kept = PsiHelpers.ExecuteConditionally(_solution.GetPsiServices(),
                () => workflow.Execute(NullProgressIndicator.Create()) && workflow.PostExecute(NullProgressIndicator.Create()) && !dryRun && conflictTexts.Count == 0,
                "ReSharperMcp.convert_using");
            return Finish(workflow, transaction, kept, conflictTexts.Distinct().ToList(), text, dryRun);
        }

        private object Finish(RefactoringWorkflowBase workflow, IProjectModelTransactionCookie transaction, bool kept, List<string> conflicts, StringBuilder text, bool dryRun)
        {
            if (conflicts.Count > 0)
            {
                text.AppendLine($"conflicts ({conflicts.Count}):");
                foreach (var conflict in conflicts)
                    text.Append("  ").AppendLine(conflict);
            }

            if (dryRun)
                return text.Append("dry run: nothing changed.").ToString();
            if (!kept)
                return text.Append(conflicts.Count > 0 ? "not converted: resolve the conflicts first."
                    : "not converted: ReSharper did not complete the refactoring.").ToString();
            var committed = PsiHelpers.Committed(transaction.Commit(NullProgressIndicator.Create()));
            if (!committed.Successful)
                return text.Append($"not converted: the change could not be committed. {committed.EnsureWritableMessage}").ToString();
            workflow.SuccessfulFinish(NullProgressIndicator.Create());
            return text.Append("converted.").ToString();
        }

        /// <summary>What a using imports, as written: 'System.Text', or the alias of 'X = System.Text'.</summary>
        private static string Imports(IUsingDirective directive)
        {
            var written = directive.GetText().Trim().TrimEnd(';').Trim();
            foreach (var prefix in new[] { "global ", "using ", "static " })
                if (written.StartsWith(prefix)) written = written.Substring(prefix.Length).TrimStart();
            var alias = written.IndexOf('=');
            return alias >= 0 ? written.Substring(0, alias).Trim() : written;
        }
    }
}
