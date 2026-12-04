namespace ReSharperMcp
{
    /// <summary>
    /// The usage guide every client receives in the <c>initialize</c> response, so agents know the basics without
    /// a skill. Every line here is a claim about the code; change both together.
    /// </summary>
    public static class McpInstructions
    {
        public static string Text =>
            $"ReSharper code intelligence for the solutions open in {Host.Name}. For C# structure, prefer these "
            + "tools to text search and reading whole files: they answer from ReSharper's semantic model, in a few "
            + "compact lines.\n"
            + "- Projects and their references: get_solution_structure. Declarations in a file: list_symbols_in_file.\n"
            + "- Find a symbol: search_symbol. Its declaration and source: go_to_definition, get_symbol_source.\n"
            + "- Who uses it: find_usages. Who calls it, or what it calls: get_call_hierarchy (through interfaces "
            + "and base members too).\n"
            + "- Where a value comes from or goes: value_origin, value_destination.\n"
            + "- Base and derived symbols, implementations, overloads, the symbol's type, related files, APIs that "
            + "take or return a type, what a member depends on: navigate_to.\n"
            + "- What a method does, step by step: flow.\n"
            + "- File paths may be absolute, or relative to the repository root or the solution's folder.\n"
            + "- 'solutionName' is only needed when several solutions are open and no filePath picks one.\n"
            + "- Symbols may be named 'Type', 'Type.Member' or fully qualified; an ambiguous name returns its candidates. "
            + "Types compiled into referenced DLLs resolve too, and get_symbol_source decompiles them.\n"
            + "- After an edit, inspect_code with minSeverity 'error' and wait 60 checks the whole solution, callers in "
            + "other files included. With ReSharper's solution-wide analysis on, it answers as soon as the analysis has "
            + "caught up; without wait it answers at once, with the share of files that are current. get_file_errors is "
            + "a faster check of the files themselves (changedSince: '<git ref>' or changed: true checks every changed "
            + "file). inspect_code without minSeverity lists warnings too; inspectionIds keeps the ids that start with "
            + "those given, e.g. 'Unused' for unused code, with minSeverity 'hint'.\n"
            + "- find_usages prints rg-style 'path:line: code' lines; mode 'files' lists only the files.\n"
            + (Host.IsVisualStudio
                ? "- Edits: rename_symbol (semantic, solution-wide; try dryRun first), safe_delete (refuses while "
                  + "usages would break; removes a parameter's arguments at every call), change_signature (parameters "
                  + "added, removed, reordered or retyped at every call and override), move_to_namespace (a type's "
                  + "namespace, with the using directives of the files that use it), move_to_folder (files to another "
                  + "folder, their namespaces following it), move_to_file (a type to its own file), adjust_namespaces "
                  + "(namespaces made to match folders), move_static_members (static members to another type), "
                  + "extract_method (lines or an expression into a new method), inline_symbol (a method, property, field or local "
                  + "variable into its usages), introduce_symbol (an expression into a new variable, field, constant or "
                  + "parameter), pull_members_up (members to a base class or interface), push_members_down (members to the "
                  + "inheritors of their type), extract_interface (a new interface from members of a type), "
                  + "extract_superclass (a new base class from members of a class), encapsulate_field (a property for a field), "
                  + "make_static (an instance method or property made static), make_non_static (a static method moved to the "
                  + "type of a parameter, which becomes 'this'), move_instance_method (an instance method moved to the type of a "
                  + "parameter, field or property), extract_class (members moved to a new class the type holds in a field), "
                  + "transform_parameters (parameters replaced by one of a new class or record), "
                  + "inline_parameter (a parameter removed, the value the calls pass put in the body), "
                  + "use_base_type (a type replaced with a base type or interface wherever the code allows), "
                  + "convert (property and method, method and indexer, auto-property, abstract class and interface, static and extension method, constructor to factory method, type to partial), "
                  + "invert_boolean (a boolean member renamed for the opposite meaning, its usages negated), "
                  + "copy_type (a copy of a type under a new name, in a new file), "
                  + "move_type_to_outer_scope (a nested type out of its containing type), "
                  + "inline_class (a class held in a field merged into the type holding it), "
                  + "change_nullability (a type made nullable), "
                  + "move_into_matching_files (each type into a file of its name), "
                  + "convert_using (a using made global, or a global using made local), "
                  + "rename_file (a source file renamed in its project), "
                  + "safe_delete_folder (folders and files deleted when nothing outside uses them), "
                  + "apply_context_action (the bulb menu's context actions at a position: type aliases and more), "
                  + "format_file (formatting or code cleanup of files), "
                  + "generate_members (a constructor or equality members), apply_quick_fix (a fix list_quick_fixes lists at a "
                  + "position), apply_suggestions (an inspection's fixes across a file) and "
                  + "fix_usings change code through ReSharper and save the files they change; prefer them to editing "
                  + "text. Check with "
                  + "inspect_code, minSeverity 'error', wait 60. Other tools are read-only. Results reflect Visual Studio's copy of each file; a "
                  + "note names files that differ from disk.\n"
                : "- Files edited on disk are reloaded before each call. Edit tools (fix_usings, format_file, "
                  + "rename_symbol, generate_members, apply_quick_fix, apply_suggestions) refuse while Rider's copy of "
                  + "a file differs from disk.\n")
            + "- GET /health on this port reports open solutions, whether indexing is still running, and pending disk "
            + "changes.";
    }
}
