using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using JetBrains.Application;
using JetBrains.Application.Components;
using JetBrains.Application.DataContext;
using JetBrains.Application.Progress;
using JetBrains.DocumentModel;
using JetBrains.DocumentModel.DataContext;
using JetBrains.Lifetimes;
using JetBrains.ProjectModel;
using JetBrains.ProjectModel.DataContext;
using JetBrains.ReSharper.Feature.Services.Navigation;
using JetBrains.ReSharper.Feature.Services.Navigation.ContextNavigation;
using JetBrains.ReSharper.Feature.Services.Navigation.ReferencedCode;
using JetBrains.ReSharper.Feature.Services.Navigation.Requests;
using JetBrains.ReSharper.Feature.Services.Occurrences;
using JetBrains.ReSharper.Features.Navigation.Core.ContextNavigation.ContextSearches;
using JetBrains.ReSharper.Features.Navigation.Core.Navigation.GoToRelated;
using JetBrains.ReSharper.Psi;
using JetBrains.ReSharper.Psi.DataContext;
using JetBrains.ReSharper.Psi.Tree;
using JetBrains.Util;
using JetBrains.Util.dataStructures.TypedIntrinsics;
using Newtonsoft.Json.Linq;

namespace ReSharperMcp.Tools
{
    /// <summary>
    /// ReSharper's Navigate To menu, run through the context searches behind its entries.
    /// </summary>
    public class NavigateToTool : IMcpTool
    {
        private const int MaxPerTarget = 100;

        // Exposing and consuming APIs scan every referenced assembly; stop well before the request timeout.
        private static readonly TimeSpan TimeLimit = TimeSpan.FromSeconds(30);

        private static readonly string[] Targets =
        {
            "base", "derived", "implementations", "type", "overloads", "extension_methods", "exposing_apis",
            "consuming_apis", "referenced_code", "related_files"
        };

        private readonly ISolution _solution;
        private readonly IComponentContainer _components;

        /// <param name="components">The solution's container; searches look components up through the data context.</param>
        public NavigateToTool(ISolution solution, IComponentContainer components)
        {
            _solution = solution;
            _components = components;
        }

        public string Name => "navigate_to";

        public string Description =>
            "ReSharper's Navigate To for a symbol, one or several targets per call: 'base' (base types and the members "
            + "this one overrides or implements), 'derived' (inheritors and overriding members), 'implementations' "
            + "(concrete implementations only), 'type' (declaration of the symbol's type), 'overloads', "
            + "'extension_methods' (for a type), 'exposing_apis' (members that return or expose the type), "
            + "'consuming_apis' (members that take it), 'referenced_code' (symbols this one uses), 'related_files'. "
            + "Without 'target' it lists the targets available for the symbol. Each result is one 'Name  path:line' "
            + "or 'path:line: code' line; results in compiled code are counted, not listed, except for 'base' and "
            + "'type', unless includeLibraries. Provide symbolName or filePath+line+column; pass 'symbols' for several.";

        public object InputSchema => new
        {
            type = "object",
            properties = new
            {
                symbolName = new { type = "string", description = "Symbol to navigate from (e.g. 'MyClass', 'MyClass.MyMethod'). Alternative to filePath+line+column." },
                kind = new { type = "string", description = "Filter by symbol kind when using symbolName: 'type', 'method', 'property', 'field', 'event'." },
                filePath = new { type = "string", description = "Path to the file containing the symbol or a usage of it" },
                line = new { type = "integer", description = "1-based line number" },
                column = new { type = "integer", description = "1-based column number" },
                includeLibraries = new { type = "boolean", description = "Also list results in compiled code (BCL, NuGet packages) for targets other than 'base' and 'type'. Default: false; the header counts them." },
                target = new
                {
                    type = "string",
                    description = $"One target or a comma-separated list (an array works too): {string.Join(", ", Targets)}. Omit to list the available targets."
                },
                symbols = new
                {
                    type = "array",
                    description = "Several symbols in one call; each item has symbolName/kind or filePath/line/column. Top-level arguments apply to every item.",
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
            }
        };

