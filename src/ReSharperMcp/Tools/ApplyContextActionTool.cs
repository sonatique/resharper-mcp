using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using JetBrains.Application.Progress;
using JetBrains.DocumentManagers.Transactions;
using JetBrains.DocumentModel;
using JetBrains.Lifetimes;
using JetBrains.ProjectModel;
using JetBrains.ReSharper.Feature.Services.Bulbs;
using JetBrains.ReSharper.Feature.Services.ContextActions;
using JetBrains.ReSharper.Psi;
using JetBrains.TextControl;
using JetBrains.TextControl.Transport;
using JetBrains.Util;
using JetBrains.Util.dataStructures.TypedIntrinsics;
using JetBrains.Util.Logging;
using Newtonsoft.Json.Linq;

namespace ReSharperMcp.Tools
{
    /// <summary>
    /// ReSharper's context actions (the bulb menu's actions that fix no issue) at a caret: listed in the background, the
    /// chosen one run on the main thread, in an editor no window shows.
    /// </summary>
    public class ApplyContextActionTool : IMcpAsyncTool, IMcpEditTool
    {
        private readonly ISolution _solution;

        public ApplyContextActionTool(ISolution solution) => _solution = solution;

        public string Name => "apply_context_action";

        public string Description =>
            "List or run ReSharper's context actions at a position: the bulb menu's actions that are not quick-fixes "
            + "(introduce or inline a type alias, convert a loop to LINQ, add a null check, split a declaration, ...). "
            + "Without 'action', lists them as 'index  ActionType: text'. With 'action' (a type or a text from the list) "
            + "or 'index', runs that one. Actions that ask for input in the editor (a name to type) keep their default. "
            + "Actions that open a dialog are left out: the refactoring tools run those. "
            + "Provide filePath + line + column (1-based), and endLine + endColumn for actions on a selection (introduce a "
            + "type alias: select the type). Check with inspect_code, minSeverity 'error', wait 60.";

        public object InputSchema => new
        {
            type = "object",
            properties = new
            {
                filePath = new { type = "string", description = "Path to the file" },
                line = new { type = "integer", description = "1-based line of the caret" },
                column = new { type = "integer", description = "1-based column of the caret" },
                endLine = new { type = "integer", description = "1-based line where a selection from line:column ends. Optional." },
                endColumn = new { type = "integer", description = "1-based column, exclusive, where the selection ends. Optional." },
                action = new { type = "string", description = "Action to run: its type (e.g. 'IntroduceTypeAliasAction') or its text, from the list. Optional." },
                index = new { type = "integer", description = "0-based index in the list of the action to run. Optional alternative to 'action'." }
            },
            required = new[] { "filePath", "line", "column" }
        };

        object IMcpTool.Execute(JObject arguments) =>
            throw new InvalidOperationException("Use the asynchronous tool dispatcher.");

        public async Task<object> ExecuteAsync(JObject arguments, McpToolExecution execution)
        {
            // The editor the actions read the caret from lives until the chosen one has run.
            using var lifetime = new LifetimeDefinition();
            return await execution.ReadThenMain<object>(scope =>
            {
                var result = Prepare(arguments, lifetime.Lifetime);
                return result is Func<object> apply ? scope.MainReadAction(() => { using (execution.Changing()) return apply(); }) : scope.Value(result);
            });
        }

        private object Prepare(JObject arguments, Lifetime lifetime)
        {
            var filePath = arguments["filePath"]?.ToString();
            var line = arguments["line"]?.Value<int>() ?? 0;
            var column = arguments["column"]?.Value<int>() ?? 0;
            var wanted = arguments["action"]?.ToString();
            var index = arguments["index"]?.Type == JTokenType.Integer ? arguments["index"].Value<int>() : (int?)null;
            if (string.IsNullOrEmpty(filePath) || line <= 0 || column <= 0)
                return new { error = "Provide 'filePath' + 'line' + 'column' (1-based)." };
            var resolved = PsiHelpers.ResolveFile(_solution, filePath);
            if (!resolved.IsFound)
                return new { error = resolved.Error };
            var sourceFile = resolved.SourceFile;
            var document = sourceFile.Document;
            var endLine = arguments["endLine"]?.Value<int>() ?? line;
            var endColumn = arguments["endColumn"]?.Value<int>() ?? column;
            int offset, end;
            try
            {
                offset = document.GetOffsetByCoords(new DocumentCoords((Int32<DocLine>)(line - 1), (Int32<DocColumn>)(column - 1)));
                end = document.GetOffsetByCoords(new DocumentCoords((Int32<DocLine>)(endLine - 1), (Int32<DocColumn>)(endColumn - 1)));
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                return new { error = $"No position {line}:{column} or {endLine}:{endColumn} in {filePath}." };
            }

