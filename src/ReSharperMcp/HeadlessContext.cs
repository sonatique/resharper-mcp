using System.Collections.Generic;
using System.Linq;
using JetBrains.Application.Components;
using JetBrains.Application.DataContext;
using JetBrains.DocumentModel;
using JetBrains.DocumentModel.DataContext;
using JetBrains.Lifetimes;
using JetBrains.ProjectModel;
using JetBrains.ProjectModel.DataContext;
using JetBrains.ReSharper.Feature.Services.Refactorings;
using JetBrains.ReSharper.Psi;
using JetBrains.ReSharper.Psi.DataContext;
using JetBrains.ReSharper.Psi.Tree;
using JetBrains.TextControl;
using JetBrains.TextControl.DataContext;
using JetBrains.TextControl.Transport;
using JetBrains.Util.Logging;

namespace ReSharperMcp
{
    /// <summary>
    /// The data context the editor would supply with the caret on a symbol's declaration, for the IDE features that
    /// read their input from one (Navigate To searches, refactoring workflows).
    /// </summary>
    public static class HeadlessContext
    {
        /// <param name="components">The solution's container: features look components up through the context.</param>
        /// <param name="textControl">Add an editor no window shows, with the caret on the declaration's name and nothing selected, and its file.</param>
        public static IDataContext Create(ISolution solution, IComponentContainer components, IDeclaredElement element, Lifetime lifetime, bool textControl = false)
        {
            var elements = new[] { element }.ToDeclaredElementsDataConstant();
            var rules = DataRules
                .AddRule("ReSharperMcp", ProjectModelDataConstants.SOLUTION, solution)
                .AddRule("ReSharperMcp", ApplicationDataConstants.ComponentContainerForFactoring, new ComponentContainerForFactoring(components))
                .AddRule("ReSharperMcp", PsiDataConstants.DECLARED_ELEMENTS, elements)
                .AddRule("ReSharperMcp", PsiDataConstants.DECLARED_ELEMENTS_FROM_ALL_CONTEXTS, elements)
                .AddRule("ReSharperMcp", RefactoringDataConstants.DeclaredElementWithoutSelection, element);
            if (element is IClrDeclaredElement clr)
                rules.AddRule("ReSharperMcp", PsiDataConstants.TYPE_OR_TYPE_MEMBER, clr);

            var projectFile = element.GetSourceFiles().Select(file => file.ToProjectFile()).FirstOrDefault(file => file != null);
            if (projectFile != null)
                rules.AddRule("ReSharperMcp", ProjectModelDataConstants.PROJECT_MODEL_ELEMENT, (IProjectModelElement)projectFile);

            // Some features (overloads, extension methods, APIs) read the caret and the node under it.
            var declaration = PsiHelpers.SourceDeclaration(element);
            var name = declaration?.GetNameDocumentRange() ?? DocumentRange.InvalidRange;
            if (name.IsValid())
            {
                rules.AddRule("ReSharperMcp", DocumentModelDataConstants.EDITOR_CONTEXT, new DocumentEditorContext(name.StartOffset));
                var file = declaration.GetContainingFile();
                var token = file?.FindTokenAt(file.Translate(name.StartOffset));
                if (token != null)
                    rules.AddRule("ReSharperMcp", PsiDataConstants.SELECTED_TREE_NODES, (IEnumerable<ITreeNode>)new ITreeNode[] { token });
                if (textControl)
                {
                    ITextControl control = new AnonymousTextControl(lifetime, default, name.Document, new TransportTextControl(), Logger.GetLogger(typeof(HeadlessContext)));
                    control.Caret.MoveTo(name.StartOffset.Offset, CaretVisualPlacement.DontScrollIfVisible);
                    rules.AddRule("ReSharperMcp", TextControlDataConstants.TEXT_CONTROL, control)
                        .AddRule("ReSharperMcp", DocumentModelDataConstants.DOCUMENT, name.Document);
                    if (declaration.GetSourceFile() is { } sourceFile)
                        rules.AddRule("ReSharperMcp", PsiDataConstants.SOURCE_FILE, sourceFile);
                }
            }

            return solution.GetComponent<DataContexts>().CreateWithoutDataRules(lifetime, rules);
        }

        /// <summary>
        /// The data context of an editor with a node selected, for the features that act on a selection. The editor is a
        /// text control no window shows.
        /// </summary>
        public static IDataContext Create(ISolution solution, IComponentContainer components, ITreeNode selected, Lifetime lifetime)
        {
            var range = selected.GetDocumentRange();
            ITextControl textControl = new AnonymousTextControl(lifetime, default, range.Document, new TransportTextControl(), Logger.GetLogger(typeof(HeadlessContext)));
            textControl.Selection.SetRange(range);
            var rules = DataRules
                .AddRule("ReSharperMcp", ProjectModelDataConstants.SOLUTION, solution)
                .AddRule("ReSharperMcp", ApplicationDataConstants.ComponentContainerForFactoring, new ComponentContainerForFactoring(components))
                .AddRule("ReSharperMcp", TextControlDataConstants.TEXT_CONTROL, textControl)
                .AddRule("ReSharperMcp", DocumentModelDataConstants.DOCUMENT, range.Document)
                .AddRule("ReSharperMcp", PsiDataConstants.SELECTED_EXPRESSION, selected);
            if (selected.GetSourceFile()?.ToProjectFile() is { } projectFile)
                rules.AddRule("ReSharperMcp", ProjectModelDataConstants.PROJECT_MODEL_ELEMENT, (IProjectModelElement)projectFile);
            return solution.GetComponent<DataContexts>().CreateWithoutDataRules(lifetime, rules);
        }

        /// <summary>The data context of a selection in the solution explorer, for the features that act on files and folders.</summary>
        public static IDataContext Create(ISolution solution, IComponentContainer components, IProjectModelElement[] items, Lifetime lifetime)
        {
            var rules = DataRules
                .AddRule("ReSharperMcp", ProjectModelDataConstants.SOLUTION, solution)
                .AddRule("ReSharperMcp", ApplicationDataConstants.ComponentContainerForFactoring, new ComponentContainerForFactoring(components))
                .AddRule("ReSharperMcp", ProjectModelDataConstants.PROJECT_MODEL_ELEMENTS, items);
            return solution.GetComponent<DataContexts>().CreateWithoutDataRules(lifetime, rules);
        }
    }
}
