using System;
using System.Linq;
using System.Text;
using JetBrains.Application.Components;
using JetBrains.Application.Progress;
using JetBrains.DocumentManagers.Transactions;
using JetBrains.Lifetimes;
using JetBrains.ProjectModel;
using JetBrains.ReSharper.Feature.Services.Refactorings;
using JetBrains.ReSharper.Feature.Services.Refactorings.Conflicts;
using JetBrains.ReSharper.Psi;
using JetBrains.ReSharper.Psi.Naming.Impl;
using JetBrains.ReSharper.Refactorings.Convert.Abstract2Interface;
using JetBrains.ReSharper.Refactorings.Convert.Constructor2FactoryMethod;
using JetBrains.ReSharper.Refactorings.Convert.Constructor2FactoryMethod.Model;
using JetBrains.ReSharper.Refactorings.Convert.Function2Indexer;
using JetBrains.ReSharper.Refactorings.Convert.Function2Property;
using JetBrains.ReSharper.Refactorings.Convert.Function2Property.Model;
using JetBrains.ReSharper.Refactorings.Convert.Indexer2Function;
using JetBrains.ReSharper.Refactorings.Convert.Interface2Abstract;
using JetBrains.ReSharper.Refactorings.Convert.Property2Auto;
using JetBrains.ReSharper.Refactorings.Convert.Property2Function;
using JetBrains.ReSharper.Refactorings.Convert.Property2Function.Model;
using JetBrains.ReSharper.Refactorings.Convert.Static2Extension;
using JetBrains.Util;
using Newtonsoft.Json.Linq;

namespace ReSharperMcp.Tools
{
    /// <summary>
    /// ReSharper's Convert refactorings, run through their workflows without the dialogs: the pages' choices go in the
    /// workflows' data providers, and a solution transaction makes a dry run, or a refusal on conflicts, leave no trace.
    /// </summary>
    public class ConvertTool : IMcpSelfTransactingWriteTool, IMcpEditTool
    {
        private static readonly string[] Targets =
        {
            "method", "property", "indexer", "auto_property", "interface", "abstract_class", "extension", "static",
            "factory_method"
        };

        private readonly ISolution _solution;
        private readonly IComponentContainer _components;

        public ConvertTool(ISolution solution, IComponentContainer components)
        {
            _solution = solution;
            _components = components;
        }

        public string Name => "convert";

        public string Description =>
            "Convert a symbol through ReSharper's Convert refactorings, its usages following: 'to' is 'method' (from a "
            + "property or indexer), 'property' or 'indexer' (from a method), 'auto_property' (from a property with a "
            + "backing field), 'interface' (from an abstract class), 'abstract_class' (from an interface), 'extension' (from "
            + "a static method), 'static' (from an extension method) or 'factory_method' (from a constructor, which "
            + "becomes private). A constructor becomes a primary constructor through apply_quick_fix, fixId "
            + "'ConvertToPrimaryConstructorFix'. 'name' names the new method, property or factory "
            + "method; the default is ReSharper's. Conflicts are reported as 'severity: description  path:line', and nothing "
            + "changes while there are any. Set 'dryRun' to see them without changing code. Provide symbolName or "
            + "filePath+line+column. Check with inspect_code, minSeverity 'error', wait 60.";

        public object InputSchema => new
        {
            type = "object",
            properties = new
            {
                symbolName = new { type = "string", description = "Symbol to convert (e.g. 'Order.GetTotal'). Alternative to filePath+line+column." },
                filePath = new { type = "string", description = "Path to the file containing the symbol" },
                line = new { type = "integer", description = "1-based line number" },
                column = new { type = "integer", description = "1-based column number" },
                to = new { type = "string", @enum = Targets, description = "What the symbol becomes." },
                name = new { type = "string", description = "Name of the new method, property or factory method. Default: ReSharper's." },
                dryRun = new { type = "boolean", description = "Report conflicts without changing any code. Default: false." }
            },
            required = new[] { "to" }
        };

        public object Execute(JObject arguments)
        {
            var dryRun = arguments["dryRun"]?.Value<bool>() ?? false;
            var to = arguments["to"]?.ToString().Trim();
            if (!Targets.Contains(to))
                return new { error = $"'to' must be one of {string.Join(", ", Targets)}." };
            var (element, error) = PsiHelpers.ResolveFromArgs(
                _solution,
                arguments["symbolName"]?.ToString(),
                null,
                arguments["filePath"]?.ToString(),
                arguments["line"]?.Value<int>() ?? 0,
                arguments["column"]?.Value<int>() ?? 0);
            if (error != null) return error;
            var symbol = element is ITypeElement typeElement ? typeElement.GetClrName().FullName : PsiHelpers.MemberName(element);
            if (element.GetSourceFiles().IsEmpty)
                return new { error = $"'{symbol}' is compiled into a referenced assembly; only symbols declared in source can be converted." };
            var newName = arguments["name"]?.ToString().Trim();
            if (!string.IsNullOrEmpty(newName) && (newName.Contains('.') || !NamingUtil.IsValidQualifiedName(newName, element.PresentationLanguage, CLRDeclaredElementType.METHOD)))
                return new { error = $"'{newName}' is not a valid name." };

