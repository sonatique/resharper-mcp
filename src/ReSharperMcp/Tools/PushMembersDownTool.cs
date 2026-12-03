using System.Collections.Generic;
using System.Linq;
using System.Text;
using JetBrains.Application.Components;
using JetBrains.Application.Progress;
using JetBrains.DocumentManagers.Transactions;
using JetBrains.Lifetimes;
using JetBrains.ProjectModel;
using JetBrains.ReSharper.Psi;
using JetBrains.ReSharper.Refactorings.MoveMembers.Common;
using JetBrains.ReSharper.Refactorings.MoveMembers.ImplPushDown;
using JetBrains.Util;
using Newtonsoft.Json.Linq;

namespace ReSharperMcp.Tools
{
    /// <summary>
    /// ReSharper's Push Members Down, run through its workflow without the dialog: a data provider makes the workflow
    /// skip its page, the model gets the page's choices, and a solution transaction makes a dry run, or a refusal on
    /// conflicts, leave no trace.
    /// </summary>
    public class PushMembersDownTool : IMcpSelfTransactingWriteTool, IMcpEditTool
    {
        private readonly ISolution _solution;
        private readonly IComponentContainer _components;

        public PushMembersDownTool(ISolution solution, IComponentContainer components)
        {
            _solution = solution;
            _components = components;
        }

        public string Name => "push_members_down";

        public string Description =>
            "Push members down to the types that inherit their type, through ReSharper's Push Members Down: each inheritor "
            + "declared in source gets a copy of the declarations, and the type loses them. 'targetTypes' limits the "
            + "inheritors; by default all direct ones. From an interface, only interfaces inheriting it are targets. With "
            + "'makeAbstract', the type keeps abstract declarations and the copies override them. Conflicts, such as a "
            + "usage through the type that loses the member, are reported as 'severity: description  path:line', and "
            + "nothing changes unless 'force' is true. Set 'dryRun' to see the conflicts without changing code. Provide "
            + "symbolName or filePath+line+column, or 'symbols' for several members of one type. Check with inspect_code, "
            + "minSeverity 'error', wait 60.";

        public object InputSchema => new
        {
            type = "object",
            properties = new
            {
                symbolName = new { type = "string", description = "Member to push down (e.g. 'MyClass.Helper'). Alternative to filePath+line+column." },
                kind = new { type = "string", description = "Filter for symbolName: 'method', 'property', 'field' or 'event'." },
                filePath = new { type = "string", description = "Path to the file containing the member" },
                line = new { type = "integer", description = "1-based line number" },
                column = new { type = "integer", description = "1-based column number" },
                symbols = new
                {
                    type = "array",
                    description = "Several members of one type, pushed down together: names, or objects with symbolName, kind, filePath, line, column, makeAbstract.",
                    items = new { type = new[] { "string", "object" } }
                },
                targetTypes = new
                {
                    type = "array",
                    description = "Direct inheritors to push the members to (e.g. ['Circle', 'My.Namespace.Square']). Default: all of them.",
                    items = new { type = "string" }
                },
                makeAbstract = new { type = "boolean", description = "Keep abstract declarations in the type, which the copies override. Default: false." },
                dryRun = new { type = "boolean", description = "Report conflicts without changing any code. Default: false." },
                force = new { type = "boolean", description = "Push down even when ReSharper reports conflicts. Default: false." }
            }
        };

        public object Execute(JObject arguments)
        {
            var dryRun = arguments["dryRun"]?.Value<bool>() ?? false;
            var force = arguments["force"]?.Value<bool>() ?? false;

