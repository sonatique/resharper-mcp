using System.Text;
using JetBrains.Application.Components;
using JetBrains.Application.Progress;
using JetBrains.DocumentManagers.Transactions;
using JetBrains.Lifetimes;
using JetBrains.ProjectModel;
using JetBrains.ReSharper.Feature.Services.Refactorings;
using JetBrains.ReSharper.Psi;
using JetBrains.ReSharper.Psi.Naming.Impl;
using JetBrains.ReSharper.Refactorings.EncapsulateField;
using JetBrains.Util;
using Newtonsoft.Json.Linq;

namespace ReSharperMcp.Tools
{
    /// <summary>
    /// ReSharper's Encapsulate Field, run through its workflow without the dialog: the model gets the page's choices,
    /// and a solution transaction makes a dry run, or a refusal on conflicts, leave no trace.
    /// </summary>
    public class EncapsulateFieldTool : IMcpSelfTransactingWriteTool, IMcpEditTool
    {
        private readonly ISolution _solution;
        private readonly IComponentContainer _components;

        public EncapsulateFieldTool(ISolution solution, IComponentContainer components)
        {
            _solution = solution;
            _components = components;
        }

        public string Name => "encapsulate_field";

        public string Description =>
            "Encapsulate a field through ReSharper's Encapsulate Field: a property wraps the field, and its usages use the "
            + "property. The one property that already returns the field, if there is one, is used instead of a new one. 'propertyName' defaults to "
            + "ReSharper's suggestion; 'autoProperty' replaces the field with an auto-property. Visibility, the update of "
            + "usages inside the type and making the field private follow ReSharper's settings. Conflicts are reported as "
            + "'severity: description  path:line', and nothing changes unless 'force' is true. Set 'dryRun' to check without "
            + "changing code. Provide symbolName or filePath+line+column of the field. Check with inspect_code, minSeverity "
            + "'error', wait 60.";

        public object InputSchema => new
        {
            type = "object",
            properties = new
            {
                symbolName = new { type = "string", description = "Field to encapsulate (e.g. 'MyClass._count'). Alternative to filePath+line+column." },
                filePath = new { type = "string", description = "Path to the file containing the field" },
                line = new { type = "integer", description = "1-based line number" },
                column = new { type = "integer", description = "1-based column number" },
                propertyName = new { type = "string", description = "Name of the new property. Default: ReSharper's suggestion." },
                autoProperty = new { type = "boolean", description = "Replace the field with an auto-property. Default: ReSharper's setting." },
                dryRun = new { type = "boolean", description = "Report the conflicts without changing any code. Default: false." },
                force = new { type = "boolean", description = "Encapsulate even when ReSharper reports conflicts. Default: false." }
            }
        };

        public object Execute(JObject arguments)
        {
            var dryRun = arguments["dryRun"]?.Value<bool>() ?? false;
            var force = arguments["force"]?.Value<bool>() ?? false;
            var autoProperty = arguments["autoProperty"]?.Value<bool>();
            var (element, error) = PsiHelpers.ResolveFromArgs(
                _solution,
                arguments["symbolName"]?.ToString(),
                "field",
                arguments["filePath"]?.ToString(),
                arguments["line"]?.Value<int>() ?? 0,
                arguments["column"]?.Value<int>() ?? 0);
            if (error != null) return error;

            var name = PsiHelpers.MemberName(element);
            if (element.GetSourceFiles().IsEmpty)
                return new { error = $"'{name}' is compiled into a referenced assembly; only fields declared in source can be encapsulated." };
            var propertyName = arguments["propertyName"]?.ToString().Trim();
            if (!string.IsNullOrEmpty(propertyName) && (propertyName.Contains(".") || !NamingUtil.IsValidQualifiedName(propertyName, element.PresentationLanguage, CLRDeclaredElementType.PROPERTY)))
                return new { error = $"'{propertyName}' is not a valid property name." };

            using var context = CompilationContexts.For(element);
            using var lifetime = new LifetimeDefinition();
            var dataContext = HeadlessContext.Create(_solution, _components, element, lifetime.Lifetime);
            var workflow = new EncapsulateField(_solution) { WorkflowExecuterLifetime = lifetime.Lifetime };
            if (!workflow.IsAvailable(dataContext) || !workflow.Initialize(dataContext))
                return new { error = $"Encapsulate Field is not available for '{name}'. It works on fields and constants declared in source, not fixed-size buffers." };

