using System;
using System.IO;
using System.Linq;
using System.Text;
using JetBrains.Application.Components;
using JetBrains.Application.Progress;
using JetBrains.DocumentManagers.Transactions;
using JetBrains.Lifetimes;
using JetBrains.ProjectModel;
using JetBrains.ReSharper.Psi;
using JetBrains.ReSharper.Psi.Tree;
using JetBrains.ReSharper.Refactorings.Move.Impl;
using JetBrains.ReSharper.Refactorings.Move.MoveTypeDeclarationToFile;
using JetBrains.Util;
using Newtonsoft.Json.Linq;

namespace ReSharperMcp.Tools
{
    /// <summary>
    /// ReSharper's Move to Another File, run through its workflow without the dialog: the data provider supplies the
    /// file name, and a solution transaction makes a failure leave no trace.
    /// </summary>
    public class MoveToFileTool : IMcpSelfTransactingWriteTool, IMcpEditTool
    {
        private readonly ISolution _solution;
        private readonly IComponentContainer _components;

        public MoveToFileTool(ISolution solution, IComponentContainer components)
        {
            _solution = solution;
            _components = components;
        }

        public string Name => "move_to_file";

        public string Description =>
            "Move a type declaration to a new file in the same folder through ReSharper's Move to Another File: the new "
            + "file gets the namespace and the using directives the type needs, and the old file loses the declaration. "
            + "A type that is the only declaration in its file has its file renamed instead. 'fileName' defaults to the "
            + "type's name; a name the folder already has is refused. Set 'dryRun' to see what would happen. Provide "
            + "symbolName or filePath+line+column (for a partial type, the part to move). Check with inspect_code, "
            + "minSeverity 'error', wait 60.";

        public object InputSchema => new
        {
            type = "object",
            properties = new
            {
                symbolName = new { type = "string", description = "Type to move (e.g. 'MyClass', 'My.Namespace.MyClass'). Alternative to filePath+line+column." },
                filePath = new { type = "string", description = "Path to the file containing the type" },
                line = new { type = "integer", description = "1-based line number" },
                column = new { type = "integer", description = "1-based column number" },
                fileName = new { type = "string", description = "Name of the new file, in the same folder (e.g. 'MyClass.cs'). Default: the type's name." },
                dryRun = new { type = "boolean", description = "Report what would happen without changing anything. Default: false." }
            }
        };

        public object Execute(JObject arguments)
        {
            var dryRun = arguments["dryRun"]?.Value<bool>() ?? false;
            var filePath = arguments["filePath"]?.ToString();
            var (element, error) = PsiHelpers.ResolveFromArgs(
                _solution,
                arguments["symbolName"]?.ToString(),
                "type",
                filePath,
                arguments["line"]?.Value<int>() ?? 0,
                arguments["column"]?.Value<int>() ?? 0);

            if (error != null) return error;
            if (element is not ITypeElement type)
                return new { error = $"'{element.ShortName}' is not a type; Move to Another File moves types." };
            if (element.GetSourceFiles().IsEmpty)
                return new { error = $"'{element.ShortName}' is compiled into a referenced assembly; only types declared in source can be moved." };
            if (type.GetContainingType() != null)
                return new { error = $"'{element.ShortName}' is nested in '{type.GetContainingType().ShortName}'; only top-level types can be moved to another file." };

            var root = SolutionRoot.Of(_solution);
            var declarations = element.GetDeclarations().Where(declaration => declaration.GetSourceFile() != null).ToList();
            var requested = filePath == null ? null : root.Absolute(filePath);
            var declaration = declarations.Count == 1
                ? declarations[0]
                : declarations.FirstOrDefault(part => requested != null
                    && string.Equals(part.GetSourceFile().GetLocation().FullPath, requested, StringComparison.OrdinalIgnoreCase));
            if (declaration == null)
                return new { error = $"'{element.ShortName}' is partial, declared in {string.Join(", ", declarations.Select(part => root.Relative(part.GetSourceFile().GetLocation().FullPath)))}; pass filePath+line+column of the part to move." };

