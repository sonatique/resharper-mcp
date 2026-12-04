using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using JetBrains.Application.Components;
using JetBrains.Application.Progress;
using JetBrains.DocumentManagers.Transactions;
using JetBrains.Lifetimes;
using JetBrains.ProjectModel;
using JetBrains.ReSharper.Feature.Services.Refactorings.Conflicts;
using JetBrains.ReSharper.Psi;
using JetBrains.ReSharper.Psi.Naming.Impl;
using JetBrains.ReSharper.Psi.Naming.Settings;
using JetBrains.ReSharper.Psi.Resolve;
using JetBrains.ReSharper.Psi.Tree;
using JetBrains.ReSharper.Refactorings.ExtractClass;
using JetBrains.Util;
using Newtonsoft.Json.Linq;

namespace ReSharperMcp.Tools
{
    /// <summary>
    /// ReSharper's Extract Class, run through its workflow without the dialog: the page's choices go in an
    /// <see cref="ExtractClassDataProvider"/>, which makes the workflow skip the page, and a solution transaction makes a
    /// dry run, or a refusal on conflicts, leave no trace, the new file included.
    /// </summary>
    public class ExtractClassTool : IMcpSelfTransactingWriteTool, IMcpEditTool
    {
        private readonly ISolution _solution;
        private readonly IComponentContainer _components;

        public ExtractClassTool(ISolution solution, IComponentContainer components)
        {
            _solution = solution;
            _components = components;
        }

        public string Name => "extract_class";

        public string Description =>
            "Move members of a class or struct into a new class through ReSharper's Extract Class: the type gets a field "
            + "holding an instance of the new class, and the members' usages go through it. Members in 'delegateMembers' "
            + "move too, and the type keeps a member of the same name delegating to the moved one. The new class goes to a "
            + "new file named after it next to the type's, or with 'sameFile' into the type's file. 'className' and "
            + "'fieldName' default to ReSharper's. Conflicts, such as a moved member that uses one left behind, are "
            + "reported as 'severity: description  path:line', and nothing changes while there are any. Set 'dryRun' to "
            + "see the conflicts without changing code. Provide symbolName or filePath+line+column of the type. Check with "
            + "inspect_code, minSeverity 'error', wait 60.";

        public object InputSchema => new
        {
            type = "object",
            properties = new
            {
                symbolName = new { type = "string", description = "Class or struct to extract from (e.g. 'Order'). Alternative to filePath+line+column." },
                filePath = new { type = "string", description = "Path to the file containing the type" },
                line = new { type = "integer", description = "1-based line number" },
                column = new { type = "integer", description = "1-based column number" },
                members = new
                {
                    type = "array",
                    description = "Names of the members that move to the new class; overloads go together.",
                    items = new { type = "string" }
                },
                delegateMembers = new
                {
                    type = "array",
                    description = "Names of members that move and stay in the type, delegating to the moved ones.",
                    items = new { type = "string" }
                },
                className = new { type = "string", description = "Name of the new class. Default: ReSharper's." },
                fieldName = new { type = "string", description = "Name of the field holding the new class's instance. Default: ReSharper's." },
                sameFile = new { type = "boolean", description = "Declare the new class in the type's file instead of a new file. Default: false." },
                dryRun = new { type = "boolean", description = "Report conflicts without changing any code. Default: false." }
            },
            required = new[] { "members" }
        };

        public object Execute(JObject arguments)
        {
            var dryRun = arguments["dryRun"]?.Value<bool>() ?? false;
            var sameFile = arguments["sameFile"]?.Value<bool>() ?? false;
            var (element, error) = PsiHelpers.ResolveFromArgs(
                _solution,
                arguments["symbolName"]?.ToString(),
                "type",
                arguments["filePath"]?.ToString(),
                arguments["line"]?.Value<int>() ?? 0,
                arguments["column"]?.Value<int>() ?? 0);
            if (error != null) return error;
            if (element is not (IClass or IStruct) || element is not ITypeElement type)
                return new { error = $"'{element.ShortName}' is not a class or struct; Extract Class works on one." };
            if (element.GetSourceFiles().IsEmpty)
                return new { error = $"'{element.ShortName}' is compiled into a referenced assembly; only types declared in source can have a class extracted." };

