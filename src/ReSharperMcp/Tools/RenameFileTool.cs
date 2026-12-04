using System.IO;
using System.Linq;
using System.Text;
using JetBrains.Application.Components;
using JetBrains.Application.Progress;
using JetBrains.DocumentManagers.Transactions;
using JetBrains.Lifetimes;
using JetBrains.ProjectModel;
using JetBrains.ReSharper.Psi;
using JetBrains.ReSharper.Refactorings.RenameFile;
using JetBrains.Util;
using Newtonsoft.Json.Linq;

namespace ReSharperMcp.Tools
{
    /// <summary>
    /// ReSharper's Rename File, run through its workflow with a data provider instead of the dialog; a solution transaction
    /// makes a dry run, or a failure, leave no trace.
    /// </summary>
    public class RenameFileTool : IMcpSelfTransactingWriteTool, IMcpEditTool
    {
        private readonly ISolution _solution;
        private readonly IComponentContainer _components;

        public RenameFileTool(ISolution solution, IComponentContainer components)
        {
            _solution = solution;
            _components = components;
        }

        public string Name => "rename_file";

        public string Description =>
            "Rename a source file of the solution through ReSharper's Rename File: the project follows. The types in it keep "
            + "their names; rename_symbol renames a type. Refuses a name the folder already has. Set 'dryRun' to check "
            + "without changing anything.";

        public object InputSchema => new
        {
            type = "object",
            properties = new
            {
                filePath = new { type = "string", description = "File to rename" },
                name = new { type = "string", description = "New file name, with or without the extension (e.g. 'OrderLine' or 'OrderLine.cs')." },
                dryRun = new { type = "boolean", description = "Check without changing anything. Default: false." }
            },
            required = new[] { "filePath", "name" }
        };

        public object Execute(JObject arguments)
        {
            var dryRun = arguments["dryRun"]?.Value<bool>() ?? false;
            var resolved = PsiHelpers.ResolveFile(_solution, arguments["filePath"]?.ToString());
            if (!resolved.IsFound)
                return new { error = resolved.Error };
            var projectFile = resolved.ProjectFile ?? resolved.SourceFile.ToProjectFile();
            if (projectFile == null)
                return new { error = "This file is not part of a project." };
            var root = SolutionRoot.Of(_solution);
            var oldPath = projectFile.Location.FullPath;
            var name = arguments["name"]?.ToString().Trim();
            if (string.IsNullOrEmpty(name) || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
                return new { error = "Pass the new file name in 'name'." };
            var extension = Path.GetExtension(oldPath);
            // The data provider takes the name with its extension and keeps the file's own.
            if (!name.EndsWith(extension, System.StringComparison.OrdinalIgnoreCase)) name += extension;
            var newPath = Path.Combine(Path.GetDirectoryName(oldPath) ?? "", name);
            if (string.Equals(newPath, oldPath, System.StringComparison.OrdinalIgnoreCase))
                return new { error = $"'{root.Relative(oldPath)}' already has that name." };
            if (File.Exists(newPath) || Directory.Exists(newPath)
                || _solution.FindProjectItemsByLocation(VirtualFileSystemPath.Parse(newPath, InteractionContext.SolutionContext)).Any())
                return new { error = $"'{root.Relative(newPath)}' already exists; pass another name." };

            using var context = CompilationContexts.For(resolved.SourceFile);
            using var lifetime = new LifetimeDefinition();
            var dataContext = HeadlessContext.Create(_solution, _components, new IProjectModelElement[] { projectFile }, lifetime.Lifetime);
            var workflow = new RenameFileWorkflow(_solution, "ReSharperMcp.RenameFile") { WorkflowExecuterLifetime = lifetime.Lifetime };
            // Its type rename is a nested refactoring that only the IDE's driver runs: the file alone is renamed.
            workflow.SetDataProvider(new RenameFileDataProvider(name, false, projectFile));
            if (!workflow.IsAvailable(dataContext) || !workflow.Initialize(dataContext) || workflow.DataModel == null)
                return new { error = $"Rename File is not available for '{root.Relative(oldPath)}': it needs a source file of the solution's own code." };
            if (workflow.FirstPendingRefactoringPage != null || !workflow.Validate())
                return new { error = $"ReSharper refuses to rename '{root.Relative(oldPath)}'." };

            var text = new StringBuilder().Append("rename file ").Append(root.Relative(oldPath)).Append(" to ").AppendLine(name);
            using var transaction = _solution.CreateTransactionCookie(DefaultAction.Rollback, "ReSharperMcp.rename_file", NullProgressIndicator.Create());
            if (!workflow.PreExecute(NullProgressIndicator.Create()))
                return text.Append("not renamed: ReSharper stopped before the change.").ToString();
            // PostExecute renames the file, a project change outside the PSI transaction.
            if (!PsiHelpers.ExecuteConditionally(_solution.GetPsiServices(), () => workflow.Execute(NullProgressIndicator.Create()), "ReSharperMcp.rename_file"))
                return text.Append("not renamed: ReSharper did not complete the refactoring.").ToString();
            if (!workflow.PostExecute(NullProgressIndicator.Create()))
                return text.Append("not renamed: ReSharper could not rename the file.").ToString();
            if (dryRun)
                return text.Append("dry run: nothing changed.").ToString();
            var committed = PsiHelpers.Committed(transaction.Commit(NullProgressIndicator.Create()));
            if (!committed.Successful)
                return text.Append($"not renamed: the change could not be committed. {committed.EnsureWritableMessage}").ToString();
            workflow.SuccessfulFinish(NullProgressIndicator.Create());
            return text.Append("renamed.").ToString();
        }
    }
}
