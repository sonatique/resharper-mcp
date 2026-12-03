using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using JetBrains.Application.Progress;
using JetBrains.DocumentManagers.Transactions;
using JetBrains.ProjectModel;
using JetBrains.ReSharper.Psi;
using JetBrains.ReSharper.Psi.Search;
using JetBrains.ReSharper.Psi.Tree;
using JetBrains.ReSharper.Refactorings.ChangeSignature;
using JetBrains.ReSharper.Refactorings.ChangeSignature.Impl;
using JetBrains.Util;
using Newtonsoft.Json.Linq;

namespace ReSharperMcp.Tools
{
    /// <summary>
    /// ReSharper's Change Signature on a method, constructor or indexer: its model edited directly, conflicts searched
    /// first, and a solution transaction that a dry run or a refusal rolls back.
    /// </summary>
    public class ChangeSignatureTool : IMcpSelfTransactingWriteTool, IMcpEditTool
    {
        private readonly ISolution _solution;

        public ChangeSignatureTool(ISolution solution) => _solution = solution;

        public string Name => "change_signature";

        public string Description =>
            "Change a method's, constructor's or indexer's signature through ReSharper's Change Signature, updating "
            + "every call and override: rename it ('name'), change its return type ('returnType'), and give the full "
            + "new parameter list in order ('parameters'). A listed parameter that exists keeps its arguments (rename "
            + "it with 'newName', retype it with 'type'); a new one needs 'type' and the 'value' existing calls pass; "
            + "an unlisted one is removed with its arguments. Conflicts stop the change unless 'force' is true. Set "
            + "'dryRun' to see the new signature and the conflicts without changing code. Check with inspect_code, minSeverity 'error', wait 60.";

        public object InputSchema => new
        {
            type = "object",
            properties = new
            {
                symbolName = new { type = "string", description = "Method to change (e.g. 'MyClass.MyMethod'). Alternative to filePath+line+column." },
                kind = new { type = "string", description = "Filter by symbol kind when using symbolName, e.g. 'method'." },
                filePath = new { type = "string", description = "Path to the file containing the method" },
                line = new { type = "integer", description = "1-based line number" },
                column = new { type = "integer", description = "1-based column number" },
                name = new { type = "string", description = "New name. Omit to keep it." },
                returnType = new { type = "string", description = "New return type, as written in code. Omit to keep it." },
                parameters = new
                {
                    type = "array",
                    description = "The complete new parameter list, in order. Omit to keep the parameters.",
                    items = new
                    {
                        type = "object",
                        properties = new
                        {
                            name = new { type = "string", description = "An existing parameter's name, or the new parameter's name." },
                            newName = new { type = "string", description = "Rename an existing parameter." },
                            type = new { type = "string", description = "Type as written in code: required for a new parameter, changes an existing one." },
                            value = new { type = "string", description = "For a new parameter: the expression existing calls pass." }
                        },
                        required = new[] { "name" }
                    }
                },
                dryRun = new { type = "boolean", description = "Report the new signature and conflicts without changing code. Default: false." },
                force = new { type = "boolean", description = "Change even when ReSharper reports conflicts. Default: false." }
            }
        };

        public object Execute(JObject arguments)
        {
            var dryRun = arguments["dryRun"]?.Value<bool>() ?? false;
            var force = arguments["force"]?.Value<bool>() ?? false;
            var (element, error) = PsiHelpers.ResolveFromArgs(
                _solution,
                arguments["symbolName"]?.ToString(),
                arguments["kind"]?.ToString(),
                arguments["filePath"]?.ToString(),
                arguments["line"]?.Value<int>() ?? 0,
                arguments["column"]?.Value<int>() ?? 0);

            if (error != null) return error;
            var display = PsiHelpers.MemberName(element);
            // As ReSharper's workflow does: an override or implementation changes from the member it overrides.
            if (element is IOverridableMember overridable)
            {
                using var overridden = CompilationContexts.For(element);
                var roots = OverridableMemberExtensions.GetRootSuperMembers(overridable, true);
                if (roots.Count > 1)
                    return new
                    {
                        error = $"'{display}' implements several members; change one of them instead: "
                                + string.Join(", ", roots.Select(root => PsiHelpers.MemberName(root.Member)))
                    };
                if (roots.Count == 1)
                    element = roots[0].Member;
            }

            if (!(element is IParametersOwner owner) || !ChangeSignatureRefactoring.IsAvailable(owner))
                return new { error = $"Change Signature is not available for {element.GetElementType().PresentableName} '{display}'." };
            display = PsiHelpers.MemberName(element);

