using System.Collections.Generic;
using System.Linq;
using System.Text;
using JetBrains.Application.Components;
using JetBrains.Application.DataContext;
using JetBrains.Application.Progress;
using JetBrains.DocumentManagers.Transactions;
using JetBrains.DocumentModel;
using JetBrains.Lifetimes;
using JetBrains.ProjectModel;
using JetBrains.ReSharper.Feature.Services.Navigation.CustomHighlighting;
using JetBrains.ReSharper.Feature.Services.Refactorings;
using JetBrains.ReSharper.Feature.Services.Refactorings.DataModels.RefactoringsDefaultModels;
using JetBrains.ReSharper.Feature.Services.Refactorings.Specific;
using JetBrains.ReSharper.Psi;
using JetBrains.ReSharper.Psi.Naming.Impl;
using JetBrains.ReSharper.Refactorings.IntroduceField;
using JetBrains.ReSharper.Refactorings.IntroduceParameter;
using JetBrains.ReSharper.Refactorings.IntroduceVariable;
using JetBrains.ReSharper.Refactorings.Util;
using JetBrains.Util;
using Newtonsoft.Json.Linq;

namespace ReSharperMcp.Tools
{
    /// <summary>
    /// ReSharper's Introduce Variable, Field and Parameter on a given expression, run through their workflows without
    /// the editor: the selection sits in a text control no window shows, the occurrence popup takes the selected
    /// expression or all of them, and the dialogs keep their defaults apart from the name.
    /// </summary>
    public class IntroduceSymbolTool : IMcpSelfTransactingWriteTool, IMcpEditTool
    {
        private readonly ISolution _solution;
        private readonly IComponentContainer _components;

        public IntroduceSymbolTool(ISolution solution, IComponentContainer components)
        {
            _solution = solution;
            _components = components;
        }

        public string Name => "introduce_symbol";

        public string Description =>
            "Introduce a local variable, field, constant or parameter for an expression through ReSharper's Introduce "
            + "Variable, Field and Parameter: the new declaration holds the expression's value, and the expression "
            + "becomes its name; with 'allOccurrences', so does every equal expression in the scope. A parameter goes "
            + "to the containing member, and every call passes the expression. Select the expression with filePath, "
            + "startLine, startColumn and endColumn (and endLine if it spans lines). 'name' defaults to ReSharper's "
            + "suggestion. Conflicts are listed, and nothing changes unless 'force' is true. Set 'dryRun' to check "
            + "without changing code. Check with inspect_code, minSeverity 'error', wait 60.";

        public object InputSchema => new
        {
            type = "object",
            properties = new
            {
                filePath = new { type = "string", description = "Path to the file" },
                startLine = new { type = "integer", description = "1-based line where the expression starts" },
                startColumn = new { type = "integer", description = "1-based column of the expression's first character" },
                endLine = new { type = "integer", description = "1-based line where the expression ends. Default: startLine." },
                endColumn = new { type = "integer", description = "1-based column of the expression's last character" },
                kind = new { type = "string", description = "What to introduce: 'variable' (default), 'field', 'constant' or 'parameter'." },
                name = new { type = "string", description = "Name of the new symbol. Default: ReSharper's suggestion." },
                allOccurrences = new { type = "boolean", description = "Replace every equal expression in the scope, not only the selected one. Default: false." },
                dryRun = new { type = "boolean", description = "Report the conflicts without changing any code. Default: false." },
                force = new { type = "boolean", description = "Introduce even when ReSharper reports conflicts. Default: false." }
            },
            required = new[] { "filePath", "startLine", "startColumn", "endColumn" }
        };

        public object Execute(JObject arguments)
        {
            var filePath = arguments["filePath"]?.ToString();
            var startLine = arguments["startLine"]?.Value<int>() ?? 0;
            var endLine = arguments["endLine"]?.Value<int>() ?? startLine;
            var startColumn = arguments["startColumn"]?.Value<int>() ?? 0;
            var endColumn = arguments["endColumn"]?.Value<int>() ?? 0;
            var kind = arguments["kind"]?.ToString().Trim().ToLowerInvariant() ?? "variable";
            var name = arguments["name"]?.ToString().Trim();
            if (string.IsNullOrEmpty(name))
                name = null;
            var all = arguments["allOccurrences"]?.Value<bool>() ?? false;
            var dryRun = arguments["dryRun"]?.Value<bool>() ?? false;
            var force = arguments["force"]?.Value<bool>() ?? false;

