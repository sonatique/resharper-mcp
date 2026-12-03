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
using JetBrains.ReSharper.Refactorings.MoveMembers.ImplExtractSuperclass;
using JetBrains.Util;
using Newtonsoft.Json.Linq;

namespace ReSharperMcp.Tools
{
    /// <summary>
    /// ReSharper's Extract Superclass, run through its workflow without the dialog: a data provider makes the workflow
    /// skip its page, the model gets the page's choices, and a solution transaction makes a dry run, or a refusal on
    /// conflicts, leave no trace, the new file included.
    /// </summary>
    public class ExtractSuperclassTool : IMcpSelfTransactingWriteTool, IMcpEditTool
    {
        private readonly ISolution _solution;
        private readonly IComponentContainer _components;

        public ExtractSuperclassTool(ISolution solution, IComponentContainer components)
        {
            _solution = solution;
            _components = components;
        }

        public string Name => "extract_superclass";

        public string Description =>
            "Extract a base class from a class through ReSharper's Extract Superclass: a new class between the class and its "
            + "base type gets the 'members' chosen (none by default), and the class inherits it. Members in "
            + "'abstractMembers' stay in the class and the new class gets abstract declarations of them. It goes to a new "
            + "file named after it next to the class's, or with 'sameFile' into the class's file. 'className' defaults to "
            + "ReSharper's (the class's name and 'Base'). Conflicts, such as a moved member that uses one left behind, are "
            + "reported as 'severity: description  path:line', and nothing changes unless 'force' is true. Set 'dryRun' to "
            + "see the conflicts without changing code. Provide symbolName or filePath+line+column of the class. Check with "
            + "inspect_code, minSeverity 'error', wait 60.";

