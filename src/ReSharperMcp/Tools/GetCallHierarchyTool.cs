using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text;
using JetBrains.Application.Progress;
using JetBrains.DocumentModel;
using JetBrains.ProjectModel;
using JetBrains.ReSharper.Feature.Services.CallHierarchy;
using JetBrains.ReSharper.Feature.Services.CallHierarchy.FindResults;
using JetBrains.ReSharper.Feature.Services.Util;
using JetBrains.ReSharper.Psi;
using JetBrains.ReSharper.Psi.Resolve;
using JetBrains.ReSharper.Psi.Tree;
using Newtonsoft.Json.Linq;

namespace ReSharperMcp.Tools
{
    /// <summary>
    /// ReSharper's Inspect Incoming Calls and Outgoing Calls, expanded the way its call tree strategies expand them.
    /// </summary>
    public class GetCallHierarchyTool : IMcpTool
    {
        private const int NodeBudget = 300;
        private const int MaxDepthCap = 4;

        // Each expansion is a solution-wide search; stop expanding well before the request timeout.
        private static readonly TimeSpan TimeLimit = TimeSpan.FromSeconds(30);

        private readonly ISolution _solution;

        public GetCallHierarchyTool(ISolution solution) => _solution = solution;

        public string Name => "get_call_hierarchy";

        public string Description =>
            "Who calls a member ('incoming') or what it calls ('outgoing'), from ReSharper's own call tracking: calls "
            + "through interfaces and base members, constructors, property accessors, event subscriptions and "
            + "lambdas included. One line per caller or callee, indented by depth: incoming lines show the call site "
            + "'path:line', outgoing lines the callee's declaration and the calling lines. '(N calls)' when called "
            + "more than once. Outgoing virtual or interface calls list their implementations underneath. A member "
            + "already expanded earlier in the tree is not expanded again. Provide symbolName or filePath+line+column "
            + "plus 'direction'; pass 'symbols' for several in one call. Depth: maxDepth (default 2, capped at 4) and "
            + "a node budget. Outgoing calls into compiled code (including calls through compiled interfaces "
            + "such as IDisposable.Dispose) are counted, not listed, unless includeLibraries.";

        public object InputSchema => new
        {
            type = "object",
            properties = new
            {
                symbolName = new { type = "string", description = "Member to start from (e.g. 'MyClass.MyMethod', 'Namespace.MyClass.MyProperty'). Alternative to filePath+line+column." },
                kind = new { type = "string", description = "Filter by symbol kind when using symbolName: 'method', 'property', 'field', 'event'." },
                filePath = new { type = "string", description = "Path to the file containing the member or a usage of it" },
                line = new { type = "integer", description = "1-based line number" },
                column = new { type = "integer", description = "1-based column number" },
                direction = new { type = "string", description = "'incoming' (callers) or 'outgoing' (callees). Required." },
                maxDepth = new { type = "integer", description = "How many levels deep to expand (default 2, capped at 4)." },
                includeLibraries = new { type = "boolean", description = "Also list outgoing calls into compiled code (BCL, NuGet packages). Default: false; the footer counts them." },
                symbols = new
                {
                    type = "array",
                    description = "Several members in one call; each item has symbolName/kind or filePath/line/column. Top-level arguments apply to every item.",
                    items = new
                    {
                        type = "object",
                        properties = new
                        {
                            symbolName = new { type = "string" },
                            kind = new { type = "string" },
                            filePath = new { type = "string" },
                            line = new { type = "integer" },
                            column = new { type = "integer" }
                        }
                    }
                }
            },
            required = new[] { "direction" }
        };

        public object Execute(JObject arguments) =>
            ExecuteAll(arguments, Stopwatch.StartNew());

        // One clock for the whole batch, so that several items stay inside the request timeout.
        private object ExecuteAll(JObject arguments, Stopwatch watch) =>
            ToolBatch.Of(arguments, "symbols", item: "symbolName")?.Run(item => ExecuteSingle(item, watch))
            ?? ExecuteSingle(arguments, watch);

        private object ExecuteSingle(JObject arguments, Stopwatch watch)
        {
            var direction = arguments["direction"]?.ToString()?.Trim().ToLowerInvariant();
            if (direction != "incoming" && direction != "outgoing")
                return new { error = "Provide 'direction' as either 'incoming' or 'outgoing'." };

            var maxDepth = arguments["maxDepth"]?.Value<int>() ?? 2;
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
            if (!(element is ITypeMember) || element is ITypeElement)
                return new
                {
                    error = $"'{element.ShortName}' is a {element.GetElementType().PresentableName}; call hierarchy "
                            + "needs a method, constructor, property, indexer, event or field."
                };