            const string id = "ReSharperMcp.Convert";
            DrivenRefactoringWorkflow workflow;
            Action configure = null;
            switch (to)
            {
                case "method" when element is IProperty { Parameters.Count: > 0 }:
                    workflow = new IndexerToMethod(_solution);
                    configure = () => Rename((Property2FunctionWorkflow)workflow, newName);
                    break;
                case "method" when element is IProperty:
                    workflow = new PropertyToMethod(_solution);
                    configure = () => Rename((Property2FunctionWorkflow)workflow, newName);
                    break;
                case "property" when element is IMethod:
                    var toProperty = new MethodToProperty(_solution);
                    workflow = toProperty;
                    configure = () => toProperty.SetDataProvider(new FunctionToPropertyDataProvider(
                        string.IsNullOrEmpty(newName) ? toProperty.DataProvider.PropertyName : newName, false));
                    break;
                case "indexer" when element is IMethod:
                    workflow = new Function2IndexerWorkflow(_solution, id);
                    break;
                case "auto_property" when element is IProperty:
                    workflow = new Property2AutoWorkflow(_solution, id);
                    break;
                case "interface" when element is IClass:
                    workflow = new Abstract2InterfaceWorkflow(_solution, id);
                    break;
                case "abstract_class" when element is IInterface:
                    workflow = new Interface2AbstractWorkflow(_solution, id);
                    break;
                case "extension" when element is IMethod:
                    workflow = new Static2ExtensionWorkflow(_solution, Static2ExtensionWorkflow.Direction.Static2Extension, id);
                    break;
                case "static" when element is IMethod:
                    workflow = new Static2ExtensionWorkflow(_solution, Static2ExtensionWorkflow.Direction.Extension2Static, id);
                    break;
                case "factory_method" when element is IConstructor constructor:
                    // Without UI, which the page would be; a name replaces ReSharper's.
                    var suggested = new Constructor2FactoryMethodDataProvider(constructor, false, false);
                    workflow = new Constructor2FactoryMethodWorkflow(_solution, id)
                    {
                        DataProvider = string.IsNullOrEmpty(newName) ? suggested
                            : new Constructor2FactoryMethodDataProvider(newName, suggested.TargetClassName, false, false)
                    };
                    break;
                default:
                    return new { error = $"'{symbol}' cannot be converted to {to.Replace('_', ' ')}: " + to switch
                    {
                        "method" => "it needs a property or indexer.",
                        "property" or "indexer" or "extension" or "static" => "it needs a method.",
                        "auto_property" => "it needs a property.",
                        "interface" => "it needs an abstract class.",
                        "abstract_class" => "it needs an interface.",
                        _ => "it needs a constructor."
                    } };
            }

            using var context = CompilationContexts.For(element);
            using var lifetime = new LifetimeDefinition();
            var dataContext = HeadlessContext.Create(_solution, _components, element, lifetime.Lifetime, textControl: true);
            workflow.WorkflowExecuterLifetime = lifetime.Lifetime;
            if (!workflow.IsAvailable(dataContext) || !workflow.Initialize(dataContext))
                return new { error = $"ReSharper cannot convert '{symbol}' to {to.Replace('_', ' ')}." };
            configure?.Invoke();
            if (workflow.FirstPendingRefactoringPage != null || !workflow.Validate())
                return new { error = $"ReSharper refuses to convert '{symbol}' to {to.Replace('_', ' ')}." };

            var (file, line) = PsiHelpers.Declaration(element);
            var text = new StringBuilder().Append("convert ").Append(symbol)
                .Append(file != null ? $"  {SolutionRoot.Of(_solution).Relative(file)}:{line}" : "")
                .Append(" to ").AppendLine(to.Replace('_', ' '));
            using var transaction = _solution.CreateTransactionCookie(DefaultAction.Rollback, "ReSharperMcp.convert", NullProgressIndicator.Create());
            // The search runs the change once, and keeps it when nothing conflicts.
            ConflictSearchResult search = null;
            var kept = PsiHelpers.ExecuteConditionally(_solution.GetPsiServices(), () =>
            {
                search = workflow.ConflictSearcher?.SearchConflicts(NullProgressIndicator.Create(), !dryRun);
                return search?.PerformedRefactoring == true;
            }, "ReSharperMcp.convert");
            var conflicts = RefactoringConflicts.Lines(search, _solution);
            if (conflicts == null)
                return text.Append("not converted: ReSharper did not complete the refactoring.").ToString();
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

        private static void Rename(Property2FunctionWorkflow workflow, string name)
        {
            if (string.IsNullOrEmpty(name)) return;
            var suggested = workflow.DataProvider;
            workflow.DataProvider = new PropertyToFunctionDataProvider(name, suggested.SetterName, suggested.ConvertGetter, suggested.ConvertSetter);
        }

        /// <summary>The workflows below without their pages, whose choices are in the data providers.</summary>
        private sealed class PropertyToMethod : Property2FunctionWorkflow
        {
            public PropertyToMethod(ISolution solution) : base(solution, "ReSharperMcp.Convert") { }
            public override IRefactoringPage FirstPendingRefactoringPage => null;
        }

        private sealed class IndexerToMethod : Indexer2FunctionWorkflow
        {
            public IndexerToMethod(ISolution solution) : base(solution, "ReSharperMcp.Convert") { }
            public override IRefactoringPage FirstPendingRefactoringPage => null;
        }

        private sealed class MethodToProperty : Function2PropertyWorkflow
        {
            public MethodToProperty(ISolution solution) : base(solution, "ReSharperMcp.Convert") { }
            public override IRefactoringPage FirstPendingRefactoringPage => null;
        }
    }
}