            var elementType = kind switch
            {
                "variable" => CLRDeclaredElementType.LOCAL_VARIABLE,
                "field" => CLRDeclaredElementType.FIELD,
                "constant" => CLRDeclaredElementType.CONSTANT,
                "parameter" => CLRDeclaredElementType.PARAMETER,
                _ => null
            };
            if (elementType == null)
                return new { error = "Pass kind 'variable', 'field', 'constant' or 'parameter'." };
            if (startColumn < 1 || endColumn < 1)
                return new { error = "Pass startColumn and endColumn: the selection is one expression." };

            var resolved = PsiHelpers.ResolveFile(_solution, filePath);
            if (!resolved.IsFound)
                return new { error = resolved.Error };
            var sourceFile = resolved.SourceFile;
            var psiFile = PsiHelpers.GetPsiFile(sourceFile);
            if (psiFile == null)
                return new { error = $"ReSharper has no code model for {filePath}." };
            var document = sourceFile.Document;
            var lineCount = (int)document.GetLineCount();
            if (startLine < 1 || endLine < startLine || endLine > lineCount)
                return new { error = $"Pass startLine and endLine between 1 and {lineCount}, startLine first." };

            var range = PsiHelpers.SelectedRange(document, startLine, startColumn, endLine, endColumn);
            var root = SolutionRoot.Of(_solution);
            var where = $"{root.Relative(sourceFile.GetLocation().FullPath)}:{startLine}";
            var expression = range.IsEmpty ? null : PsiHelpers.ExpressionAt(psiFile, new DocumentRange(document, range));
            if (expression == null)
                return new { error = $"{where} does not select one whole expression: '{PsiHelpers.TruncateSnippet(document.GetText(range), 120)}'." };
            var snippet = PsiHelpers.TruncateSnippet(expression.GetText(), 80);
            var type = expression.Type();
            if (type.IsVoid() || type.IsUnknown)
                return new { error = $"ReSharper cannot introduce a {kind} for '{snippet}': its type is {(type.IsVoid() ? "void" : "unknown")}." };
            if (name != null && (name.Contains('.') || !NamingUtil.IsValidQualifiedName(name, expression.Language, elementType)))
                return new { error = $"'{name}' is not a valid {kind} name." };

            using var context = CompilationContexts.For(sourceFile);
            using var lifetime = new LifetimeDefinition();
            var occurrences = new Occurrences(all);
            DrivenRefactoringWorkflow workflow = kind switch
            {
                "variable" => new Variable(_solution, occurrences),
                "parameter" => new Parameter(_solution, occurrences, name),
                _ => new Field(_solution, occurrences)
            };
            workflow.WorkflowExecuterLifetime = lifetime.Lifetime;
            var dataContext = HeadlessContext.Create(_solution, _components, expression, lifetime.Lifetime);
            if (!workflow.IsAvailable(dataContext) || !workflow.Initialize(dataContext))
                return new { error = $"ReSharper cannot introduce a {kind} for '{snippet}' at {where}." };