            using var context = CompilationContexts.For(element);
            var model = ClrChangeSignatureModel.CreateModel(owner, NullProgressIndicator.Create());
            if (model == null || !model.CanChangeSignature())
                return new { error = $"The signature of '{display}' cannot be changed." };

            if (arguments["name"]?.ToString() is { Length: > 0 } name)
            {
                if (!model.CanChangeName())
                    return new { error = $"The name of '{display}' cannot be changed." };
                model.Name = name;
            }

            if (arguments["returnType"]?.ToString() is { Length: > 0 } returnType)
            {
                if (!model.CanChangeType())
                    return new { error = $"'{display}' has no return type to change." };
                if (Invalid(model, returnType, false) is { } message)
                    return new { error = $"Return type '{returnType}': {message}" };
                model.ReturnTypeName = returnType;
            }

            if (arguments["parameters"] is JArray parameters && Rearrange(model, parameters) is { } invalid)
                return new { error = invalid };

            var (file, line) = PsiHelpers.Declaration(element);
            var text = new StringBuilder()
                .Append("change signature of ").Append(display).Append("  ").Append(SolutionRoot.Of(_solution).Relative(file)).Append(':').Append(line).AppendLine()
                .Append("new signature: ").AppendLine(Regex.Replace(model.GetPreview(), @"\s*\n\s*", " ").Replace("( ", "(").Replace(" )", ")"));

            using var transaction = _solution.CreateTransactionCookie(DefaultAction.Rollback, "ReSharperMcp.change_signature", NullProgressIndicator.Create());
            var refactoring = new ChangeSignatureRefactoring(model);
            var conflicts = RefactoringConflicts.Lines(refactoring.GetConflictSearcher()?.SearchConflicts(NullProgressIndicator.Create(), false), _solution);
            if (conflicts == null)
                return text.Append("not changed: ReSharper could not check for conflicts.").ToString();
            conflicts.AddRange(RemovedButUsed(owner, model));
            if (conflicts.Count > 0)
            {
                text.AppendLine($"conflicts ({conflicts.Count}):");
                foreach (var conflict in conflicts)
                    text.Append("  ").AppendLine(conflict);
            }

            if (dryRun)
                return text.Append("dry run: nothing changed.").ToString();
            if (conflicts.Count > 0 && !force)
                return text.Append("not changed: resolve the conflicts first, or pass force: true.").ToString();

            // The PSI changes roll back when Execute throws, as in ReSharper's refactoring executer.
            if (!PsiHelpers.ExecuteConditionally(_solution.GetPsiServices(), () =>
                {
                    refactoring.Execute(NullProgressIndicator.Create());
                    return true;
                }, "ReSharperMcp.change_signature"))
                return text.Append("not changed: ReSharper did not complete the refactoring.").ToString();
            var committed = PsiHelpers.Committed(transaction.Commit(NullProgressIndicator.Create()));
            if (!committed.Successful)
                return text.Append($"not changed: the change could not be committed. {committed.EnsureWritableMessage}").ToString();

            return text.Append("changed.").ToString();
        }

        /// <summary>
        /// Removed parameters the body still uses. ReSharper's conflict search does not report them, and the change
        /// would leave code that does not compile.
        /// </summary>
        private IEnumerable<string> RemovedButUsed(IParametersOwner owner, ClrChangeSignatureModel model)
        {
            // By position: overrides and implementations lose the same parameter, whatever they call it.
            var kept = new HashSet<int>(model.ChangeSignatureParameters
                .Where(parameter => parameter.OriginalParameterIndex >= 0)
                .Select(parameter => parameter.OriginalParameterIndex));
            var root = SolutionRoot.Of(_solution);
            var removed = model.AllParametersOwners.Select(instance => instance.Element).Append(owner).Distinct()
                .SelectMany(member => member.Parameters.Where((_, index) => !kept.Contains(index)).Select(parameter => (member, parameter)));
            foreach (var (member, parameter) in removed)
            {
                // Only uses inside the member after its name: not a doc comment's <param>, not a named argument.
                var bodies = member.GetDeclarations()
                    .Select(declaration => (all: TreeNodeExtensions.GetDocumentRange(declaration), name: declaration.GetNameDocumentRange()))
                    .Where(ranges => ranges.all.IsValid() && ranges.name.IsValid())
                    .ToList();
                var uses = new List<(string file, int line)>();
                _solution.GetPsiServices().Finder.FindReferences(
                    parameter,
                    SearchDomainFactory.Instance.CreateSearchDomain(member.GetSourceFiles()),
                    new FindResultConsumer(result =>
                    {
                        if (result is FindResultReference reference && reference.Reference.GetTreeNode() is { } node
                            && node.GetSourceFile() is { } file && TreeNodeExtensions.GetDocumentRange(node) is var range && range.IsValid()
                            && bodies.Any(body => body.all.Contains(range) && range.StartOffset >= body.name.EndOffset))
                            uses.Add((file.GetLocation().FullPath, PsiHelpers.GetLineColumn(range.StartOffset).line));
                        return FindExecution.Continue;
                    }),
                    NullProgressIndicator.Create());
                if (uses.Count > 0)
                    yield return $"error: removed parameter '{parameter.ShortName}' is still used in the body  "
                                 + $"{root.Relative(uses.OrderBy(use => use.file).ThenBy(use => use.line).First().file)}:"
                                 + uses.OrderBy(use => use.file).ThenBy(use => use.line).First().line;
            }
        }

