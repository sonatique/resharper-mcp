using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using JetBrains.Application.Components;
using JetBrains.Application.Progress;
using JetBrains.DocumentManagers.Transactions;
using JetBrains.Lifetimes;
using JetBrains.ProjectModel;
using JetBrains.ReSharper.Psi;
using JetBrains.ReSharper.Psi.Naming.Impl;
using JetBrains.ReSharper.Refactorings.MoveMembers.Common;
using JetBrains.ReSharper.Refactorings.MoveMembers.ImplExtractInterface;
using JetBrains.Util;
using Newtonsoft.Json.Linq;

namespace ReSharperMcp.Tools
{
    /// <summary>
    /// ReSharper's Extract Interface, run through its workflow without the dialog: a data provider makes the workflow
    /// skip its page, the model gets the page's choices, and a solution transaction makes a dry run, or a refusal on
    /// conflicts, leave no trace, the new file included.
    /// </summary>
    public class ExtractInterfaceTool : IMcpSelfTransactingWriteTool, IMcpEditTool
    {
        private readonly ISolution _solution;
        private readonly IComponentContainer _components;

        public ExtractInterfaceTool(ISolution solution, IComponentContainer components)
        {
            _solution = solution;
            _components = components;
        }

        public string Name => "extract_interface";

        public string Description =>
            "Extract an interface from a class, struct or interface through ReSharper's Extract Interface: a new interface "
            + "declares the 'members' chosen (by default the public instance members the type declares), and the type "
            + "implements it. It goes to a new file named after it next to the type's, or with 'sameFile' into the "
            + "type's file. 'interfaceName' defaults to ReSharper's ('I' and the type's name). Conflicts, such as a type "
            + "of that name in the namespace, are reported as 'severity: description  path:line', and nothing changes "
            + "unless 'force' is true. Set 'dryRun' to see the conflicts without changing code. Provide symbolName or "
            + "filePath+line+column of the type. Check with inspect_code, minSeverity 'error', wait 60.";

        public object InputSchema => new
        {
            type = "object",
            properties = new
            {
                symbolName = new { type = "string", description = "Type to extract the interface from (e.g. 'MyClass'). Alternative to filePath+line+column." },
                filePath = new { type = "string", description = "Path to the file containing the type" },
                line = new { type = "integer", description = "1-based line number" },
                column = new { type = "integer", description = "1-based column number" },
                members = new
                {
                    type = "array",
                    description = "Names of the instance members the interface declares; overloads go together. Default: the public ones the type declares.",
                    items = new { type = "string" }
                },
                interfaceName = new { type = "string", description = "Name of the new interface. Default: 'I' and the type's name." },
                sameFile = new { type = "boolean", description = "Declare the interface in the type's file instead of a new file. Default: false." },
                dryRun = new { type = "boolean", description = "Report conflicts without changing any code. Default: false." },
                force = new { type = "boolean", description = "Extract even when ReSharper reports conflicts. Default: false." }
            }
        };

        public object Execute(JObject arguments)
        {
            var dryRun = arguments["dryRun"]?.Value<bool>() ?? false;
            var force = arguments["force"]?.Value<bool>() ?? false;
            var sameFile = arguments["sameFile"]?.Value<bool>() ?? false;
            var (element, error) = PsiHelpers.ResolveFromArgs(
                _solution,
                arguments["symbolName"]?.ToString(),
                "type",
                arguments["filePath"]?.ToString(),
                arguments["line"]?.Value<int>() ?? 0,
                arguments["column"]?.Value<int>() ?? 0);
            if (error != null) return error;
            if (element is not ITypeElement type)
                return new { error = $"'{element.ShortName}' is not a type; Extract Interface works on a class, struct or interface." };
            if (element.GetSourceFiles().IsEmpty)
                return new { error = $"'{element.ShortName}' is compiled into a referenced assembly; only types declared in source can get an interface extracted." };

            var name = arguments["interfaceName"]?.ToString().Trim();
            if (!string.IsNullOrEmpty(name) && (name.Contains('.') || !NamingUtil.IsValidQualifiedName(name, element.PresentationLanguage, CLRDeclaredElementType.INTERFACE)))
                return new { error = $"'{name}' is not a valid interface name." };

            using var context = CompilationContexts.For(type);
            using var lifetime = new LifetimeDefinition();
            var dataContext = HeadlessContext.Create(_solution, _components, type, lifetime.Lifetime);
            var workflow = new ExtractInterface(_solution) { WorkflowExecuterLifetime = lifetime.Lifetime };
            if (!workflow.IsAvailable(dataContext) || !workflow.Initialize(dataContext))
                return new { error = $"ReSharper cannot extract an interface from '{type.GetClrName().FullName}'." };

            var model = workflow.DataModel;
            if (!string.IsNullOrEmpty(name))
                model.ClassName = name;
            model.MoveSibling = sameFile;