            var className = arguments["className"]?.ToString().Trim();
            if (!string.IsNullOrEmpty(className) && (className.Contains('.') || !NamingUtil.IsValidQualifiedName(className, element.PresentationLanguage, CLRDeclaredElementType.CLASS)))
                return new { error = $"'{className}' is not a valid class name." };
            var fieldName = arguments["fieldName"]?.ToString().Trim();
            if (!string.IsNullOrEmpty(fieldName) && (fieldName.Contains('.') || !NamingUtil.IsValidQualifiedName(fieldName, element.PresentationLanguage, CLRDeclaredElementType.FIELD)))
                return new { error = $"'{fieldName}' is not a valid field name." };

            using var context = CompilationContexts.For(type);
            using var lifetime = new LifetimeDefinition();
            var dataContext = HeadlessContext.Create(_solution, _components, type, lifetime.Lifetime);
            var workflow = new Workflow(_solution) { WorkflowExecuterLifetime = lifetime.Lifetime };
            if (!workflow.IsAvailable(dataContext) || !workflow.Initialize(dataContext))
                return new { error = $"ReSharper cannot extract a class from '{type.GetClrName().FullName}': it needs a class or struct declared in source." };

            // The page's choices, as indexes into the members it lists.
            var model = workflow.Model;
            var all = model.AllMembers;
            var picked = new Dictionary<string, List<int>>();
            foreach (var key in new[] { "members", "delegateMembers" })
            {
                picked[key] = new List<int>();
                foreach (var memberName in arguments[key] is JArray names ? names.Select(item => item.ToString().Trim()) : Enumerable.Empty<string>())
                {
                    // 'Type.Member' or 'Member()' as agents write it.
                    var shortName = memberName.Split('(')[0].Split('.').Last().Trim();
                    var matching = Enumerable.Range(0, all.Count).Where(i => all[i].DeclaredElement?.ShortName == shortName).ToList();
                    if (matching.Count == 0)
                        return new { error = $"'{memberName}' is not among the members ReSharper can extract from '{type.GetClrName().FullName}': "
                                             + string.Join(", ", all.Select(node => node.DeclaredElement?.ShortName).Where(n => n != null).Distinct()) + "." };
                    picked[key].AddRange(matching.Except(picked[key]));
                }
            }
            var selected = picked["members"].Union(picked["delegateMembers"]).ToList();
            if (selected.Count == 0)
                return new { error = "Pass the members to extract in 'members'." };

            if (string.IsNullOrEmpty(className))
                className = model.TargetClassName;
            // The page derives the field's name from the class's as it is typed; the model starts without one.
            if (string.IsNullOrEmpty(fieldName))
                fieldName = model.GetDerivedName(className, NamedElementKinds.PrivateInstanceFields);
            workflow.SetData(new ExtractClassDataProvider(
                sameFile,
                className,
                fieldName,
                selected.Select(i => i.ToString()).ToArray(),
                false,
                null,
                picked["delegateMembers"].Select(i => i.ToString()).ToArray()));
            // With a data provider this applies it instead of returning the page. Validate is not called: it returns true
            // only when the type has no valid declaration.
            if (workflow.FirstPendingRefactoringPage != null)
                return new { error = $"ReSharper refuses to extract this class from '{type.GetClrName().FullName}'." };
            // The page's checkboxes: the type holds the new class in a field, and the new class gets the type when a moved
            // member uses one that stays. The model counts those usages only as the page checks members.
            model.UseTargetInSource = true;
            var moved = new HashSet<IDeclaredElement>(selected.Select(i => all[i].DeclaredElement));
            model.UseSourceInTarget = moved.Any(member => UsesStaying(member, type, moved));

