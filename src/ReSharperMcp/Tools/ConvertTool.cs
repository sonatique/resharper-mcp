using System;
using System.Collections.Generic;
using System.IO;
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
using JetBrains.ReSharper.Refactorings.Convert.Type2Partial;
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
            "factory_method", "partial"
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
            + "becomes private), or 'partial' (a class, struct or interface made partial, with the 'members' named moved to a new "
            + "part in a new file next to it, 'fileName' or ReSharper's). A constructor becomes a primary constructor through apply_quick_fix, fixId "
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
                members = new { type = "array", items = new { type = "string" }, description = "With 'partial': names of the members moved to the new part." },
                fileName = new { type = "string", description = "With 'partial': name of the new file, next to the type's. Default: ReSharper's." },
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
                case "partial" when element is IClass or IStruct or IInterface:
                    return Partial((ITypeElement)element, symbol, arguments, dryRun);
                default:
                    return new { error = $"'{symbol}' cannot be converted to {to.Replace('_', ' ')}: " + to switch
                    {
                        "method" => "it needs a property or indexer.",
                        "property" or "indexer" or "extension" or "static" => "it needs a method.",
                        "auto_property" => "it needs a property.",
                        "interface" => "it needs an abstract class.",
                        "abstract_class" => "it needs an interface.",
                        "partial" => "it needs a class, struct or interface.",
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

        /// <summary>
        /// Type to Partial, which has no conflict search: its PreExecute creates the new file, outside the PSI transaction
        /// the change runs in, and the solution transaction removes it again for a dry run or a failure.
        /// </summary>
        private object Partial(ITypeElement type, string symbol, JObject arguments, bool dryRun)
        {
            var names = arguments["members"] is JArray list ? list.Select(item => item.ToString().Split('(')[0].Split('.').Last().Trim()).ToList() : new List<string>();
            if (names.Count == 0)
                return new { error = "Pass the members to move to the new part in 'members'." };
            var fileName = arguments["fileName"]?.ToString().Trim();
            if (!string.IsNullOrEmpty(fileName) && (fileName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || fileName.Contains('/')))
                return new { error = $"'{fileName}' is not a file name." };

            using var context = CompilationContexts.For(type);
            using var lifetime = new LifetimeDefinition();
            var dataContext = HeadlessContext.Create(_solution, _components, type, lifetime.Lifetime, textControl: true);
            var workflow = new TypeToPartial(_solution) { WorkflowExecuterLifetime = lifetime.Lifetime };
            if (!workflow.IsAvailable(dataContext) || !workflow.Initialize(dataContext) || workflow.Model == null)
                return new { error = $"ReSharper cannot make '{symbol}' partial: it needs a class, struct or interface declared in source." };

            // The page's choices: the members checked and the new file.
            var model = workflow.Model;
            foreach (var missing in names.Where(name => model.TypeMembers.All(member => member.DeclaredElement?.ShortName != name)))
                return new { error = $"'{missing}' is not among the members of '{symbol}' ReSharper can move: "
                                     + string.Join(", ", model.TypeMembers.Select(member => member.DeclaredElement?.ShortName).Where(n => n != null).Distinct()) + "." };
            foreach (var member in model.TypeMembers)
                member.Included = names.Contains(member.DeclaredElement?.ShortName);
            model.ExistingPart = null;
            var path = string.IsNullOrEmpty(fileName) ? model.FilePath ?? model.DefaultFilePath
                : Path.Combine(Path.GetDirectoryName(model.DefaultFilePath) ?? "", Path.HasExtension(fileName) ? fileName : fileName + Path.GetExtension(model.DefaultFilePath));
            model.FilePath = path;
            var root = SolutionRoot.Of(_solution);
            // ReSharper would add a file of that name the project does not list, or one it does, twice.
            if (string.IsNullOrEmpty(path) || File.Exists(path) || Directory.Exists(path)
                || _solution.FindProjectItemsByLocation(VirtualFileSystemPath.Parse(path, InteractionContext.SolutionContext)).Any())
                return new { error = $"'{root.Relative(path)}' already exists; pass another fileName." };
            if (!workflow.Validate())
                return new { error = $"ReSharper refuses to make '{symbol}' partial." };

            var (file, line) = PsiHelpers.Declaration(type);
            var text = new StringBuilder().Append("convert ").Append(symbol)
                .Append(file != null ? $"  {root.Relative(file)}:{line}" : "").AppendLine(" to partial")
                .Append("  new part in ").AppendLine(root.Relative(path))
                .Append("  ").AppendLine(string.Join(", ", names));
            using var transaction = _solution.CreateTransactionCookie(DefaultAction.Rollback, "ReSharperMcp.convert", NullProgressIndicator.Create());
            if (!workflow.PreExecute(NullProgressIndicator.Create()))
                return text.Append("not converted: ReSharper stopped before creating the file.").ToString();
            if (!PsiHelpers.ExecuteConditionally(_solution.GetPsiServices(),
                    () => workflow.Execute(NullProgressIndicator.Create()) && workflow.PostExecute(NullProgressIndicator.Create()), "ReSharperMcp.convert"))
                return text.Append("not converted: ReSharper did not complete the refactoring.").ToString();
            if (dryRun)
                return text.Append("dry run: nothing changed.").ToString();
            var committed = PsiHelpers.Committed(transaction.Commit(NullProgressIndicator.Create()));
            if (!committed.Successful)
                return text.Append($"not converted: the change could not be committed. {committed.EnsureWritableMessage}").ToString();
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

        private sealed class TypeToPartial : Type2PartialWorkflow
        {
            public TypeToPartial(ISolution solution) : base(solution, "ReSharperMcp.Convert") { }
            public override IRefactoringPage FirstPendingRefactoringPage => null;
        }

        private sealed class MethodToProperty : Function2PropertyWorkflow
        {
            public MethodToProperty(ISolution solution) : base(solution, "ReSharperMcp.Convert") { }
            public override IRefactoringPage FirstPendingRefactoringPage => null;
        }
    }
}
