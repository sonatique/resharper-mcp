using System.Collections.Generic;
using System.Linq;
using System.Text;
using JetBrains.Application.DataContext;
using JetBrains.Application.Progress;
using JetBrains.Lifetimes;
using JetBrains.ProjectModel;
using JetBrains.ProjectModel.DataContext;
using JetBrains.ReSharper.Feature.Services.ValueTracking.Engine;
using JetBrains.ReSharper.Feature.Services.ValueTracking.Impl;
using JetBrains.ReSharper.Feature.Services.ValueTracking.Model;
using JetBrains.ReSharper.Feature.Services.ValueTracking.Nodes;
using JetBrains.ReSharper.Psi;
using JetBrains.ReSharper.Psi.DataContext;
using JetBrains.ReSharper.Psi.Tree;
using Newtonsoft.Json.Linq;

namespace ReSharperMcp.Tools
{
    /// <summary>
    /// ReSharper's Value Origin and Value Destination, started from a data context the way ReSharper's own
    /// <c>ValueTrackingTestBase</c> starts them.
    /// </summary>
    public class ValueTrackingTool : IMcpTool
    {
        private const int NodeBudget = 300;
        private const int MaxDepthCap = 6;

        private readonly ISolution _solution;
        private readonly ValueTrackingDirections _direction;

        public ValueTrackingTool(ISolution solution, ValueTrackingDirections direction)
        {
            _solution = solution;
            _direction = direction;
        }

        private bool IsOrigin => _direction == ValueTrackingDirections.Up;

        public string Name => IsOrigin ? "value_origin" : "value_destination";

        public string Description =>
            (IsOrigin
                ? "Where the values of a symbol come from (ReSharper's Value Origin): the tree of assignments, "
                  + "initializers, arguments and returns that feed a field, property, parameter, local or method "
                  + "result, back to constants and default values. "
                : "Where the values of a symbol go (ReSharper's Value Destination): the tree of reads, arguments, "
                  + "assignments and returns that carry a field, property, parameter, local or method result onward. ")
            + "One line per node, indented by depth: ReSharper's text for the expression or declaration and its "
            + "'path:line'. A node reached again along another path is marked '(expanded above)' and not repeated. "
            + "Provide either symbolName or filePath+line+column. Depth is bounded by maxDepth (default 3, capped at "
            + "6) and a node budget.";

        public object InputSchema => new
        {
            type = "object",
            properties = new
            {
                symbolName = new { type = "string", description = "Symbol to track (e.g. 'MyClass.MyField', 'MyClass.MyMethod'). Alternative to filePath+line+column." },
                kind = new { type = "string", description = "Filter by symbol kind when using symbolName: 'method', 'property', 'field', 'event'." },
                filePath = new { type = "string", description = "Path to the file containing the symbol or a usage of it" },
                line = new { type = "integer", description = "1-based line number" },
                column = new { type = "integer", description = "1-based column number" },
                maxDepth = new { type = "integer", description = "How many levels deep to expand (default 3, capped at 6)." }
            }
        };

        public object Execute(JObject arguments)
        {
            var maxDepth = arguments["maxDepth"]?.Value<int>() ?? 3;
            if (maxDepth < 1) maxDepth = 1;
            if (maxDepth > MaxDepthCap) maxDepth = MaxDepthCap;

            var (element, error) = PsiHelpers.ResolveFromArgs(
                _solution,
                arguments["symbolName"]?.ToString(),
                arguments["kind"]?.ToString(),
                arguments["filePath"]?.ToString(),
                arguments["line"]?.Value<int>() ?? 0,
                arguments["column"]?.Value<int>() ?? 0);

            if (error != null) return error;
            using var context = CompilationContexts.For(element);

            var unavailable = $"{(IsOrigin ? "Value Origin" : "Value Destination")} is not available for "
                              + $"{element.GetElementType().PresentableName} '{element.ShortName}'";