        public object Execute(JObject arguments)
        {
            // One limit for the whole call, batch included; searches stop through their progress indicator.
            using var deadline = new LifetimeDefinition();
            using var timer = new Timer(_ => deadline.Terminate(), null, TimeLimit, Timeout.InfiniteTimeSpan);
            return ToolBatch.Of(arguments, "symbols", item: "symbolName")?.Run(item => ExecuteSingle(item, deadline.Lifetime))
                   ?? ExecuteSingle(arguments, deadline.Lifetime);
        }

        private object ExecuteSingle(JObject arguments, Lifetime deadline)
        {
            var requested = arguments["target"] switch
            {
                JArray array => array.Select(token => token.ToString()),
                JToken token => token.ToString().Split(','),
                null => Enumerable.Empty<string>()
            };
            var targets = requested.Select(target => target.Trim().ToLowerInvariant()).Where(target => target.Length > 0).Distinct().ToList();
            var unknown = targets.Where(target => !Targets.Contains(target)).ToList();
            if (unknown.Count > 0)
                return new { error = $"Unknown target '{string.Join("', '", unknown)}'. Targets: {string.Join(", ", Targets)}." };

            var (element, error) = PsiHelpers.ResolveFromArgs(
                _solution,
                arguments["symbolName"]?.ToString(),
                arguments["kind"]?.ToString(),
                arguments["filePath"]?.ToString(),
                arguments["line"]?.Value<int>() ?? 0,
                arguments["column"]?.Value<int>() ?? 0);

            if (error != null) return error;
            using var context = CompilationContexts.For(element);
            using var lifetime = new LifetimeDefinition();
            var search = new Search(_solution, _components, element, lifetime.Lifetime, deadline)
            {
                IncludeLibraries = arguments["includeLibraries"]?.Value<bool>() ?? false
            };

            var text = new StringBuilder().Append(Display(element)).Append("  ").Append(search.Location(element)).AppendLine();
            if (targets.Count == 0)
            {
                var available = Targets.Where(search.IsAvailable).ToList();
                text.Append("available targets: ").Append(available.Count == 0 ? "none" : string.Join(", ", available));
                return text.ToString();
            }

            foreach (var target in targets)
            {
                var lines = search.Run(target);
                var stopped = $"stopped after {TimeLimit.TotalSeconds:0} s; call it alone or on a narrower symbol";
                if (search.Stopped && lines == null)
                {
                    text.AppendLine($"{target}: {stopped}");
                    continue;
                }

                if (search.Stopped)
                    text.AppendLine($"{target}: partial, {stopped}");
                if (lines == null)
                {
                    text.AppendLine($"{target}: not available for this symbol");
                    continue;
                }

                text.AppendLine(search.Hidden > 0
                    ? $"{target} ({lines.Count}; {search.Hidden} more in compiled code, includeLibraries: true lists them):"
                    : $"{target} ({lines.Count}):");
                foreach (var line in lines.Take(MaxPerTarget))
                    text.Append("  ").AppendLine(line);
                if (lines.Count > MaxPerTarget)
                    text.AppendLine($"  ... {lines.Count - MaxPerTarget} more");
            }

            return text.ToString().TrimEnd();
        }

        private static string Display(IDeclaredElement element) =>
            element is ITypeElement type ? type.GetClrName().FullName.Replace('+', '.') : PsiHelpers.MemberName(element);

        private sealed class Search
        {
            private readonly ISolution _solution;
            private readonly IDeclaredElement _element;
            private readonly IProjectFile _projectFile;
            private readonly IDataContext _context;
            private readonly IFeaturePartsContainer _parts;
            private readonly SolutionRoot _root;
            private readonly HashSet<IDeclaredElement> _hidden = new HashSet<IDeclaredElement>();
            private bool _filter;
            private bool _symbols;

            private readonly Lifetime _deadline;
            private readonly IProgressIndicator _progress;

            public bool IncludeLibraries;
            public bool Stopped;
            public int Hidden => _hidden.Count;

