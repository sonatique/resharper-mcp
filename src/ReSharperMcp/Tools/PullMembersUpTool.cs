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
using JetBrains.ReSharper.Refactorings.MoveMembers.ImplPullUp;
using JetBrains.Util;
using Newtonsoft.Json.Linq;

namespace ReSharperMcp.Tools
{
    /// <summary>
    /// ReSharper's Pull Members Up, run through its workflow without the dialog: a data provider makes the workflow skip
    /// its page, the model gets the page's choices, and a solution transaction makes a dry run, or a refusal on
    /// conflicts, leave no trace.
    /// </summary>
    public class PullMembersUpTool : IMcpSelfTransactingWriteTool, IMcpEditTool
    {
        private readonly ISolution _solution;
        private readonly IComponentContainer _components;

        public PullMembersUpTool(ISolution solution, IComponentContainer components)
        {
            _solution = solution;
            _components = components;
        }

        public string Name => "pull_members_up";

        public string Description =>
            "Pull members up to a base class or interface through ReSharper's Pull Members Up: their declarations move to "
            + "'targetType', a base type of their type declared in source. To an interface, or with 'makeAbstract', the "
            + "target gets abstract declarations and the members stay as their implementations. Conflicts, such as a "
            + "moved member that uses one left behind, are reported as 'severity: description  path:line', and nothing "
            + "changes unless 'force' is true. Set 'dryRun' to see the conflicts without changing code. Provide symbolName "
            + "or filePath+line+column, or 'symbols' for several members of one type. Check with inspect_code, "
            + "minSeverity 'error', wait 60.";

        public object InputSchema => new
        {
            type = "object",
            properties = new
            {
                symbolName = new { type = "string", description = "Member to pull up (e.g. 'MyClass.Helper'). Alternative to filePath+line+column." },
                kind = new { type = "string", description = "Filter for symbolName: 'method', 'property', 'field' or 'event'." },
                filePath = new { type = "string", description = "Path to the file containing the member" },
                line = new { type = "integer", description = "1-based line number" },
                column = new { type = "integer", description = "1-based column number" },
                symbols = new
                {
                    type = "array",
                    description = "Several members of one type, pulled up together: names, or objects with symbolName, kind, filePath, line, column, makeAbstract.",
                    items = new { type = new[] { "string", "object" } }
                },
                targetType = new { type = "string", description = "Base class or interface to pull the members up to (e.g. 'BaseShape', 'My.Namespace.IShape')." },
                makeAbstract = new { type = "boolean", description = "To a class: declare the members abstract there and keep their bodies as overrides. Default: false." },
                dryRun = new { type = "boolean", description = "Report conflicts without changing any code. Default: false." },
                force = new { type = "boolean", description = "Pull up even when ReSharper reports conflicts. Default: false." }
            },
            required = new[] { "targetType" }
        };

        public object Execute(JObject arguments)
        {
            var targetName = arguments["targetType"]?.ToString().Trim() ?? "";
            var dryRun = arguments["dryRun"]?.Value<bool>() ?? false;
            var force = arguments["force"]?.Value<bool>() ?? false;
            if (targetName.Length == 0)
                return new { error = "Pass 'targetType': the base class or interface to pull the members up to." };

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
                    return new { error = $"'{element.ShortName}' is not a member of a type; Pull Members Up moves methods, properties, fields and events." };
                if (element.GetSourceFiles().IsEmpty)
                    return new { error = $"'{element.ShortName}' is compiled into a referenced assembly; only members declared in source can be pulled up." };
                if (!members.Contains(member))
                    members.Add(member);
                if ((request["makeAbstract"] ?? arguments["makeAbstract"])?.Value<bool>() == true)
                    abstractMembers.Add(member);
            }

            var source = members[0].GetContainingType();
            if (members.FirstOrDefault(member => !Equals(member.GetContainingType(), source)) is { } other)
                return new { error = $"'{members[0].ShortName}' and '{other.ShortName}' are declared in different types; pull up the members of one type at a time." };

            var (resolved, targetError) = PsiHelpers.ResolveFromArgs(_solution, targetName, "type", null, 0, 0);
            if (targetError != null) return targetError;
            if (resolved is not ITypeElement target)
                return new { error = $"'{targetName}' is not a type." };

            using var context = CompilationContexts.For(members[0]);
            using var lifetime = new LifetimeDefinition();
            var dataContext = HeadlessContext.Create(_solution, _components, members[0], lifetime.Lifetime);
            var workflow = new PullUp(_solution) { WorkflowExecuterLifetime = lifetime.Lifetime };
            if (!workflow.IsAvailable(dataContext) || !workflow.Initialize(dataContext))
                return new { error = $"ReSharper cannot pull up members of '{source?.GetClrName().FullName}': it needs a class, struct or interface with a base type declared in source." };

