using System;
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
using JetBrains.ReSharper.Psi;
using JetBrains.ReSharper.Psi.CSharp;
using JetBrains.ReSharper.Psi.CSharp.Tree;
using JetBrains.ReSharper.Psi.CSharp.Util;
using JetBrains.ReSharper.Psi.Naming.Impl;
using JetBrains.ReSharper.Psi.Resolve;
using JetBrains.ReSharper.Psi.Transactions;
using JetBrains.ReSharper.Psi.Tree;
using JetBrains.ReSharper.Refactorings.CSharp.ExtractMethod2.Common;
using JetBrains.ReSharper.Refactorings.CSharp.ExtractMethod2.FromExpression;
using JetBrains.ReSharper.Refactorings.CSharp.ExtractMethod2.FromStatements;
using JetBrains.Util;
using JetBrains.Util.dataStructures.TypedIntrinsics;
using Newtonsoft.Json.Linq;

namespace ReSharperMcp.Tools
{
    /// <summary>
    /// ReSharper's Extract Method on C# statements or one expression, run through its workflow without the editor: the
    /// selection is given instead of read from the caret, the popup always picks a method, and the dialog's pages keep
    /// their defaults apart from the name.
    /// </summary>
    public class ExtractMethodTool : IMcpSelfTransactingWriteTool, IMcpEditTool
    {
        private readonly ISolution _solution;
        private readonly IComponentContainer _components;

        public ExtractMethodTool(ISolution solution, IComponentContainer components)
        {
            _solution = solution;
            _components = components;
        }

        public string Name => "extract_method";

        public string Description =>
            "Extract C# statements, or one expression, into a new method through ReSharper's Extract Method: the "
            + "selection becomes a call, the variables it reads become parameters, and values it sets that later code "
            + "reads come back as the return value or out parameters. Select with filePath, startLine and endLine "
            + "(whole lines), and startColumn/endColumn to select part of a line, such as an expression. 'name' "
            + "defaults to ReSharper's suggestion. Conflicts are listed, and nothing changes unless 'force' is true. "
            + "Set 'dryRun' to see the new method without changing code. Check with get_file_errors.";

        public object InputSchema => new
        {
            type = "object",
            properties = new
            {
                filePath = new { type = "string", description = "Path to the C# file" },
                startLine = new { type = "integer", description = "1-based first line of the selection" },
                endLine = new { type = "integer", description = "1-based last line of the selection" },
                startColumn = new { type = "integer", description = "1-based column of the first selected character. Default: the line's first non-blank character." },
                endColumn = new { type = "integer", description = "1-based column of the last selected character. Default: the end of the line." },
                name = new { type = "string", description = "Name of the new method. Default: ReSharper's suggestion." },
                dryRun = new { type = "boolean", description = "Report the new method and the conflicts without changing any code. Default: false." },
                force = new { type = "boolean", description = "Extract even when ReSharper reports conflicts. Default: false." }
            },
            required = new[] { "filePath", "startLine", "endLine" }
        };

        public object Execute(JObject arguments)
        {
            var filePath = arguments["filePath"]?.ToString();
            var startLine = arguments["startLine"]?.Value<int>() ?? 0;
            var endLine = arguments["endLine"]?.Value<int>() ?? 0;
            var startColumn = arguments["startColumn"]?.Value<int>() ?? 0;
            var endColumn = arguments["endColumn"]?.Value<int>() ?? 0;
            var name = arguments["name"]?.ToString().Trim();
            var dryRun = arguments["dryRun"]?.Value<bool>() ?? false;
            var force = arguments["force"]?.Value<bool>() ?? false;

            var resolved = PsiHelpers.ResolveFile(_solution, filePath);
            if (!resolved.IsFound)
                return new { error = resolved.Error };
            var sourceFile = resolved.SourceFile;
            if (PsiHelpers.GetPsiFile(sourceFile) is not ICSharpFile psiFile)
                return new { error = "Extract Method works on C# files." };
            var document = sourceFile.Document;
            var lineCount = (int)document.GetLineCount();
            if (startLine < 1 || endLine < startLine || endLine > lineCount)
                return new { error = $"Pass startLine and endLine between 1 and {lineCount}, startLine first." };
            if (!string.IsNullOrEmpty(name) && (name.Contains('.') || !NamingUtil.IsValidQualifiedName(name, CSharpLanguage.Instance, CLRDeclaredElementType.METHOD)))
                return new { error = $"'{name}' is not a valid method name." };