            var root = SolutionRoot.Of(_solution);
            var projectFile = type.GetDeclarations().Select(declaration => declaration.GetSourceFile()?.ToProjectFile())
                .FirstOrDefault(file => file?.ParentFolder != null);
            if (projectFile == null)
                return new { error = $"'{type.ShortName}' is not declared in a file of a project." };
            var newFile = model.DirectoryPath.Combine(model.TargetClassName + projectFile.Location.ExtensionWithDot).FullPath;
            // ReSharper would add a file of that name the project does not list, or one it does, twice.
            if (!sameFile && (File.Exists(newFile) || Directory.Exists(newFile)
                              || _solution.FindProjectItemsByLocation(VirtualFileSystemPath.Parse(newFile, InteractionContext.SolutionContext)).Any()))
                return new { error = $"'{root.Relative(newFile)}' already exists; pass another className, or sameFile: true." };

            var text = new StringBuilder().Append("extract class ").Append(model.TargetClassName).Append(" from ")
                .Append(type.GetClrName().FullName).Append(Where(type)).AppendLine()
                .Append(sameFile ? "  in the same file" : "  to new file " + root.Relative(newFile)).AppendLine()
                .Append("  held in field ").AppendLine(model.TargetFieldName);
            foreach (var i in selected)
                text.Append("  ").Append(all[i].DeclaredElement.ShortName).Append(Where(all[i].DeclaredElement))
                    .AppendLine(picked["delegateMembers"].Contains(i) ? "  (delegating member stays)" : "");
            using var transaction = _solution.CreateTransactionCookie(DefaultAction.Rollback, "ReSharperMcp.extract_class", NullProgressIndicator.Create());
            // PreExecute creates the new file, which cannot happen in a PSI transaction. The search then runs the change
            // once, and keeps it when nothing conflicts.
            if (!workflow.PreExecute(NullProgressIndicator.Create()))
                return text.Append("not extracted: ReSharper stopped before creating the file.").ToString();
            ConflictSearchResult search = null;
            var kept = PsiHelpers.ExecuteConditionally(_solution.GetPsiServices(), () =>
            {
                search = workflow.ConflictSearcher?.SearchConflicts(NullProgressIndicator.Create(), !dryRun);
                return search?.PerformedRefactoring == true;
            }, "ReSharperMcp.extract_class");
            var conflicts = RefactoringConflicts.Lines(search, _solution);
            if (conflicts == null)
                return text.Append("not extracted: ReSharper did not complete the refactoring.").ToString();
            if (conflicts.Count > 0)
            {
                text.AppendLine($"conflicts ({conflicts.Count}):");
                foreach (var conflict in conflicts)
                    text.Append("  ").AppendLine(conflict);
            }

            if (dryRun)
                return text.Append("dry run: nothing changed.").ToString();
            if (!kept)
                return text.Append(conflicts.Count > 0 ? "not extracted: resolve the conflicts first."
                    : "not extracted: ReSharper did not complete the refactoring.").ToString();
            var committed = PsiHelpers.Committed(transaction.Commit(NullProgressIndicator.Create()));
            if (!committed.Successful)
                return text.Append($"not extracted: the change could not be committed. {committed.EnsureWritableMessage}").ToString();

            workflow.SuccessfulFinish(NullProgressIndicator.Create());
            return text.Append("extracted.").ToString();
        }

        private static bool UsesStaying(IDeclaredElement member, ITypeElement type, HashSet<IDeclaredElement> moved)
        {
            foreach (var declaration in member.GetDeclarations())
                foreach (var node in declaration.Descendants())
                    foreach (var reference in node.GetReferences<IReference>())
                        if (reference.Resolve().DeclaredElement is ITypeMember { IsStatic: false } used && !moved.Contains(used)
                            && Equals(used.GetContainingType(), type))
                            return true;
            return false;
        }

        /// <summary>Extract Class whose PreExecute, which creates the new file, runs once: the conflict searcher calls it again.</summary>
        private sealed class Workflow : ExtractClassWorkflow
        {
            private bool _prepared;

            public Workflow(ISolution solution) : base(solution, "ReSharperMcp.ExtractClass") { }

            public override bool PreExecute(IProgressIndicator progressIndicator)
            {
                if (_prepared) return true;
                _prepared = true;
                return base.PreExecute(progressIndicator);
            }
        }

        private string Where(IDeclaredElement element)
        {
            var (file, line) = PsiHelpers.Declaration(element);
            return file != null ? $"  {SolutionRoot.Of(_solution).Relative(file)}:{line}" : "";
        }
    }
}