            string clash = null;
            if (workflow is Field field && field.ViewModel is ClrIntroduceFieldViewModel model)
            {
                var options = model.Options;
                if (kind == "constant" && !options.CanBeConstant)
                    return new { error = $"'{snippet}' is not a constant expression, so it cannot become a constant." };
                var typeElement = model.TypeDeclaration?.DeclaredElement;
                if (name != null && typeElement != null && typeElement.GetMembers().Any(member => member.ShortName == name))
                    clash = $"error: '{typeElement.ShortName}' already has a member '{name}'";
                // The dialog's defaults: private, static where it must be, and the first place the expression allows, in the dialog's order.
                var place = kind == "constant" ? InitializationPlace.Constant
                    : options.CanInitCurrentMember ? InitializationPlace.Current
                    : options.CanInitFieldDeclaration ? InitializationPlace.Field
                    : options.CanInitConstructor ? InitializationPlace.Constructors
                    : InitializationPlace.Constant;
                var isStatic = model.Static || options.MustBeStatic || (place == InitializationPlace.Field && options.MustBeStaticInClassContext);
                field.SetDataProvider(new IntroFieldData
                {
                    HasUI = false,
                    AccessRights = AccessRights.PRIVATE,
                    Name = name ?? model.Name,
                    Static = isStatic,
                    // Readonly only where it can be assigned: not in an ordinary method.
                    Readonly = place != InitializationPlace.Current
                               || (isStatic ? options.CanInitStaticReadonlyInCurrentMember : options.CanInitReadonlyInCurrentMember),
                    InitCurrent = place == InitializationPlace.Current,
                    InitField = place == InitializationPlace.Field,
                    InitConstructors = place == InitializationPlace.Constructors,
                    InitConstant = place == InitializationPlace.Constant
                });
            }
            else if (workflow is Parameter parameter)
            {
                var parameterModel = parameter.Model;
                if (name != null && !parameterModel.NameIsUnique(name))
                    clash = $"error: '{name}' is already used in '{parameterModel.ParametersOwner?.ShortName}'";
                if (name == null && string.IsNullOrEmpty(parameterModel.ParameterName))
                    parameterModel.ParameterName = parameterModel.Names?.FirstOrDefault();
                if (string.IsNullOrEmpty(parameterModel.ParameterName))
                    return new { error = $"ReSharper suggests no name for '{snippet}': pass 'name'." };
            }

            var pending = workflow.FirstPendingRefactoringPage;
            for (; pending != null; pending = pending.Commit(NullProgressIndicator.Create()))
                if (!pending.Initialize(NullProgressIndicator.Create()))
                    return new { error = $"Introduce {kind} stopped at '{pending.Title}'." };

            var text = new StringBuilder().Append("introduce ").Append(kind).Append(" for '").Append(snippet).Append("'  ").AppendLine(where);
            using var transaction = _solution.CreateTransactionCookie(DefaultAction.Rollback, "ReSharperMcp.introduce_symbol", NullProgressIndicator.Create());
            var searcher = workflow.ConflictSearcher;
            var conflicts = searcher == null ? new List<string>() : RefactoringConflicts.Lines(searcher.SearchConflicts(NullProgressIndicator.Create(), false), _solution);
            if (conflicts == null)
                return text.Append("not introduced: ReSharper could not check for conflicts.").ToString();
            if (clash != null)
                conflicts.Add(clash);
            if (conflicts.Count > 0)
            {
                text.AppendLine($"conflicts ({conflicts.Count}):");
                foreach (var conflict in conflicts)
                    text.Append("  ").AppendLine(conflict);
            }

            var executed = false;
            var kept = PsiHelpers.ExecuteConditionally(_solution.GetPsiServices(), () =>
            {
                executed = workflow.Execute(NullProgressIndicator.Create());
                return executed && !dryRun && (force || conflicts.Count == 0);
            }, "ReSharperMcp.introduce_symbol");

            var result = (workflow as Variable)?.Result;
            var introduced = workflow switch
            {
                Variable => name ?? result?.VariableName,
                Field introducedField => introducedField.DataProvider?.Name,
                Parameter introducedParameter => introducedParameter.Model?.ParameterName,
                _ => null
            };
            var owner = (workflow as Parameter)?.Model?.ParametersOwner?.ShortName;
            var summary = $"{kind} '{introduced}'" + (owner != null ? $" in '{owner}'" : "")
                + $" for {occurrences.Replaced} occurrence{(occurrences.Replaced == 1 ? "" : "s")}";
            if (!executed)
                return text.Append("not introduced: ReSharper did not complete the refactoring.").ToString();
            if (dryRun)
                return text.Append($"dry run: would introduce {summary}; nothing changed.").ToString();
            if (!kept)
                return text.Append("not introduced: resolve the conflicts first, or pass force: true.").ToString();
            if (!workflow.PostExecute(NullProgressIndicator.Create()))
                return text.Append("not introduced: ReSharper stopped after the change, which was rolled back.").ToString();
            if (name != null && result != null && result.VariableName != name)
                Rename(result, name);
            var committed = PsiHelpers.Committed(transaction.Commit(NullProgressIndicator.Create()));
            if (!committed.Successful)
                return text.Append($"not introduced: the change could not be committed. {committed.EnsureWritableMessage}").ToString();