            public Search(ISolution solution, IComponentContainer components, IDeclaredElement element, Lifetime lifetime, Lifetime deadline)
            {
                _deadline = deadline;
                _progress = NullProgressIndicator.Create(deadline);
                _solution = solution;
                _element = element;
                _root = SolutionRoot.Of(solution);
                _parts = solution.GetComponent<IFeaturePartsContainer>();
                _projectFile = element.GetSourceFiles().Select(file => file.ToProjectFile()).FirstOrDefault(file => file != null);

                // What the editor would supply with the caret on the symbol.
                var elements = new[] { element }.ToDeclaredElementsDataConstant();
                var rules = DataRules
                    .AddRule("ReSharperMcp", ProjectModelDataConstants.SOLUTION, solution)
                    .AddRule("ReSharperMcp", ApplicationDataConstants.ComponentContainerForFactoring, new ComponentContainerForFactoring(components))
                    .AddRule("ReSharperMcp", PsiDataConstants.DECLARED_ELEMENTS, elements)
                    .AddRule("ReSharperMcp", PsiDataConstants.DECLARED_ELEMENTS_FROM_ALL_CONTEXTS, elements);
                if (element is IClrDeclaredElement clr)
                    rules.AddRule("ReSharperMcp", PsiDataConstants.TYPE_OR_TYPE_MEMBER, clr);
                if (_projectFile != null)
                    rules.AddRule("ReSharperMcp", ProjectModelDataConstants.PROJECT_MODEL_ELEMENT, (IProjectModelElement)_projectFile);

                // Some searches (overloads, extension methods, APIs) read the caret and the node under it: put the caret
                // on the declaration's name.
                var declaration = PsiHelpers.SourceDeclaration(element);
                var name = declaration?.GetNameDocumentRange() ?? DocumentRange.InvalidRange;
                if (name.IsValid())
                {
                    rules.AddRule("ReSharperMcp", DocumentModelDataConstants.EDITOR_CONTEXT, new DocumentEditorContext(name.StartOffset));
                    var file = declaration.GetContainingFile();
                    var token = file?.FindTokenAt(file.Translate(name.StartOffset));
                    if (token != null)
                        rules.AddRule("ReSharperMcp", PsiDataConstants.SELECTED_TREE_NODES, (IEnumerable<ITreeNode>)new ITreeNode[] { token });
                }
                _context = solution.GetComponent<DataContexts>().CreateWithoutDataRules(lifetime, rules);
            }

            public bool IsAvailable(string target) => target switch
            {
                "base" => Any<IBaseContextSearch>(),
                "derived" => Any<IInheritorsContextSearch>(),
                "implementations" => Any<IImplementationContextSearch>(),
                "type" => Any<ITypeDeclarationContextSearch>(),
                "overloads" => Any<IOverloadsContextSearch>(),
                "extension_methods" => Any<IExtensionMethodsContextSearch>(),
                "exposing_apis" => Any<IExposingApiesContextSearch>(),
                "consuming_apis" => Any<IConsumingApiesContextSearch>(),
                "referenced_code" => Any<IReferencedCodeContextSearch>(),
                "related_files" => Run(target)?.Count > 0,
                _ => false
            };

            /// <returns><c>null</c> when ReSharper offers no such target for the symbol.</returns>
            public List<string> Run(string target)
            {
                _hidden.Clear();
                // Base types and the symbol's type are few and tell what the symbol is, compiled or not.
                _filter = !IncludeLibraries && target != "base" && target != "type";
                _symbols = target == "referenced_code";
                Stopped = _deadline.IsNotAlive;
                if (Stopped) return null;
                try
                {
                    var lines = Lines(target);
                    // A cancelled search can also return what it found so far.
                    Stopped = _deadline.IsNotAlive;
                    return lines;
                }
                catch (OperationCanceledException) when (_deadline.IsNotAlive)
                {
                    Stopped = true;
                    return null;
                }
            }

            private List<string> Lines(string target) => target switch
            {
                "base" => Request<IBaseContextSearch>(),
                "derived" => Request<IInheritorsContextSearch>(),
                "implementations" => Request<IImplementationContextSearch>(),
                "type" => Request<ITypeDeclarationContextSearch>(),
                "referenced_code" => Request<IReferencedCodeContextSearch>(),
                "overloads" => Ranges(Available<IOverloadsContextSearch>().SelectMany(search => search.GetOverloadRanges(_context))),
                "extension_methods" => Requests(Available<IExtensionMethodsContextSearch>().Select(search => (SearchRequest)search.GetExtensionMethodsRequest(_context))),
                "exposing_apis" => Requests(Available<IExposingApiesContextSearch>().Select(search => (SearchRequest)search.CreateSearchRequest(_context))),
                "consuming_apis" => Requests(Available<IConsumingApiesContextSearch>().Select(search => (SearchRequest)search.CreateSearchRequest(_context))),
                "related_files" => RelatedFiles(),
                _ => null
            };