            var projectFile = declaration.GetSourceFile().ToProjectFile();
            if (projectFile?.ParentFolder == null)
                return new { error = $"'{element.ShortName}' is not declared in a file of a project." };
            var current = projectFile.Location;
            var extension = current.ExtensionWithDot;
            var fileName = arguments["fileName"]?.ToString().Trim();
            if (string.IsNullOrEmpty(fileName))
                fileName = element.ShortName + extension;
            else if (Path.GetExtension(fileName).Length == 0)
                fileName += extension;
            if (fileName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || Path.GetFileNameWithoutExtension(fileName).Trim('.').Length == 0)
                return new { error = $"'{fileName}' is not a file name; the new file goes in the folder of '{root.Relative(current.FullPath)}'." };
            if (!string.Equals(Path.GetExtension(fileName), extension, StringComparison.OrdinalIgnoreCase))
                return new { error = $"'{fileName}' must keep the extension '{extension}'." };
            if (string.Equals(fileName, current.Name, StringComparison.OrdinalIgnoreCase))
                return new { error = $"'{element.ShortName}' is already in '{root.Relative(current.FullPath)}'." };

            // ReSharper deletes a file of that name that the project does not list.
            var target = Path.Combine(current.Directory.FullPath, fileName);
            if (File.Exists(target) || Directory.Exists(target)
                || projectFile.ParentFolder.GetSubItems().Any(item => string.Equals(item.Name, fileName, StringComparison.OrdinalIgnoreCase)))
                return new { error = $"'{root.Relative(target)}' already exists; pass another fileName." };

            var range = TreeNodeExtensions.GetDocumentRange(declaration);
            var line = range.IsValid() ? PsiHelpers.GetLineColumn(range.StartOffset).line : 0;
            using var context = CompilationContexts.For(element);
            using var lifetime = new LifetimeDefinition();
            var dataContext = HeadlessContext.Create(_solution, _components, element, lifetime.Lifetime);
            var workflow = new MoveToFileWorkflow(_solution, "ReSharperMcp.MoveToFile", null) { WorkflowExecuterLifetime = lifetime.Lifetime };
            workflow.SetDataProvider(new MoveToFileDataProvider(fileName, declaration, true));
            if (!workflow.IsAvailable(dataContext) || !workflow.Initialize(dataContext))
                return new { error = $"Move to Another File is not available for '{element.ShortName}'." };

            // Alone in its file, the type keeps the file, which takes the new name.
            var rename = workflow.DataModel.CanRemoveFiles;
            var text = new StringBuilder().Append("move of ").Append(type.GetClrName().FullName).Append("  ")
                .Append(root.Relative(current.FullPath)).Append(':').Append(line).AppendLine()
                .Append(rename ? "  the file declares nothing else, so it is renamed to " : "  to new file ")
                .AppendLine(root.Relative(target));
            if (dryRun)
                return text.Append("dry run: nothing changed.").ToString();

            using var transaction = _solution.CreateTransactionCookie(DefaultAction.Rollback, "ReSharperMcp.move_to_file", NullProgressIndicator.Create());
            if (!workflow.PreExecute(NullProgressIndicator.Create()))
                return text.Append("not moved: ReSharper stopped before creating the file.").ToString();
            if (!PsiHelpers.ExecuteConditionally(_solution.GetPsiServices(), () => workflow.Execute(NullProgressIndicator.Create()), "ReSharperMcp.move_to_file"))
                return text.Append("not moved: ReSharper did not complete the refactoring.").ToString();
            if (!workflow.PostExecute(NullProgressIndicator.Create()))
                return text.Append("not moved: ReSharper stopped after the change, which was rolled back.").ToString();
            var committed = PsiHelpers.Committed(transaction.Commit(NullProgressIndicator.Create()));
            if (!committed.Successful)
                return text.Append($"not moved: the change could not be committed. {committed.EnsureWritableMessage}").ToString();

            // Not SuccessfulFinish: it opens the new file in the editor.
            return text.Append("moved.").ToString();
        }
    }
}