            var requests = arguments["symbols"] is JArray { Count: > 0 } symbols
                ? symbols.Select(item => item as JObject ?? new JObject { ["symbolName"] = item }).ToList()
                : new List<JObject> { arguments };
            var members = new List<ITypeMember>();
            var abstractMembers = new HashSet<ITypeMember>();
            foreach (var request in requests)
            {
                var (element, error) = PsiHelpers.ResolveFromArgs(
                    _solution,
                    request["symbolName"]?.ToString(),
                    (request["kind"] ?? arguments["kind"])?.ToString(),
                    request["filePath"]?.ToString(),
                    request["line"]?.Value<int>() ?? 0,
                    request["column"]?.Value<int>() ?? 0);
                if (error != null) return error;
                if (element is not ITypeMember member || element is ITypeElement)
                    return new { error = $"'{element.ShortName}' is not a member of a type; Push Members Down moves methods, properties, fields and events." };
                if (element.GetSourceFiles().IsEmpty)
                    return new { error = $"'{element.ShortName}' is compiled into a referenced assembly; only members declared in source can be pushed down." };
                if (!members.Contains(member))
                    members.Add(member);
                if ((request["makeAbstract"] ?? arguments["makeAbstract"])?.Value<bool>() == true)
                    abstractMembers.Add(member);
            }

            var source = members[0].GetContainingType();
            if (members.FirstOrDefault(member => !Equals(member.GetContainingType(), source)) is { } other)
                return new { error = $"'{members[0].ShortName}' and '{other.ShortName}' are declared in different types; push down the members of one type at a time." };

            var targets = new List<ITypeElement>();
            var targetNames = arguments["targetTypes"] is JArray names ? names.Select(name => name.ToString().Trim()).ToList()
                : arguments["targetTypes"]?.ToString().Trim() is { Length: > 0 } name ? new List<string> { name } : new List<string>();
            foreach (var targetName in targetNames)
            {
                var (resolved, targetError) = PsiHelpers.ResolveFromArgs(_solution, targetName, "type", null, 0, 0);
                if (targetError != null) return targetError;
                if (resolved is not ITypeElement target)
                    return new { error = $"'{targetName}' is not a type." };
                targets.Add(target);
            }

            using var context = CompilationContexts.For(members[0]);
            using var lifetime = new LifetimeDefinition();
            var dataContext = HeadlessContext.Create(_solution, _components, members[0], lifetime.Lifetime);
            var workflow = new PushDown(_solution) { WorkflowExecuterLifetime = lifetime.Lifetime };
            if (source == null || !workflow.IsAvailable(dataContext))
                return new { error = $"ReSharper cannot push down members of '{source?.GetClrName().FullName}': it needs a class or interface declared in source that is not sealed." };
            workflow.Setup(source, members);

            var model = workflow.DataModel;
            var inheritors = model.InheritorsItems.Select(item => item.TypeElement).Distinct().ToList();
            if (inheritors.Count == 0)
                return new { error = $"'{source.GetClrName().FullName}' has no direct inheritor declared in source to push members down to"
                                     + (source is IInterface ? "; from an interface, only interfaces inheriting it are targets." : ".") };
            if (targets.FirstOrDefault(target => !inheritors.Contains(target)) is { } notInheritor)
                return new { error = $"'{notInheritor.GetClrName().FullName}' is not a direct inheritor of '{source.GetClrName().FullName}' that members can be pushed down to. Inheritors: "
                                     + string.Join(", ", inheritors.Select(type => type.GetClrName().FullName)) + "." };
            foreach (var item in model.InheritorsItems)
                item.Included = targets.Count == 0 || targets.Contains(item.TypeElement);

            // The dialog's choices: the members checked, and each one's "make abstract" box.
            var infos = model.Members.OfType<PushDownMemberInfo>().ToList();
            if (members.FirstOrDefault(member => infos.All(info => !Equals(info.DeclaredElement, member))) is { } fixedMember)
                return new { error = $"'{fixedMember.ShortName}' is not among the members ReSharper can push down from '{source.GetClrName().FullName}'." };
            foreach (var node in model.Members)
                node.Included = node is PushDownMemberInfo && node.DeclaredElement is ITypeMember member && members.Contains(member);
            foreach (var info in infos.Where(info => info.Included))
            {
                var member = (ITypeMember)info.DeclaredElement;
                var overridable = member as IOverridableMember;
                // As the dialog offers the box: instance members of a class that can be overridden, not private explicit implementations.
                var canBeAbstract = overridable is { IsStatic: false } && overridable.GetContainingType() is not IInterface
                                    && !(overridable.IsExplicitImplementation && overridable.GetAccessRights() == AccessRights.PRIVATE);
                if (abstractMembers.Contains(member) && !canBeAbstract)
                    return new { error = $"'{member.ShortName}' cannot be made abstract: only instance methods, properties, indexers and events of a class can." };
                info.MakeAbstract = overridable?.IsAbstract == true || (abstractMembers.Contains(member) && canBeAbstract);
                info.UpdateType();
            }