        public object InputSchema => new
        {
            type = "object",
            properties = new
            {
                symbolName = new { type = "string", description = "Class to extract the superclass from (e.g. 'MyClass'). Alternative to filePath+line+column." },
                filePath = new { type = "string", description = "Path to the file containing the class" },
                line = new { type = "integer", description = "1-based line number" },
                column = new { type = "integer", description = "1-based column number" },
                members = new
                {
                    type = "array",
                    description = "Names of the members that move to the new class; overloads go together. Default: none.",
                    items = new { type = "string" }
                },
                abstractMembers = new
                {
                    type = "array",
                    description = "Names of instance methods, properties and events that stay in the class, which overrides abstract declarations of them in the new class.",
                    items = new { type = "string" }
                },
                className = new { type = "string", description = "Name of the new class. Default: the class's name and 'Base'." },
                sameFile = new { type = "boolean", description = "Declare the new class in the class's file instead of a new file. Default: false." },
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
            if (element is not IClass type)
                return new { error = $"'{element.ShortName}' is not a class; Extract Superclass works on a class." };
            if (element.GetSourceFiles().IsEmpty)
                return new { error = $"'{element.ShortName}' is compiled into a referenced assembly; only classes declared in source can get a superclass extracted." };

            var name = arguments["className"]?.ToString().Trim();
            if (!string.IsNullOrEmpty(name) && (name.Contains('.') || !NamingUtil.IsValidQualifiedName(name, element.PresentationLanguage, CLRDeclaredElementType.CLASS)))
                return new { error = $"'{name}' is not a valid class name." };

            using var context = CompilationContexts.For(type);
            using var lifetime = new LifetimeDefinition();
            var dataContext = HeadlessContext.Create(_solution, _components, type, lifetime.Lifetime);
            var workflow = new ExtractSuperclass(_solution) { WorkflowExecuterLifetime = lifetime.Lifetime };
            if (!workflow.IsAvailable(dataContext) || !workflow.Initialize(dataContext))
                return new { error = $"ReSharper cannot extract a superclass from '{type.GetClrName().FullName}': it needs a class declared in source that is not static." };

            var model = workflow.DataModel;
            if (!string.IsNullOrEmpty(name))
                model.ClassName = name;
            model.MoveSibling = sameFile;

            // The dialog's choices: the members checked, and each one's "make abstract" box.
            var infos = model.Members.OfType<ExtractSuperclassMemberInfo>().ToList();
            var chosen = new List<ExtractSuperclassMemberInfo>();
            var abstracts = new List<ExtractSuperclassMemberInfo>();
            foreach (var (key, into) in new[] { ("members", chosen), ("abstractMembers", abstracts) })
                foreach (var memberName in arguments[key] is JArray names ? names.Select(item => item.ToString().Trim()) : Enumerable.Empty<string>())
                {
                    // 'Type.Member' or 'Member()' as agents write it.
                    var shortName = memberName.Split('(')[0].Split('.').Last().Trim();
                    var matching = infos.Where(info => info.DeclaredElement.ShortName == shortName).ToList();
                    if (matching.Count == 0)
                        return new { error = $"'{memberName}' is not among the members ReSharper can move from '{type.GetClrName().FullName}': "
                                             + string.Join(", ", infos.Select(info => info.DeclaredElement.ShortName).Distinct()) + "." };
                    into.AddRange(matching.Except(into));
                }

            foreach (var node in model.Members)
                node.Included = node is ExtractSuperclassMemberInfo info && (chosen.Contains(info) || abstracts.Contains(info));
            foreach (var info in infos.Where(info => info.Included))
            {
                var overridable = info.DeclaredElement as IOverridableMember;
                // As the dialog offers the box: instance members that can be overridden, not private explicit implementations.
                var canBeAbstract = overridable is { IsStatic: false }
                                    && !(overridable.IsExplicitImplementation && overridable.GetAccessRights() == AccessRights.PRIVATE);
                if (abstracts.Contains(info) && !canBeAbstract)
                    return new { error = $"'{info.DeclaredElement.ShortName}' cannot be made abstract: only instance methods, properties, indexers and events can." };
                info.MakeAbstract = overridable?.IsAbstract == true || abstracts.Contains(info);
                info.UpdateType();
            }

            for (var pending = workflow.FirstPendingRefactoringPage; pending != null; pending = pending.Commit(NullProgressIndicator.Create()))
                if (!pending.Initialize(NullProgressIndicator.Create()))
                    return new { error = "Extract Superclass stopped before the change." };
            if (!workflow.Validate())
                return new { error = $"ReSharper refuses to extract this superclass from '{type.GetClrName().FullName}'." };

            var root = SolutionRoot.Of(_solution);
            var projectFile = type.GetDeclarations().Select(declaration => declaration.GetSourceFile()?.ToProjectFile())
                .FirstOrDefault(file => file?.ParentFolder != null);
            if (projectFile == null)
                return new { error = $"'{type.ShortName}' is not declared in a file of a project." };
            var newFile = model.DirectoryPath.Combine(model.ClassName + projectFile.Location.ExtensionWithDot).FullPath;
            // ReSharper would add a file of that name the project does not list, or one it does, twice.
            if (!sameFile && (File.Exists(newFile) || Directory.Exists(newFile)
                              || _solution.FindProjectItemsByLocation(VirtualFileSystemPath.Parse(newFile, InteractionContext.SolutionContext)).Any()))
                return new { error = $"'{root.Relative(newFile)}' already exists; pass another className, or sameFile: true." };

            var text = new StringBuilder().Append("extract superclass ").Append(model.NewNamespace is { Length: > 0 } ns ? ns + "." : "")
                .Append(model.ClassName).Append(" from ").Append(type.GetClrName().FullName).Append(Where(type)).AppendLine()
                .Append(sameFile ? "  in the same file" : "  to new file " + root.Relative(newFile)).AppendLine();
            foreach (var info in infos.Where(info => info.Included))
                text.Append("  ").Append(info.DeclaredElement.ShortName).Append(Where(info.DeclaredElement))
                    .AppendLine(info.MakeAbstract ? "  (abstract in the new class)" : "");
            using var transaction = _solution.CreateTransactionCookie(DefaultAction.Rollback, "ReSharperMcp.extract_superclass", NullProgressIndicator.Create());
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

            if (!PsiHelpers.ExecuteConditionally(_solution.GetPsiServices(), () => workflow.Execute(NullProgressIndicator.Create()), "ReSharperMcp.extract_superclass"))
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

        /// <summary>Extract Superclass with a data provider, which makes the workflow skip the dialog's page.</summary>
        private sealed class ExtractSuperclass : ExtractSuperclassWorkflow
        {
            public ExtractSuperclass(ISolution solution) : base(solution, "ReSharperMcp.ExtractSuperclass") =>
                DataProvider = new MoveMembersDataProvider(null, null, null, null, true);
        }
    }
}