            // Introduce Variable's finish starts the editor's name hotspots, which need a real editor.
            if (workflow is not Variable)
                workflow.SuccessfulFinish(NullProgressIndicator.Create());
            return text.Append($"introduced {summary}.").ToString();
        }

        /// <summary>Renames the new variable as typing in the editor's name hotspot would: its declaration and usages, as text.</summary>
        private void Rename(IntroduceVariableResult result, string name)
        {
            var ranges = result.HotspotsRegistry.CreateHotspots()
                .SelectMany(hotspot => hotspot.Ranges)
                .Where(range => range.IsValid() && range.GetText() == result.VariableName)
                .Distinct()
                .OrderByDescending(range => range.StartOffset.Offset)
                .ToList();
            foreach (var range in ranges)
                range.Document.ReplaceText(range.TextRange, name);
            _solution.GetPsiServices().Files.CommitAllDocuments();
        }

        /// <summary>The editor's occurrence popups, answered without one.</summary>
        private sealed class Occurrences
        {
            private readonly bool _all;

            public Occurrences(bool all) => _all = all;

            public int Replaced { get; private set; } = 1;

            /// <summary>
            /// The selected expression alone, or every equal one in the widest scope. Any other popup gets its first
            /// entry, which the editor preselects.
            /// </summary>
            public T Pick<T>(IReadOnlyList<T> occurrences)
            {
                var usages = occurrences.OfType<IntroducePopupOccurrence>().OrderBy(occurrence => occurrence.Usages.Count()).ToList();
                if (usages.Count == 0)
                    return occurrences.FirstOrDefault();
                var chosen = _all ? usages.Last() : usages.First();
                Replaced = chosen.Usages.Count();
                return (T)(object)chosen;
            }
        }

        private sealed class Variable : IntroduceVariableWorkflow
        {
            private readonly Occurrences _occurrences;

            public Variable(ISolution solution, Occurrences occurrences) : base(solution, "ReSharperMcp.Introduce") =>
                _occurrences = occurrences;

            public override T ShowOccurrences<T>(IReadOnlyList<T> occurrences, IDataContext context, CustomHighlightingKind kind, string id) =>
                _occurrences.Pick(occurrences);
        }

        private sealed class Field : IntroduceFieldWorkflow
        {
            private readonly Occurrences _occurrences;

            public Field(ISolution solution, Occurrences occurrences) : base(solution, "ReSharperMcp.Introduce") =>
                _occurrences = occurrences;

            public override T ShowOccurrences<T>(IReadOnlyList<T> occurrences, IDataContext context, CustomHighlightingKind kind, string id) =>
                _occurrences.Pick(occurrences);
        }

        private sealed class Parameter : IntroduceParameterWorkflow
        {
            private readonly Occurrences _occurrences;

            // With a data provider the workflow shows no page.
            public Parameter(ISolution solution, Occurrences occurrences, string name) : base(solution, "ReSharperMcp.Introduce")
            {
                _occurrences = occurrences;
                SetDataProvider(new ParameterData(name));
            }

            public override T ShowOccurrences<T>(IReadOnlyList<T> occurrences, IDataContext context, CustomHighlightingKind kind, string id) =>
                _occurrences.Pick(occurrences);
        }

        private sealed class ParameterData : IIntroduceParameterDataProvider
        {
            public ParameterData(string name) => NewName = name;

            public bool ReplaceAllOccurrences { get; set; }

            public string NewName { get; set; }

            public void ProvideLambdas(IEnumerable<DeclaredElementNode> memberInfos)
            {
            }
        }
    }
}