            var model = workflow.Model;
            // Keeps the user's Encapsulate Field settings, which the refactoring otherwise sets to these choices.
            model.NonInteractive = true;
            var existing = model.TargetProperty?.DeclaredElement;
            if (existing != null && (!string.IsNullOrEmpty(propertyName) || autoProperty == true))
                return new { error = $"'{name}' is already returned by property '{existing.ShortName}', which ReSharper uses; call without propertyName and autoProperty." };
            if (autoProperty == true && !model.CanUseAutoProperty)
                return new { error = $"ReSharper cannot replace '{name}' with an auto-property." };
            if (!string.IsNullOrEmpty(propertyName))
                model.PropertyName = propertyName;
            if (autoProperty != null && existing == null)
                model.UseAutoProperty = autoProperty.Value && model.CanUseAutoProperty;
            // As the dialog's page commits an auto-property: every usage, none kept on the field.
            if (model.UseAutoProperty)
            {
                model.EncapsulateReads = model.EncapsulateWrites = model.EncapsulateNames = true;
                model.ExternalUsagesOnly = model.MakeFieldPrivate = false;
            }

            if (!workflow.Validate())
                return new { error = $"ReSharper refuses to encapsulate '{name}'." };

            var root = SolutionRoot.Of(_solution);
            var (file, line) = PsiHelpers.Declaration(element);
            var text = new StringBuilder().Append("encapsulate field ").Append(name)
                .Append(file != null ? $"  {root.Relative(file)}:{line}" : "").AppendLine()
                .AppendLine(existing != null ? $"  with existing property {existing.ShortName}"
                    : $"  in {(model.UseAutoProperty ? "auto-property" : "property")} {model.PropertyName} ({model.AccessRights.ToString().ToLowerInvariant()})");
            using var transaction = _solution.CreateTransactionCookie(DefaultAction.Rollback, "ReSharperMcp.encapsulate_field", NullProgressIndicator.Create());
            var conflicts = RefactoringConflicts.Lines(workflow.ConflictSearcher?.SearchConflicts(NullProgressIndicator.Create(), false), _solution);
            if (conflicts == null)
                return text.Append("not encapsulated: ReSharper could not check for conflicts.").ToString();
            if (conflicts.Count > 0)
            {
                text.AppendLine($"conflicts ({conflicts.Count}):");
                foreach (var conflict in conflicts)
                    text.Append("  ").AppendLine(conflict);
            }

            // A dry run still runs the change, which is rolled back: some refusals only come from executing it.
            var executed = false;
            var kept = PsiHelpers.ExecuteConditionally(_solution.GetPsiServices(), () =>
            {
                executed = workflow.Execute(NullProgressIndicator.Create());
                return executed && !dryRun && (force || conflicts.Count == 0);
            }, "ReSharperMcp.encapsulate_field");

            if (!executed)
                return text.Append("not encapsulated: ReSharper did not complete the refactoring.").ToString();
            if (dryRun)
                return text.Append("dry run: nothing changed.").ToString();
            if (!kept)
                return text.Append("not encapsulated: resolve the conflicts first, or pass force: true.").ToString();
            if (!workflow.PostExecute(NullProgressIndicator.Create()))
                return text.Append("not encapsulated: ReSharper stopped after the change, which was rolled back.").ToString();
            var committed = PsiHelpers.Committed(transaction.Commit(NullProgressIndicator.Create()));
            if (!committed.Successful)
                return text.Append($"not encapsulated: the change could not be committed. {committed.EnsureWritableMessage}").ToString();

            workflow.SuccessfulFinish(NullProgressIndicator.Create());
            return text.Append("encapsulated.").ToString();
        }

        /// <summary>Encapsulate Field without the dialog's page, whose choices the tool sets on the model.</summary>
        private sealed class EncapsulateField : EncapsulateFieldWorkflow
        {
            public EncapsulateField(ISolution solution) : base(solution, "ReSharperMcp.EncapsulateField") { }

            public override IRefactoringPage FirstPendingRefactoringPage => null;
        }
    }
}