            var range = Selection(document, startLine, startColumn, endLine, endColumn);
            if (range.IsEmpty)
                return new { error = "The selection holds no code." };
            var documentRange = new DocumentRange(document, range);
            var root = SolutionRoot.Of(_solution);
            var where = $"{root.Relative(sourceFile.GetLocation().FullPath)}:{startLine}" + (endLine > startLine ? $"-{endLine}" : "");

            using var context = CompilationContexts.For(sourceFile);
            using var lifetime = new LifetimeDefinition();
            var pi = NullProgressIndicator.Create();
            CSharpExtractMethodWorkflowBase workflow;
            string what;
            if (StatementUtil.GetStatementsRange(_solution, documentRange) is { } statements)
            {
                workflow = new FromStatements(_solution, statements) { WorkflowExecuterLifetime = lifetime.Lifetime };
                what = "statements";
            }
            else if (Expression(psiFile, documentRange) is { } expression)
            {
                workflow = new FromExpression(_solution, expression) { WorkflowExecuterLifetime = lifetime.Lifetime };
                what = "expression";
            }
            else
                return new { error = $"{where} does not select whole statements or one whole expression: '{PsiHelpers.TruncateSnippet(document.GetText(range), 120)}'." };

            // Only the overrides below read it.
            var dataContext = HeadlessContext.Create(_solution, _components, new IProjectModelElement[0], lifetime.Lifetime);
            if (!workflow.Initialize(dataContext))
                return new { error = $"Extract Method is not available for the {what} at {where}." };
            if (!workflow.IsValid())
                return new { error = $"ReSharper cannot extract the {what} at {where}: control leaves the selection to more than one place, or enters it other than at the start." };
            for (var page = workflow.FirstPendingRefactoringPage; page != null; page = page.Commit(pi))
                if (!page.Initialize(pi))
                    return new { error = $"Extract Method stopped at '{page.Title}'." };
            if (!string.IsNullOrEmpty(name))
                workflow.Model.MethodName = name;

            var text = new StringBuilder().Append("extract method from the ").Append(what).Append(" at ").AppendLine(where);
            foreach (var previewLine in (workflow.Model.GetPreviewElement() ?? "").Trim().Split('\n'))
                text.Append("  ").AppendLine(previewLine.TrimEnd());
            using var transaction = _solution.CreateTransactionCookie(DefaultAction.Rollback, "ReSharperMcp.extract_method", pi);
            var conflicts = RefactoringConflicts.Lines(workflow.ConflictSearcher?.SearchConflicts(pi, false), _solution);
            if (conflicts == null)
                return text.Append("not extracted: ReSharper could not check for conflicts.").ToString();

            // The dialog checks the name as it is typed, so this check runs on the change itself, which then stays only if it may.
            var executed = false;
            string created = null;
            var kept = PsiTransactionCookie.ExecuteConditionally(_solution.GetPsiServices(), () =>
            {
                executed = workflow.Execute(pi);
                if ((workflow as IExtractMethodWorkflowWithResults)?.Result?.ResultDeclarationPointer?.GetDeclaration()?.DeclaredElement is IMethod method)
                {
                    var (file, line) = PsiHelpers.Declaration(method);
                    created = file != null ? $"{method.ShortName}  {root.Relative(file)}:{line}" : method.ShortName;
                    if (Clash(method) is { } clash)
                        conflicts.Add(clash);
                }

                return executed && !dryRun && (force || conflicts.Count == 0);
            }, "ReSharperMcp.extract_method");

            if (conflicts.Count > 0)
            {
                text.AppendLine($"conflicts ({conflicts.Count}):");
                foreach (var conflict in conflicts)
                    text.Append("  ").AppendLine(conflict);
            }

            if (!executed)
                return text.Append("not extracted: ReSharper did not complete the refactoring.").ToString();
            if (dryRun)
                return text.Append("dry run: nothing changed.").ToString();
            if (!kept)
                return text.Append("not extracted: resolve the conflicts first, or pass force: true.").ToString();
            if (!workflow.PostExecute(pi))
                return text.Append("not extracted: ReSharper stopped after the change, which was rolled back.").ToString();
            var committed = transaction.Commit(pi);
            if (!committed.Successful)
                return text.Append($"not extracted: the change could not be committed. {committed.EnsureWritableMessage}").ToString();