            private List<T> Available<T>() where T : class, IContextSearch =>
                ContextNavigationLanguageUtil.GetAvailableContextSearches<T>(_context, _parts).ToList();

            private bool Any<T>() where T : class, IContextSearch => Available<T>().Count > 0;

            private List<string> Request<T>() where T : class, IRequestContextSearch
            {
                var searches = Available<T>();
                return searches.Count == 0
                    ? null
                    : Requests(searches.SelectMany(search => search.GetCandidates(_context)
                        .Select(candidate => search.CreateSearchRequest(_context, candidate))));
            }

            private List<string> Requests(IEnumerable<SearchRequest> requests)
            {
                var list = requests.Where(request => request != null).ToList();
                return list.Count == 0
                    ? null
                    : Sorted(list.SelectMany(request => request.Search(_progress)).Select(Line));
            }

            private List<string> Ranges(IEnumerable<DocumentRange> ranges)
            {
                var list = ranges.ToList();
                return list.Count == 0 ? null : Sorted(list.Select(Line));
            }

            private List<string> RelatedFiles()
            {
                if (_projectFile == null) return null;
                var related = _solution.GetComponent<RelatedFilesManager>().GetRelatedFiles(_projectFile).ToList();
                return related.Count == 0
                    ? null
                    : Sorted(related.Select(file => $"{_root.Relative(file.RelatedFile.Location.FullPath)}  ({file.RelationKind})"));
            }

            private static List<string> Sorted(IEnumerable<string> lines) =>
                lines.Where(line => line != null).Distinct().OrderBy(line => line, StringComparer.Ordinal).ToList();

            private string Line(IOccurrence occurrence)
            {
                // Referenced code comes back as reference sites; the symbols they name are what is useful.
                if (_symbols)
                    return Element(occurrence is ReferenceOccurrence reference
                        ? reference.Target
                        : ContextNavigationUtil.GetDeclaredElementFromOccurrence(occurrence));

                switch (occurrence)
                {
                    case IDeclaredElementOccurrence declared:
                        return Element(declared.DisplayElement?.GetValidDeclaredElement() ?? declared.OccurrenceElement?.GetValidDeclaredElement());
                    case RangeOccurrence range:
                        return Line(range.GetDocumentRange());
                    default:
                        return occurrence.ToString();
                }
            }

            private string Element(IDeclaredElement element)
            {
                if (element == null) return null;
                if (_filter && element.GetSourceFiles().IsEmpty)
                {
                    _hidden.Add(element);
                    return null;
                }

                return $"{Display(element)}  {Location(element)}";
            }

            private string Line(DocumentRange range)
            {
                var file = range.Document?.GetPsiSourceFile(_solution);
                if (file == null || !range.IsValid()) return null;
                var line = PsiHelpers.GetLineColumn(range.StartOffset).line;
                var code = range.Document.GetLineText((Int32<DocLine>)(line - 1));
                return $"{_root.Relative(file.GetLocation().FullPath)}:{line}: {PsiHelpers.TruncateSnippet(code, 120)}";
            }

            public string Location(IDeclaredElement element)
            {
                var declaration = PsiHelpers.SourceDeclaration(element);
                var range = declaration?.GetNameDocumentRange() ?? DocumentRange.InvalidRange;
                var file = declaration?.GetSourceFile();
                if (file != null && range.IsValid())
                    return $"{_root.Relative(file.GetLocation().FullPath)}:{PsiHelpers.GetLineColumn(range.StartOffset).line}";

                // Declared only in generated code, such as a Razor component without a code-behind file.
                var source = element.GetSourceFiles().FirstOrDefault();
                return source != null
                    ? _root.Relative(source.GetLocation().FullPath)
                    : PsiHelpers.AssemblyLabel(element) ?? "[compiled]";
            }
        }
    }
}