            if (end < offset)
                return new { error = "The selection ends before it starts." };
            ITextControl textControl = new AnonymousTextControl(lifetime, default, document, new TransportTextControl(), Logger.GetLogger(typeof(ApplyContextActionTool)));
            if (end > offset)
                textControl.Selection.SetRange(new DocumentRange(document, new TextRange(offset, end)));
            else
                textControl.Caret.MoveTo(offset, CaretVisualPlacement.DontScrollIfVisible);
            var actions = new List<(string Type, string Text, IBulbAction Action)>();
            using (CompilationContexts.For(sourceFile))
            {
                var providers = _solution.GetComponent<IContextActionDataBuilders>().BuildCacheData(_solution, textControl);
                var available = _solution.GetComponent<IContextActionTable>()
                    .EnumerateAvailableContextActions(sourceFile, providers, _ => true, new UserDataHolder());
                foreach (var instance in available)
                {
                    var type = instance.ContextAction.GetType().Name;
                    foreach (var item in instance.ContextAction.CreateBulbItems() ?? Enumerable.Empty<JetBrains.ReSharper.Feature.Services.Intentions.IntentionAction>())
                    {
                        var itemText = item?.RichText?.Text ?? item?.BulbAction?.Text;
                        // A text ending in an ellipsis opens a dialog.
                        if (item?.BulbAction is { } action && itemText != null && !itemText.EndsWith("…") && !itemText.EndsWith("..."))
                            actions.Add((type, itemText, action));
                    }
                }
            }

            var at = $"{SolutionRoot.Of(_solution).Relative(sourceFile.GetLocation().FullPath)}:{line}:{column}";
            var list = new StringBuilder();
            for (var i = 0; i < actions.Count; i++)
                list.Append(i).Append("  ").Append(actions[i].Type).Append(": ").AppendLine(actions[i].Text);
            if (actions.Count == 0)
                return $"No context actions at {at}.";
            if (wanted == null && index == null)
                return $"context actions at {at} ({actions.Count}):\n{list}";

            int chosen;
            if (index != null)
            {
                if (index < 0 || index >= actions.Count)
                    return $"index {index} is out of range at {at}:\n{list}";
                chosen = index.Value;
            }
            else
            {
                var byText = actions.FindIndex(a => string.Equals(a.Text, wanted, StringComparison.OrdinalIgnoreCase));
                var byType = actions.Select((a, i) => (a, i)).Where(x => string.Equals(x.a.Type, wanted, StringComparison.OrdinalIgnoreCase)).Select(x => x.i).ToList();
                if (byText >= 0) chosen = byText;
                else if (byType.Count == 1) chosen = byType[0];
                else if (byType.Count > 1)
                    return $"'{wanted}' offers {byType.Count} actions at {at}; pass 'index' or the text of one:\n{list}";
                else
                    return $"No context action '{wanted}' at {at}:\n{list}";
            }

            var (actionType, text, bulbAction) = actions[chosen];
            Func<object> apply = () =>
            {
                // An IDE command runs an action inside a document transaction; some actions require one.
                using var transaction = _solution.CreateTransactionCookie(DefaultAction.Rollback, "ReSharperMcp.apply_context_action", NullProgressIndicator.Create());
                var before = document.GetText();
                bulbAction.Execute(_solution, textControl);
                var committed = PsiHelpers.Committed(transaction.Commit(NullProgressIndicator.Create()));
                if (!committed.Successful)
                    return $"{actionType}: {text}  {at}\nnot applied: the change could not be committed. {committed.EnsureWritableMessage}";
                return $"{actionType}: {text}  {at}\n" + (document.GetText() == before ? "applied; this file is unchanged (the change may be in other files)." : "applied.");
            };
            return apply;
        }
    }
}