            // The engine tracks only elements declared in source, and starts only when the context also names a
            // project file.
            var projectFile = element.GetSourceFiles().Select(file => file.ToProjectFile()).FirstOrDefault(file => file != null);
            if (projectFile == null)
                return new { error = $"{unavailable}: it is not declared in a source file of this solution." };

            using var lifetime = new LifetimeDefinition();
            var rules = DataRules
                .AddRule("ReSharperMcp", ProjectModelDataConstants.SOLUTION, _solution)
                .AddRule("ReSharperMcp", ProjectModelDataConstants.PROJECT_MODEL_ELEMENT, (IProjectModelElement)projectFile)
                .AddRule("ReSharperMcp", PsiDataConstants.DECLARED_ELEMENTS, new[] { element }.ToDeclaredElementsDataConstant());
            var dataContext = _solution.GetComponent<DataContexts>().CreateWithoutDataRules(lifetime.Lifetime, rules);

            var session = ValueTrackingSessionEnvinonment.CreateEnvoronmentFromContext(dataContext, _direction, out var text);
            if (session?.RootNode == null)
                return new { error = unavailable + (string.IsNullOrEmpty(text) ? "." : $": {text}") };

            var walk = new Walk
            {
                Model = new ValueTrackingFilteredModel(session, new ValueTrackingNodesFilter()),
                Root = SolutionRoot.Of(_solution),
                Budget = NodeBudget,
                MaxDepth = maxDepth
            };
            var output = new StringBuilder()
                .Append(IsOrigin ? "value origin of " : "value destination of ")
                .Append(PsiHelpers.MemberName(element))
                .Append("  ").Append(walk.Location(session.RootNode)).AppendLine();

            if (walk.Write(output, session.RootNode, 1) == 0)
                output.AppendLine(IsOrigin ? "  (no origins found)" : "  (no destinations found)");
            if (walk.Budget < 0)
                output.AppendLine($"truncated: node budget of {NodeBudget} reached; start again from a deeper node.");
            else if (walk.DepthReached)
                output.AppendLine($"maxDepth {maxDepth} reached; raise it (up to {MaxDepthCap}) or start again from a leaf.");

            return output.ToString().TrimEnd();
        }

        private sealed class Walk
        {
            public ValueTrackingFilteredModel Model;
            public SolutionRoot Root;
            public int Budget;
            public int MaxDepth;
            public bool DepthReached;
            private readonly HashSet<string> _expanded = new HashSet<string>();

            public int Write(StringBuilder text, IValueTrackingNode node, int depth)
            {
                if (Model.CanBeExpanded(node))
                    Model.Expand(new[] { node }, NullProgressIndicator.Create());

                var lines = 0;
                // The filter leaves recursive nodes out, so a cycle ends as a leaf.
                foreach (var child in Model.GetChildren(node))
                {
                    if (--Budget < 0) break;
                    lines++;

                    var label = child.Presentation?.GetPresentationRichText(child)?.Text ?? child.GetType().Name;
                    var location = Location(child);
                    text.Append(' ', depth * 2).Append(label).Append(location.Length > 0 ? "  " + location : "");

                    // The engine reaches the same expression along several paths; expand it once.
                    var key = label + "@" + location;
                    if (_expanded.Contains(key))
                    {
                        text.AppendLine("  (expanded above)");
                        continue;
                    }

                    text.AppendLine();
                    if (depth >= MaxDepth || Budget <= 0)
                    {
                        DepthReached |= Model.CanBeExpanded(child);
                        continue;
                    }

                    _expanded.Add(key);
                    Write(text, child, depth + 1);
                }

                return lines;
            }

            /// <summary>'path:line' of the node's expression or declaration; empty in generated code without a location.</summary>
            public string Location(IValueTrackingNode node)
            {
                var source = node.SourceElement;
                var file = source?.GetSourceFile();
                if (file == null) return "";
                var range = TreeNodeExtensions.GetDocumentRange(source);
                return range.IsValid()
                    ? $"{Root.Relative(file.GetLocation().FullPath)}:{PsiHelpers.GetLineColumn(range.StartOffset).line}"
                    : "";
            }
        }
    }
}