            using var context = CompilationContexts.For(element);
            var incoming = direction == "incoming";
            var psi = _solution.GetPsiServices();
            var walk = new Walk
            {
                Finder = CallHierarchyFinder.GetInstance(
                    new CachingFinder(psi, psi.SearchDomainFactory.CreateSearchDomain(_solution, false))),
                Root = SolutionRoot.Of(_solution),
                Budget = NodeBudget,
                MaxDepth = maxDepth,
                Watch = watch,
                IncludeLibraries = arguments["includeLibraries"]?.Value<bool>() ?? false
            };

            var start = new DeclaredElementInstance<IDeclaredElement>(element);
            var text = new StringBuilder()
                .Append(incoming ? "incoming calls of " : "outgoing calls of ")
                .Append(PsiHelpers.GetQualifiedName(element))
                .Append("  ").Append(walk.Declaration(element)).AppendLine();

            walk.Path.Add(element);
            walk.Expanded.Add(element);
            var results = incoming
                ? walk.Finder.FindIncoming(start, NullProgressIndicator.Create())
                : walk.Finder.FindOutgoing(start, NullProgressIndicator.Create());
            var lines = walk.Write(text, results, 1, incoming);

            if (lines == 0)
                text.AppendLine(incoming ? "  (no callers)" : "  (no calls into this solution's code)");
            if (walk.Hidden > 0)
                text.AppendLine($"{walk.Hidden} calls into compiled code not listed; includeLibraries: true lists them.");
            if (walk.TimedOut)
                text.AppendLine($"stopped expanding after {TimeLimit.TotalSeconds:0} s; start again from a deeper member or lower maxDepth.");
            else if (walk.Budget < 0)
                text.AppendLine($"truncated: node budget of {NodeBudget} reached; start again from a deeper member.");
            else if (walk.DepthReached)
                text.AppendLine($"maxDepth {maxDepth} reached; raise it (up to {MaxDepthCap}) or start again from a leaf.");

            return text.ToString().TrimEnd();
        }

        private sealed class Walk
        {
            public CallHierarchyFinder Finder;
            public SolutionRoot Root;
            public int Budget;
            public int MaxDepth;
            public bool IncludeLibraries;
            public int Hidden;
            public bool DepthReached;
            public bool TimedOut;
            public Stopwatch Watch;
            public readonly HashSet<IDeclaredElement> Path = new HashSet<IDeclaredElement>();
            public readonly HashSet<IDeclaredElement> Expanded = new HashSet<IDeclaredElement>();

            public int Write(StringBuilder text, IEnumerable<CallHierarchyFindResult> results, int depth, bool incoming)
            {
                var lines = 0;
                foreach (var group in results.GroupBy(result => result, Grouping.Instance).OrderBy(SortKey, Order.Instance))
                {
                    var first = group.First();
                    var element = ElementOf(first);
                    // A discard ('_ = ...') reaches the engine as an unresolved reference.
                    if (first is CallHierarchyFindResultOutgoingUnresolved && first.ReferenceElement?.GetText() == "_")
                        continue;
                    if (!incoming && !IncludeLibraries && IsCompiled(element))
                    {
                        Hidden += group.Count();
                        continue;
                    }

                    if (--Budget < 0) break;
                    lines++;

                    var indent = new string(' ', depth * 2);
                    text.Append(indent).Append(Label(first, element));

                    var sites = group.Select(result => result.ReferenceElement).Where(node => node != null)
                        .OrderBy(Key, Order.Instance).ToList();
                    var calls = sites.Select(Key).Distinct().Count();
                    if (incoming || element == null)
                        text.Append("  ").Append(Site(sites.FirstOrDefault()) ?? Declaration(element))
                            .Append(calls > 1 ? CallLines(sites) : "");
                    else
                        text.Append("  ").Append(Declaration(element)).Append(CallLines(sites));
                    if (calls > 1)
                        text.Append($"  ({calls} calls)");

                    // A virtual call node stands for its implementations, one of which may be the member itself.
                    // A subscription expands into whoever raises the event.
                    var frame = first switch
                    {
                        CallHierarchyFindResultOutgoingOverridableMember _ => null,
                        CallHierarchyFindResultIncomingEventSubscription subscription => subscription.EventInstance.Element,
                        _ => element
                    };
                    if (frame != null && Path.Contains(frame))
                    {
                        text.AppendLine("  (recursive)");
                        continue;
                    }

                    if (frame != null && Expanded.Contains(frame))
                    {
                        text.AppendLine("  (expanded above)");
                        continue;
                    }

                    text.AppendLine();
                    var expandable = first is CallHierarchyFindResultOutgoingOverridableMember
                                     || !(first is CallHierarchyFindResultOutgoingUnresolved) && !IsCompiled(element);
                    if (!expandable) continue;
                    if (depth >= MaxDepth)
                    {
                        DepthReached = true;
                        continue;
                    }

                    if (Watch.Elapsed > TimeLimit)
                    {
                        TimedOut = true;
                        continue;
                    }

                    var children = Expand(first);
                    if (children == null) continue;

                    if (frame != null) Expanded.Add(frame);
                    if (frame != null) Path.Add(frame);
                    Write(text, children, depth + 1, incoming);
                    if (frame != null) Path.Remove(frame);
                }

                return lines;
            }