            for (var pending = workflow.FirstPendingRefactoringPage; pending != null; pending = pending.Commit(NullProgressIndicator.Create()))
                if (!pending.Initialize(NullProgressIndicator.Create()))
                    return new { error = "Push Members Down stopped before the change." };
            if (!workflow.Validate())
                return new { error = $"ReSharper refuses to push these members down from '{source.GetClrName().FullName}'." };

            var text = new StringBuilder().Append("push down from ").Append(source.GetClrName().FullName).Append(Where(source)).AppendLine();
            foreach (var target in model.SelectedInheritorsItems.Select(item => item.TypeElement).Distinct())
                text.Append("  to ").Append(target.GetClrName().FullName).AppendLine(Where(target));
            foreach (var info in infos.Where(info => info.Included))
                text.Append("  ").Append(source.GetClrName().FullName).Append('.').Append(info.DeclaredElement.ShortName)
                    .Append(Where(info.DeclaredElement)).AppendLine(info.MakeSourceAbstract ? "  (abstract in the source)" : "");
            using var transaction = _solution.CreateTransactionCookie(DefaultAction.Rollback, "ReSharperMcp.push_members_down", NullProgressIndicator.Create());
            var conflicts = RefactoringConflicts.Lines(workflow.ConflictSearcher?.SearchConflicts(NullProgressIndicator.Create(), false), _solution);
            if (conflicts == null)
                return text.Append("not pushed down: ReSharper could not check for conflicts.").ToString();
            if (conflicts.Count > 0)
            {
                text.AppendLine($"conflicts ({conflicts.Count}):");
                foreach (var conflict in conflicts)
                    text.Append("  ").AppendLine(conflict);
            }

            if (dryRun)
                return text.Append("dry run: nothing changed.").ToString();
            if (conflicts.Count > 0 && !force)
                return text.Append("not pushed down: resolve the conflicts first, or pass force: true.").ToString();

            if (!PsiHelpers.ExecuteConditionally(_solution.GetPsiServices(), () => workflow.Execute(NullProgressIndicator.Create()), "ReSharperMcp.push_members_down"))
                return text.Append("not pushed down: ReSharper did not complete the refactoring.").ToString();
            if (!workflow.PostExecute(NullProgressIndicator.Create()))
                return text.Append("not pushed down: ReSharper stopped after the change, which was rolled back.").ToString();
            var committed = PsiHelpers.Committed(transaction.Commit(NullProgressIndicator.Create()));
            if (!committed.Successful)
                return text.Append($"not pushed down: the change could not be committed. {committed.EnsureWritableMessage}").ToString();

            workflow.SuccessfulFinish(NullProgressIndicator.Create());
            return text.Append("pushed down.").ToString();
        }

        private string Where(IDeclaredElement element)
        {
            var (file, line) = PsiHelpers.Declaration(element);
            return file != null ? $"  {SolutionRoot.Of(_solution).Relative(file)}:{line}" : "";
        }

        /// <summary>Push Members Down with a data provider, which makes the workflow skip the dialog's page.</summary>
        private sealed class PushDown : PushDownWorkflow
        {
            public PushDown(ISolution solution) : base(solution, "ReSharperMcp.PushDown") =>
                DataProvider = new MoveMembersDataProvider(null, null, null, null, true);

            /// <summary>
            /// What <c>Initialize</c> does, without its message boxes for a type with no members or no inheritors to push to.
            /// </summary>
            public void Setup(ITypeElement source, ICollection<ITypeMember> members)
            {
                DataModel = new PushDownDataModel(source);
                DataModel.InitializeMembers(members.Contains);
            }
        }
    }
}