            // The dialog's choices: the members checked.
            var infos = model.Members.OfType<ExtractInterfaceMemberInfo>().ToList();
            var chosen = new List<ExtractInterfaceMemberInfo>();
            if (arguments["members"] is JArray { Count: > 0 } names)
                foreach (var memberName in names.Select(item => item.ToString().Trim()))
                {
                    // 'Type.Member' or 'Member()' as agents write it.
                    var shortName = memberName.Split('(')[0].Split('.').Last().Trim();
                    var matching = infos.Where(info => info.DeclaredElement.ShortName == shortName).ToList();
                    if (matching.Count == 0)
                        return new { error = $"'{memberName}' is not among the members ReSharper can extract from '{type.GetClrName().FullName}': "
                                             + string.Join(", ", infos.Select(info => info.DeclaredElement.ShortName).Distinct()) + "." };
                    chosen.AddRange(matching.Except(chosen));
                }
            else
                chosen.AddRange(infos.Where(info => info.DeclaredElement is ITypeMember member && Equals(member.GetContainingType(), type)
                                                    && member.GetAccessRights() == AccessRights.PUBLIC));
            if (chosen.Count == 0)
                return new { error = $"'{type.GetClrName().FullName}' declares no public instance member; pass 'members'." };
            foreach (var node in model.Members)
                node.Included = node is ExtractInterfaceMemberInfo info && chosen.Contains(info);

            for (var pending = workflow.FirstPendingRefactoringPage; pending != null; pending = pending.Commit(NullProgressIndicator.Create()))
                if (!pending.Initialize(NullProgressIndicator.Create()))
                    return new { error = "Extract Interface stopped before the change." };
            if (!workflow.Validate())
                return new { error = $"ReSharper refuses to extract this interface from '{type.GetClrName().FullName}'." };

            var root = SolutionRoot.Of(_solution);
            var projectFile = type.GetDeclarations().Select(declaration => declaration.GetSourceFile()?.ToProjectFile())
                .FirstOrDefault(file => file?.ParentFolder != null);
            if (projectFile == null)
                return new { error = $"'{type.ShortName}' is not declared in a file of a project." };
            var newFile = Path.Combine(projectFile.Location.Directory.FullPath, model.ClassName + projectFile.Location.ExtensionWithDot);
            // ReSharper would add a file of that name the project does not list, or one it does, twice.
            if (!sameFile && (File.Exists(newFile) || Directory.Exists(newFile)
                              || projectFile.ParentFolder.GetSubItems().Any(item => string.Equals(item.Name, Path.GetFileName(newFile), System.StringComparison.OrdinalIgnoreCase))))
                return new { error = $"'{root.Relative(newFile)}' already exists; pass another interfaceName, or sameFile: true." };

            var text = new StringBuilder().Append("extract interface ").Append(model.NewNamespace is { Length: > 0 } ns ? ns + "." : "")
                .Append(model.ClassName).Append(" from ").Append(type.GetClrName().FullName).Append(Where(type)).AppendLine()
                .Append(sameFile ? "  in the same file" : "  to new file " + root.Relative(newFile)).AppendLine();
            foreach (var info in chosen)
                text.Append("  ").Append(info.DeclaredElement.ShortName).AppendLine(Where(info.DeclaredElement));
            using var transaction = _solution.CreateTransactionCookie(DefaultAction.Rollback, "ReSharperMcp.extract_interface", NullProgressIndicator.Create());
            if (!workflow.PreExecute(NullProgressIndicator.Create()))
                return text.Append("not extracted: ReSharper stopped before creating the file.").ToString();
            var conflicts = RefactoringConflicts.Lines(workflow.ConflictSearcher?.SearchConflicts(NullProgressIndicator.Create(), false), _solution);
            if (conflicts == null)
                return text.Append("not extracted: ReSharper could not check for conflicts.").ToString();
            if (conflicts.Count > 0)
            {
                text.AppendLine($"conflicts ({conflicts.Count}):");
                foreach (var conflict in conflicts)
                    text.Append("  ").AppendLine(conflict);
            }

            if (dryRun)
                return text.Append("dry run: nothing changed.").ToString();
            if (conflicts.Count > 0 && !force)
                return text.Append("not extracted: resolve the conflicts first, or pass force: true.").ToString();

            if (!PsiHelpers.ExecuteConditionally(_solution.GetPsiServices(), () => workflow.Execute(NullProgressIndicator.Create()), "ReSharperMcp.extract_interface"))
                return text.Append("not extracted: ReSharper did not complete the refactoring.").ToString();
            if (!workflow.PostExecute(NullProgressIndicator.Create()))
                return text.Append("not extracted: ReSharper stopped after the change, which was rolled back.").ToString();
            var committed = PsiHelpers.Committed(transaction.Commit(NullProgressIndicator.Create()));
            if (!committed.Successful)
                return text.Append($"not extracted: the change could not be committed. {committed.EnsureWritableMessage}").ToString();

            workflow.SuccessfulFinish(NullProgressIndicator.Create());
            return text.Append("extracted.").ToString();
        }

        private string Where(IDeclaredElement element)
        {
            var (file, line) = PsiHelpers.Declaration(element);
            return file != null ? $"  {SolutionRoot.Of(_solution).Relative(file)}:{line}" : "";
        }

        /// <summary>Extract Interface with a data provider, which makes the workflow skip the dialog's page.</summary>
        private sealed class ExtractInterface : ExtractInterfaceWorkflow
        {
            public ExtractInterface(ISolution solution) : base(solution, "ReSharperMcp.ExtractInterface") =>
                DataProvider = new MoveMembersDataProvider(null, null, null, null, true);
        }
    }
}