            // The engine returns results in no fixed order; sort by file and line so output is stable.
            private static (string file, int line) SortKey(IGrouping<CallHierarchyFindResult, CallHierarchyFindResult> group)
            {
                var sites = group.Select(result => result.ReferenceElement).Where(node => node != null).ToList();
                if (sites.Count > 0)
                    return sites.Select(Key).OrderBy(key => key, Order.Instance).First();

                var declaration = DeclarationOf(ElementOf(group.First()));
                return declaration == null ? ("\uffff", 0) : Key(declaration.GetSourceFile(), declaration.GetNameDocumentRange());
            }

            private static (string file, int line) Key(ITreeNode node) =>
                Key(node.GetSourceFile(), TreeNodeExtensions.GetDocumentRange(node));

            private static (string file, int line) Key(IPsiSourceFile file, DocumentRange range) =>
                file != null && range.IsValid()
                    ? (file.GetLocation().FullPath, PsiHelpers.GetLineColumn(range.StartOffset).line)
                    : ("\uffff", 0);

            /// <summary>The first declaration in source; an accessor without one of its own is declared by its property.</summary>
            private static IDeclaration DeclarationOf(IDeclaredElement element)
            {
                if (element is IAccessor accessor && accessor.OwnerMember != null && accessor.GetDeclarations().Count == 0)
                    element = accessor.OwnerMember;
                return element?.GetDeclarations().FirstOrDefault(declaration => declaration.GetSourceFile() != null);
            }

            private ICollection<CallHierarchyFindResult> Expand(CallHierarchyFindResult result)
            {
                var pi = NullProgressIndicator.Create();
                switch (result)
                {
                    case CallHierarchyFindResultIncomingDeclaredElement caller:
                        return Finder.FindIncoming(caller.DeclaredElementInstance, pi);
                    case CallHierarchyFindResultIncomingEventSubscription subscription:
                        return Finder.FindIncoming(
                            new DeclaredElementInstance<IDeclaredElement>(
                                subscription.EventInstance.Element, subscription.EventInstance.Substitution), pi);
                    case CallHierarchyFindResultIncomingInitializerOwner owner:
                        return Finder.FindIncoming(owner.InitializerOwnerDeclaration, pi);
                    case CallHierarchyFindResultOutgoingOverridableMember virtualCall:
                        var site = virtualCall.ReferenceElement;
                        var rule = site?.Language.TypeConversionRule(site);
                        return rule == null
                            ? null
                            : Finder.FindImplementors(site.Language, rule, virtualCall.OverridableMemberInstance, pi);
                    case CallHierarchyFindResultOutgoingTypeParameterConstructor typeParameter:
                        return Finder.FindImplementingConstructors(typeParameter.TypeParameter, pi);
                    case CallHierarchyFindResultOutgoingExpression expression:
                        return Finder.FindOutgoing(expression.Expression, pi);
                    case CallHierarchyFindResultOutgoingDeclaredElement callee:
                        return Outgoing(callee.DeclaredElementInstance.Element, callee.DeclaredElementInstance.Substitution);
                    case CallHierarchyFindResultOutgoingImplementorMember implementation:
                        return Outgoing(implementation.DeclaredElementInstance.Element, implementation.DeclaredElementInstance.Substitution);
                    case CallHierarchyFindResultOutgoingImplicitConstructor constructor:
                        return Outgoing(constructor.DeclaredElementInstance.Element, constructor.DeclaredElementInstance.Substitution);
                }

                return null;
            }

            // Keeps the call's substitution, so generic callees expand with their type arguments.
            private ICollection<CallHierarchyFindResult> Outgoing(IDeclaredElement callee, ISubstitution substitution) =>
                IsCompiled(callee)
                    ? null
                    : Finder.FindOutgoing(new DeclaredElementInstance<IDeclaredElement>(callee, substitution), NullProgressIndicator.Create());

            private static bool IsCompiled(IDeclaredElement element) =>
                element != null && element.GetSourceFiles().IsEmpty;

