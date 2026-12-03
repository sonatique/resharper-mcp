using System.Collections.Generic;
using System.Linq;
using System.Text;
using JetBrains.Application.Components;
using JetBrains.Application.Progress;
using JetBrains.Application.UI.Validation;
using JetBrains.DocumentManagers.Transactions;
using JetBrains.Lifetimes;
using JetBrains.ProjectModel;
using JetBrains.ReSharper.Psi;
using JetBrains.ReSharper.Psi.Modules;
using JetBrains.ReSharper.Refactorings.MoveStaticMembers;
using JetBrains.ReSharper.Refactorings.MoveStaticMembers.Impl;
using JetBrains.Util;
using Newtonsoft.Json.Linq;

namespace ReSharperMcp.Tools
{
    /// <summary>
    /// ReSharper's Move Static Members, run through its workflow without the dialog: the data provider picks the
    /// members and the target type, and a solution transaction makes a dry run, or a refusal on conflicts, leave no trace.
    /// </summary>
    public class MoveStaticMembersTool : IMcpSelfTransactingWriteTool, IMcpEditTool
    {
        private readonly ISolution _solution;
        private readonly IComponentContainer _components;

        public MoveStaticMembersTool(ISolution solution, IComponentContainer components)
        {
            _solution = solution;
            _components = components;
        }

        public string Name => "move_static_members";

        public string Description =>
            "Move static members to another class or struct through ReSharper's Move Static Members: their declarations "
            + "move to 'targetType', which must exist, and every usage in the solution goes through it. Members moved "
            + "together keep using each other. Conflicts are reported as 'severity: description  path:line', and nothing "
            + "moves unless 'force' is true. Set 'dryRun' to see the conflicts without changing code. Provide symbolName "
            + "or filePath+line+column, or 'symbols' for several members of one type. Check with inspect_code, "
            + "minSeverity 'error', wait 60.";

        public object InputSchema => new
        {
            type = "object",
            properties = new
            {
                symbolName = new { type = "string", description = "Member to move (e.g. 'MyClass.Helper'). Alternative to filePath+line+column." },
                kind = new { type = "string", description = "Filter for symbolName: 'method', 'property', 'field' or 'event'." },
                filePath = new { type = "string", description = "Path to the file containing the member" },
                line = new { type = "integer", description = "1-based line number" },
                column = new { type = "integer", description = "1-based column number" },
                symbols = new
                {
                    type = "array",
                    description = "Several members of one type, moved together: names, or objects with symbolName, kind, filePath, line, column.",
                    items = new { type = new[] { "string", "object" } }
                },
                targetType = new { type = "string", description = "Class or struct to move the members to (e.g. 'MyUtils', 'My.Namespace.MyUtils')." },
                dryRun = new { type = "boolean", description = "Report conflicts without changing any code. Default: false." },
                force = new { type = "boolean", description = "Move even when ReSharper reports conflicts. Default: false." }
            },
            required = new[] { "targetType" }
        };

        public object Execute(JObject arguments)
        {
            var targetName = arguments["targetType"]?.ToString().Trim() ?? "";
            var dryRun = arguments["dryRun"]?.Value<bool>() ?? false;
            var force = arguments["force"]?.Value<bool>() ?? false;
            if (targetName.Length == 0)
                return new { error = "Pass 'targetType': the class or struct to move the members to." };

            var requests = arguments["symbols"] is JArray { Count: > 0 } symbols
                ? symbols.Select(item => item as JObject ?? new JObject { ["symbolName"] = item }).ToList()
                : new List<JObject> { arguments };
            var members = new List<ITypeMember>();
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
                    return new { error = $"'{element.ShortName}' is not a member of a type; Move Static Members moves static methods, properties, fields and events." };
                if (element.GetSourceFiles().IsEmpty)
                    return new { error = $"'{element.ShortName}' is compiled into a referenced assembly; only members declared in source can be moved." };
                if (!members.Contains(member))
                    members.Add(member);
            }

            var source = members[0].GetContainingType();
            if (members.FirstOrDefault(member => !Equals(member.GetContainingType(), source)) is { } other)
                return new { error = $"'{members[0].ShortName}' and '{other.ShortName}' are declared in different types; move the members of one type at a time." };