            workflow.SuccessfulFinish(pi);
            return text.Append("extracted").Append(created != null ? $": {created}" : ".").ToString();
        }

        /// <summary>A member the new method cannot sit next to: one of the same name that is not an overload.</summary>
        private string Clash(IMethod method)
        {
            var type = method.GetContainingType();
            if (type == null)
                return null;
            var signature = new InvocableSignature(method, EmptySubstitution.INSTANCE, SignatureComparers.Strict);
            IDeclaredElement other = type.ShortName == method.ShortName
                ? type
                : type.GetMembers().FirstOrDefault(member => member.ShortName == method.ShortName && !Equals(member, method)
                    && (member is not IMethod overload
                        || InvocableSignature.CompareWithoutName(signature, new InvocableSignature(overload, EmptySubstitution.INSTANCE, SignatureComparers.Strict))));
            if (other == null)
                return null;
            var (file, line) = PsiHelpers.Declaration(other);
            var reason = other == type
                ? $"a member of '{type.ShortName}' cannot have its name"
                : other is IMethod
                    ? $"'{type.ShortName}' already has a method '{method.ShortName}' with the same parameters"
                    : $"'{type.ShortName}' already has a {other.GetElementType().PresentableName} '{method.ShortName}'";
            return $"error: {reason}" + (file != null ? $"  {SolutionRoot.Of(_solution).Relative(file)}:{line}" : "");
        }

        /// <summary>The selected text range, without the blanks around it.</summary>
        private static TextRange Selection(IDocument document, int startLine, int startColumn, int endLine, int endColumn)
        {
            var firstLineStart = document.GetLineStartOffset((Int32<DocLine>)(startLine - 1));
            var firstLineEnd = document.GetLineEndOffsetNoLineBreak((Int32<DocLine>)(startLine - 1));
            var lastLineStart = document.GetLineStartOffset((Int32<DocLine>)(endLine - 1));
            var lastLineEnd = document.GetLineEndOffsetNoLineBreak((Int32<DocLine>)(endLine - 1));
            var start = startColumn > 0 ? Math.Min(firstLineStart + startColumn - 1, firstLineEnd) : firstLineStart;
            var end = endColumn > 0 ? Math.Min(lastLineStart + endColumn, lastLineEnd) : lastLineEnd;
            var text = document.GetText(new TextRange(start, Math.Max(start, end)));
            var leading = text.Length - text.TrimStart().Length;
            var trimmed = text.Trim().Length;
            return new TextRange(start + leading, start + leading + trimmed);
        }

        /// <summary>The expression that covers exactly the selection.</summary>
        private static ICSharpExpression Expression(ICSharpFile file, DocumentRange selection)
        {
            var range = file.Translate(selection);
            if (!range.IsValid())
                return null;
            for (var node = file.FindNodeAt(range); node != null; node = node.Parent)
            {
                var nodeRange = node.GetTreeTextRange();
                if (nodeRange != range)
                    return null;
                if (node is ICSharpExpression expression)
                    return expression;
            }

            return null;
        }

        /// <summary>The method among the kinds the editor would offer in a popup (method, property, local function).</summary>
        private static T Method<T>(IReadOnlyList<T> occurrences) =>
            occurrences.FirstOrDefault(occurrence => occurrence is ExtractMethodPopupOccurrence { EntityKind: ExtractedEntityKind.Method });

        private sealed class FromStatements : CSharpExtractMethodFromStatementsWorkflow
        {
            private readonly ICSharpStatementsRange _statements;

            public FromStatements(ISolution solution, ICSharpStatementsRange statements) : base(solution, "ReSharperMcp.ExtractMethod") =>
                _statements = statements;

            public override bool IsAvailable(IDataContext context) => IsAvailable(_statements);

            public override T ShowOccurrences<T>(IReadOnlyList<T> occurrences, IDataContext context, CustomHighlightingKind kind, string id) =>
                Method(occurrences);
        }

        private sealed class FromExpression : CSharpExtractMethodFromExpressionWorkflow
        {
            private readonly ICSharpExpression _expression;

            public FromExpression(ISolution solution, ICSharpExpression expression) : base(solution, "ReSharperMcp.ExtractMethod") =>
                _expression = expression;

            public override bool IsAvailable(IDataContext context) => IsAvailable(_expression);

            public override T ShowOccurrences<T>(IReadOnlyList<T> occurrences, IDataContext context, CustomHighlightingKind kind, string id) =>
                Method(occurrences);
        }
    }
}