            private static IDeclaredElement ElementOf(CallHierarchyFindResult result) => result switch
            {
                CallHierarchyFindResultIncomingDeclaredElement caller => caller.DeclaredElementInstance.Element,
                CallHierarchyFindResultIncomingEventSubscription subscription => subscription.ContainingElement,
                CallHierarchyFindResultIncomingInitializerOwner owner => owner.InitializerOwnerDeclaration.DeclaredElement,
                CallHierarchyFindResultOutgoingDeclaredElement callee => callee.DeclaredElementInstance.Element,
                CallHierarchyFindResultOutgoingOverridableMember virtualCall => virtualCall.OverridableMemberInstance.Element,
                CallHierarchyFindResultOutgoingImplementorMember implementation => implementation.DeclaredElementInstance.Element,
                CallHierarchyFindResultOutgoingImplicitConstructor constructor => constructor.DeclaredElementInstance.Element,
                _ => null
            };

            private static string Label(CallHierarchyFindResult result, IDeclaredElement element) => result switch
            {
                CallHierarchyFindResultIncomingEventSubscription subscription =>
                    $"{MemberName(element)} subscribes to {subscription.EventInstance.Element.ShortName}",
                CallHierarchyFindResultIncomingInitializerOwner _ => $"initializer of {MemberName(element)}",
                CallHierarchyFindResultOutgoingOverridableMember _ => $"{MemberName(element)} (virtual)",
                CallHierarchyFindResultOutgoingImplementorMember _ => $"implementation {MemberName(element)}",
                CallHierarchyFindResultOutgoingTypeParameterConstructor typeParameter => $"new {typeParameter.TypeParameter.ShortName}()",
                CallHierarchyFindResultOutgoingClosure _ => "lambda",
                CallHierarchyFindResultOutgoingQuery _ => "query",
                CallHierarchyFindResultOutgoingInitializer _ => "initializer",
                CallHierarchyFindResultOutgoingUnresolved unresolved => $"unresolved {PsiHelpers.TruncateSnippet(unresolved.ReferenceElement?.GetText(), 60)}",
                _ => MemberName(element)
            };

            private static string MemberName(IDeclaredElement element)
            {
                if (element == null) return "?";
                if (element is IAccessor accessor && accessor.OwnerMember != null)
                    return $"{MemberName(accessor.OwnerMember)} ({accessor.ShortName.Split('_')[0]})";
                if (!(element is ITypeMember))
                {
                    // Local functions: name them inside their member.
                    var owner = element.GetDeclarations().FirstOrDefault()?.GetContainingNode<ITypeMemberDeclaration>()?.DeclaredElement;
                    return owner == null ? element.ShortName : $"{MemberName(owner)}.{element.ShortName}";
                }

                var type = ((ITypeMember)element).GetContainingType();
                if (element is IConstructor) return $"new {type?.ShortName}";
                return type == null ? element.ShortName : $"{type.ShortName}.{element.ShortName}";
            }

            public string Declaration(IDeclaredElement element)
            {
                if (element == null) return "";
                var declaration = DeclarationOf(element);
                if (declaration == null) return "[compiled]";
                var (file, line) = Key(declaration.GetSourceFile(), declaration.GetNameDocumentRange());
                return line == 0 ? "[compiled]" : $"{Root.Relative(file)}:{line}";
            }

            private string Site(ITreeNode node)
            {
                var file = node?.GetSourceFile();
                if (file == null) return null;
                var range = TreeNodeExtensions.GetDocumentRange(node);
                return range.IsValid()
                    ? $"{Root.Relative(file.GetLocation().FullPath)}:{PsiHelpers.GetLineColumn(range.StartOffset).line}"
                    : null;
            }

            private static string CallLines(List<ITreeNode> sites)
            {
                var lines = sites
                    .Select(node => TreeNodeExtensions.GetDocumentRange(node))
                    .Where(range => range.IsValid())
                    .Select(range => PsiHelpers.GetLineColumn(range.StartOffset).line)
                    .Distinct()
                    .OrderBy(line => line)
                    .ToList();
                return lines.Count == 0 ? "" : "  at line " + string.Join(", ", lines.Take(5)) + (lines.Count > 5 ? ", ..." : "");
            }
        }

        private sealed class Order : IComparer<(string file, int line)>
        {
            public static readonly Order Instance = new Order();
            public int Compare((string file, int line) x, (string file, int line) y)
            {
                var byFile = string.CompareOrdinal(x.file, y.file);
                return byFile != 0 ? byFile : x.line.CompareTo(y.line);
            }
        }

        /// <summary>The grouping ReSharper's call tree uses: one node per caller or callee.</summary>
        private sealed class Grouping : IEqualityComparer<CallHierarchyFindResult>
        {
            public static readonly Grouping Instance = new Grouping();
            public bool Equals(CallHierarchyFindResult x, CallHierarchyFindResult y) => x != null && x.GroupingEquals(y);
            public int GetHashCode(CallHierarchyFindResult result) => result.GetGroupingHashCode();
        }
    }
}
