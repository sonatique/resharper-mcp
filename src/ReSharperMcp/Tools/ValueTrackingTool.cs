using System.Collections.Generic;
using System.Linq;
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
            + "Provide either symbolName or filePath+line+column. Depth is bounded by maxDepth (default 3, capped at "
            + "6) and a node budget; a node marked expandable was not expanded and may lead further.";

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

            var model = new ValueTrackingFilteredModel(session, new ValueTrackingNodesFilter());
            var budget = NodeBudget;
            var root = Describe(session.RootNode);
            root["children"] = Children(model, session.RootNode, maxDepth, ref budget);

            return new Dictionary<string, object>
            {
                ["symbol"] = element.ShortName,
                ["qualifiedName"] = PsiHelpers.GetQualifiedName(element),
                ["direction"] = IsOrigin ? "origin" : "destination",
                ["maxDepth"] = maxDepth,
                ["truncated"] = budget < 0,
                ["root"] = root
            };
        }

        private static List<object> Children(ValueTrackingFilteredModel model, IValueTrackingNode node, int depth, ref int budget)
        {
            var children = new List<object>();

            if (model.CanBeExpanded(node))
                model.Expand(new[] { node }, NullProgressIndicator.Create());

            // The filter leaves recursive nodes out, so a cycle ends as a leaf.
            foreach (var child in model.GetChildren(node))
            {
                if (--budget < 0) break;

                var entry = Describe(child);
                if (depth > 1 && budget > 0)
                    entry["children"] = Children(model, child, depth - 1, ref budget);
                else if (model.CanBeExpanded(child))
                    entry["expandable"] = true;
                children.Add(entry);
            }

            return children;
        }

        private static Dictionary<string, object> Describe(IValueTrackingNode node)
        {
            var entry = new Dictionary<string, object>
            {
                ["text"] = node.Presentation?.GetPresentationRichText(node)?.Text,
                ["kind"] = node.GetType().Name
            };

            var source = node.SourceElement;
            var sourceFile = source?.GetSourceFile();
            if (sourceFile != null)
            {
                var range = TreeNodeExtensions.GetDocumentRange(source);
                if (range.IsValid())
                {
                    var (line, column) = PsiHelpers.GetLineColumn(range.StartOffset);
                    entry["file"] = sourceFile.GetLocation().FullPath;
                    entry["line"] = line;
                    entry["column"] = column;
                }
            }

            return entry;
        }
    }
}
