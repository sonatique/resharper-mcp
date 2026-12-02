using System.Collections.Generic;
using System.Linq;
using JetBrains.ProjectModel;
using JetBrains.ReSharper.Feature.Services.Occurrences;
using JetBrains.ReSharper.Feature.Services.Refactorings.Conflicts;
using JetBrains.ReSharper.Psi;

namespace ReSharperMcp.Tools
{
    /// <summary>A refactoring's conflicts as 'severity: description  path:line' lines.</summary>
    internal static class RefactoringConflicts
    {
        /// <returns><c>null</c> when the search itself failed.</returns>
        public static List<string> Lines(ConflictSearchResult result, ISolution solution) =>
            result == null || result.Failed ? null : Lines(result.Conflicts, solution);

        public static List<string> Lines(IEnumerable<IConflict> conflicts, ISolution solution)
        {
            var root = SolutionRoot.Of(solution);
            return conflicts
                .Where(conflict => conflict.IsValid)
                .Select(conflict => $"{conflict.Severity.ToString().ToLowerInvariant()}: {conflict.Description}{Location(conflict, solution, root)}")
                .Distinct()
                .ToList();
        }

        private static string Location(IConflict conflict, ISolution solution, SolutionRoot root)
        {
            switch ((conflict as Conflict)?.GetOccurrences(solution).FirstOrDefault())
            {
                case RangeOccurrence range:
                    var documentRange = range.GetDocumentRange();
                    var file = documentRange.Document?.GetPsiSourceFile(solution);
                    return file != null && documentRange.IsValid()
                        ? $"  {root.Relative(file.GetLocation().FullPath)}:{PsiHelpers.GetLineColumn(documentRange.StartOffset).line}"
                        : "";
                case IDeclaredElementOccurrence declared when declared.OccurrenceElement?.GetValidDeclaredElement() is { } element:
                    var (path, line) = PsiHelpers.Declaration(element);
                    return path != null ? $"  {root.Relative(path)}:{line}" : "";
                default:
                    return "";
            }
        }
    }
}