            var model = workflow.DataModel;
            var chain = model.BaseElements.FirstOrDefault(item => Equals(item.TypeElement, target));
            if (chain == null)
                return new { error = $"'{target.GetClrName().FullName}' is not a base type of '{source.GetClrName().FullName}' that members can be pulled up to. Base types: "
                                     + string.Join(", ", model.BaseElements.Select(item => item.TypeElement?.GetClrName().FullName)) + "." };
            model.BaseType = chain;
            model.SetTargetElementInfo(chain);
            var toInterface = model.TargetElementType == TargetElementTypes.Interface;

            // The dialog's choices: the members checked, and each one's "make abstract" box.
            var infos = model.Members.OfType<PullUpMemberInfo>().ToList();
            if (members.FirstOrDefault(member => infos.All(info => !Equals(info.DeclaredElement, member))) is { } fixedMember)
                return new { error = $"'{fixedMember.ShortName}' is not among the members ReSharper can pull up from '{source.GetClrName().FullName}'." };
            foreach (var node in model.Members)
                node.Included = node is PullUpMemberInfo && node.DeclaredElement is ITypeMember member && members.Contains(member);
            foreach (var info in infos.Where(info => info.Included))
            {
                var member = (ITypeMember)info.DeclaredElement;
                var overridable = member as IOverridableMember;
                // As the dialog offers the box: instance members that can be overridden, not private explicit implementations.
                var canBeAbstract = overridable is { IsStatic: false } && overridable.GetContainingType() is not IInterface
                                    && !(overridable.IsExplicitImplementation && overridable.GetAccessRights() == AccessRights.PRIVATE);
                if (abstractMembers.Contains(member) && !canBeAbstract && !toInterface)
                    return new { error = $"'{member.ShortName}' cannot be made abstract: only instance methods, properties, indexers and events can." };
                info.MakeAbstract = toInterface || overridable?.IsAbstract == true || (abstractMembers.Contains(member) && canBeAbstract);
                info.UpdateType();
            }

            for (var pending = workflow.FirstPendingRefactoringPage; pending != null; pending = pending.Commit(NullProgressIndicator.Create()))
                if (!pending.Initialize(NullProgressIndicator.Create()))
                    return new { error = "Pull Members Up stopped before the change." };
            if (!workflow.Validate())
                return new { error = $"ReSharper refuses to pull these members up to '{target.GetClrName().FullName}'." };

            var text = new StringBuilder().Append("pull up to ").Append(target.GetClrName().FullName).Append(Where(target)).AppendLine();
            foreach (var info in infos.Where(info => info.Included))
                text.Append("  ").Append(source.GetClrName().FullName).Append('.').Append(info.DeclaredElement.ShortName)
                    .Append(Where(info.DeclaredElement)).AppendLine(info.MakeAbstract ? "  (abstract in the target)" : "");
            using var transaction = _solution.CreateTransactionCookie(DefaultAction.Rollback, "ReSharperMcp.pull_members_up", NullProgressIndicator.Create());
            var conflicts = RefactoringConflicts.Lines(workflow.ConflictSearcher?.SearchConflicts(NullProgressIndicator.Create(), false), _solution);
            if (conflicts == null)
                return text.Append("not pulled up: ReSharper could not check for conflicts.").ToString();
            if (conflicts.Count > 0)
            {
                text.AppendLine($"conflicts ({conflicts.Count}):");
                foreach (var conflict in conflicts)
                    text.Append("  ").AppendLine(conflict);
            }

            if (dryRun)
                return text.Append("dry run: nothing changed.").ToString();
            if (conflicts.Count > 0 && !force)
                return text.Append("not pulled up: resolve the conflicts first, or pass force: true.").ToString();

            if (!PsiHelpers.ExecuteConditionally(_solution.GetPsiServices(), () => workflow.Execute(NullProgressIndicator.Create()), "ReSharperMcp.pull_members_up"))
                return text.Append("not pulled up: ReSharper did not complete the refactoring.").ToString();
            if (!workflow.PostExecute(NullProgressIndicator.Create()))
                return text.Append("not pulled up: ReSharper stopped after the change, which was rolled back.").ToString();
            var committed = PsiHelpers.Committed(transaction.Commit(NullProgressIndicator.Create()));
            if (!committed.Successful)
                return text.Append($"not pulled up: the change could not be committed. {committed.EnsureWritableMessage}").ToString();

            workflow.SuccessfulFinish(NullProgressIndicator.Create());
            return text.Append("pulled up.").ToString();
        }

        private string Where(IDeclaredElement element)
        {
            var (file, line) = PsiHelpers.Declaration(element);
            return file != null ? $"  {SolutionRoot.Of(_solution).Relative(file)}:{line}" : "";
        }

        /// <summary>Pull Members Up with a data provider, which makes the workflow skip the dialog's page.</summary>
        private sealed class PullUp : PullUpWorkflow
        {
            public PullUp(ISolution solution) : base(solution, "ReSharperMcp.PullUp") =>
                DataProvider = new MoveMembersDataProvider(null, null, null, null, true);
        }
    }
}