            var (resolved, targetError) = PsiHelpers.ResolveFromArgs(_solution, targetName, "type", null, 0, 0);
            if (targetError != null) return targetError;
            if (resolved is not ITypeElement target)
                return new { error = $"'{targetName}' is not a type." };

            using var context = CompilationContexts.For(members[0]);
            using var lifetime = new LifetimeDefinition();
            var dataContext = HeadlessContext.Create(_solution, _components, members[0], lifetime.Lifetime);

            // The data model takes the members and the target from the provider when the workflow initializes, and no page is shown.
            var workflow = new MoveStaticMembersWorkflow(_solution, "ReSharperMcp.MoveStaticMembers") { WorkflowExecuterLifetime = lifetime.Lifetime };
            workflow.SetProvider(new Selection(members, target));
            var model = workflow.IsAvailable(dataContext) && workflow.Initialize(dataContext) ? workflow.Model : null;
            if (members.FirstOrDefault(member => model == null || model.MemberInfos.All(info => !Equals(info.DeclaredElement, member))) is { } fixedMember)
                return new { error = $"'{fixedMember.ShortName}' cannot be moved: Move Static Members moves static methods, properties, fields and events, not instance members, constructors, operators or accessors." };
            var check = model.TestTypeElement(target);
            if (check.Item1 != ValidatorSeverity.None)
                return new { error = $"'{target.GetClrName().FullName}' cannot take the members: {check.Item2.Text}." };

            var text = new StringBuilder().Append("move to ").Append(target.GetClrName().FullName).Append(Where(target)).AppendLine();
            foreach (var member in members)
                text.Append("  ").Append(source.GetClrName().FullName).Append('.').Append(member.ShortName).AppendLine(Where(member));
            using var transaction = _solution.CreateTransactionCookie(DefaultAction.Rollback, "ReSharperMcp.move_static_members", NullProgressIndicator.Create());
            var conflicts = RefactoringConflicts.Lines(workflow.ConflictSearcher?.SearchConflicts(NullProgressIndicator.Create(), false), _solution);
            if (conflicts == null)
                return text.Append("not moved: ReSharper could not check for conflicts.").ToString();
            if (conflicts.Count > 0)
            {
                text.AppendLine($"conflicts ({conflicts.Count}):");
                foreach (var conflict in conflicts)
                    text.Append("  ").AppendLine(conflict);
            }

            if (dryRun)
                return text.Append("dry run: nothing changed.").ToString();
            if (conflicts.Count > 0 && !force)
                return text.Append("not moved: resolve the conflicts first, or pass force: true.").ToString();

            // As ReSharper's executer does: the PSI changes roll back when Execute fails or throws.
            if (!PsiHelpers.ExecuteConditionally(_solution.GetPsiServices(), () => workflow.Execute(NullProgressIndicator.Create()), "ReSharperMcp.move_static_members"))
                return text.Append("not moved: ReSharper did not complete the refactoring.").ToString();
            if (!workflow.PostExecute(NullProgressIndicator.Create()))
                return text.Append("not moved: ReSharper stopped after the change, which was rolled back.").ToString();
            var committed = PsiHelpers.Committed(transaction.Commit(NullProgressIndicator.Create()));
            if (!committed.Successful)
                return text.Append($"not moved: the change could not be committed. {committed.EnsureWritableMessage}").ToString();

            workflow.SuccessfulFinish(NullProgressIndicator.Create());
            return text.Append("moved.").ToString();
        }

        private string Where(IDeclaredElement element)
        {
            var (file, line) = PsiHelpers.Declaration(element);
            return file != null ? $"  {SolutionRoot.Of(_solution).Relative(file)}:{line}" : "";
        }

        /// <summary>The dialog's choices: which members move, and where.</summary>
        private sealed class Selection : IMoveStaticMembersBatchDataProvider
        {
            private readonly List<ITypeMember> _members;
            private readonly ITypeElement _target;

            public Selection(List<ITypeMember> members, ITypeElement target)
            {
                _members = members;
                _target = target;
            }

            public void SelectMembers(IEnumerable<StaticMemberInfo> memberInfos)
            {
                foreach (var info in memberInfos)
                    info.Included = info.DeclaredElement is ITypeMember member && _members.Contains(member);
            }

            public ITypeElement GetTargetType(IPsiModule module) => _target;
        }
    }
}