        /// <summary>Makes the model's parameters the given list; returns an error, or null.</summary>
        private static string Rearrange(ClrChangeSignatureModel model, JArray wanted)
        {
            var existing = model.ChangeSignatureParameters.ToDictionary(parameter => parameter.OriginalParameterName);
            var names = wanted.Select(item => item["name"]?.ToString()).ToList();
            if (names.Any(string.IsNullOrEmpty))
                return "Every item of 'parameters' needs a 'name'.";
            if (names.Distinct().Count() != names.Count)
                return "A name appears twice in 'parameters'.";

            foreach (var parameter in model.ChangeSignatureParameters.Reverse().Where(parameter => !names.Contains(parameter.OriginalParameterName)).ToList())
                model.RemoveAt(model.GetIndex(parameter));

            var order = new List<ClrChangeSignatureParameter>();
            foreach (var item in wanted)
            {
                var parameterName = item["name"].ToString();
                var type = item["type"]?.ToString();
                var value = item["value"]?.ToString();
                if (!string.IsNullOrEmpty(type) && Invalid(model, type, true) is { } typeProblem)
                    return $"Parameter '{parameterName}', type '{type}': {typeProblem}";
                if (!existing.TryGetValue(parameterName, out var parameter))
                {
                    if (string.IsNullOrEmpty(type) || string.IsNullOrEmpty(value))
                        return $"New parameter '{parameterName}' needs 'type' and 'value' (the expression existing calls pass).";
                    if (!model.IsValidExpression(value))
                        return $"New parameter '{parameterName}': '{value}' is not a valid expression.";

                    var added = model.Add(model.ChangeSignatureParameters.Length);
                    parameter = model.ChangeSignatureParameters[added];
                    parameter.ParameterName = parameterName;
                    parameter.SetDefault(DefaultParameterChoice.SpecifyValue, value);
                }
                else if (!string.IsNullOrEmpty(value))
                    return $"'value' is only for new parameters; '{parameterName}' exists.";

                if (item["newName"]?.ToString() is { Length: > 0 } newName)
                    parameter.ParameterName = newName;
                if (!string.IsNullOrEmpty(type))
                    parameter.TypeName = type;

                order.Add(parameter);
            }

            // MoveTo takes original positions; MoveUp takes current ones.
            for (var index = 0; index < order.Count; index++)
                for (var current = model.GetIndex(order[index]); current > index; current--)
                    model.MoveUp(current);
            if (!order.SequenceEqual(model.ChangeSignatureParameters))
                return "ReSharper could not put the parameters in the given order.";

            // What the Change Signature dialog checks before it lets the refactoring run.
            for (var index = 0; index < order.Count; index++)
            {
                if (order[index].IsParams && index != order.Count - 1)
                    return $"A params parameter ('{order[index].ParameterName}') must be the last one.";
                if (index > 0 && order[index - 1].IsOptional && !order[index].IsOptional && !order[index].IsParams)
                    return $"Required parameter '{order[index].ParameterName}' cannot follow optional parameter '{order[index - 1].ParameterName}'.";
            }

            return null;
        }

        /// <returns>Why the type name does not resolve, or null.</returns>
        private static string Invalid(ClrChangeSignatureModel model, string type, bool isParameter)
        {
            var (message, _) = model.ValidateTypeName(type, isParameter);
            return string.IsNullOrEmpty(message) ? null : message;
        }
    }
}
