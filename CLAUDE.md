# ReSharper MCP — Project Guide

## What This Is

An MCP (Model Context Protocol) server that runs **inside** the ReSharper/Rider backend process,
exposing code intelligence features to AI assistants via HTTP.

## Architecture

### Two-part Rider plugin

Rider plugins require both a JVM frontend and a .NET backend:

- `rider-plugin/META-INF/plugin.xml` — minimal IntelliJ plugin descriptor (no Java/Kotlin code needed for backend-only plugins). Without this JAR, Rider silently ignores the `dotnet/` folder.
- `src/ReSharperMcp/` — the .NET backend that runs inside the ReSharper host process.

### Installed plugin layout (in `~/.local/share/JetBrains/Rider2025.3/ReSharperMcp/`)

```
lib/ReSharperMcp.jar       # plugin.xml descriptor (tells Rider this plugin exists)
dotnet/ReSharperMcp.dll    # backend component (loaded into ReSharper host)
```

### MCP transport

The official C# MCP SDK (`ModelContextProtocol` NuGet) requires .NET 8+ for HTTP transport,
but ReSharper plugins target **net472**. So we implement a lightweight MCP server manually:

- `McpHttpServer.cs` — `HttpListener`-based HTTP server on `127.0.0.1:23741`
- Implements JSON-RPC 2.0 directly (handles `initialize`, `tools/list`, `tools/call`)
- A `tools/call` with `_meta.progressToken` and a `wait` argument above 0 is answered as an SSE stream: the tool's
  `McpToolExecution.Progress` messages as `notifications/progress`, the last one repeated after 15 s of silence, then
  the response. The primary passes a peer's stream on. A caller that drops the stream stops the call at its next
  progress message. Some clients move a call still running after 2 minutes to the background, and abort one silent
  for 5 minutes. MCP tasks (2025-11-25) are not implemented: such clients use tasks only on a later protocol revision.
- Protocol types in `Protocol/JsonRpc.cs` and `Protocol/McpTypes.cs`
- Uses `Newtonsoft.Json` (bundled with Rider's ReSharper host, no need to ship it)

### Multi-solution support (primary/peer architecture)

Rider opens each solution in a separate OS process, so multiple instances compete for ports.
The plugin uses a **primary/peer** model:

- **Primary** — the first Rider instance binds the base port (23741). It acts as the single MCP endpoint for all clients.
- **Peer** — subsequent instances bind the next available port (23742, 23743, ...) and register themselves with the primary via `internal/register` / `internal/deregister` JSON-RPC methods.
- The primary proxies `tools/call` requests for peer solutions by forwarding HTTP requests to the peer's port. If a proxy fails (peer crashed), the stale registration is automatically removed.

Component breakdown:

- `McpShellComponent.cs` — `[ShellComponent]` (process-level singleton). Tries to bind the base port; on failure, increments and becomes a peer. Owns the `McpHttpServer`. Handles peer registration notifications.
- `McpServerComponent.cs` — `[SolutionComponent]` (per-solution). Registers/unregisters tools with the shell component on solution open/close. Handles PSI thread dispatch.
- When only one solution is open (across all Rider instances), all tool calls route to it automatically (backwards-compatible).
- When multiple solutions are open, callers must specify `solutionName` in tool arguments.
- The `list_solutions` meta-tool returns all currently open solutions (local + peers).
- `solutionName` matches case-insensitively against the solution filename (without `.sln`) or the full path.

### ReSharper integration

- `PsiHelpers.cs` — shared helpers: file lookup, position-to-node resolution, element resolution, snippet truncation.
- `Tools/IMcpTool.cs` — common interface for all tools. Each tool provides its name, description, JSON schema, and execute method.
- `Tools/IMcpWriteTool.cs` — marker interface for tools that modify the PSI tree (requires write lock + PsiTransaction).
- `Tools/IMcpEditTool.cs` — `IMcpEditTool` marks tools that edit source files (refused while a file is stale; dry runs pass). `IMcpExpandableTool` lets a tool widen its arguments before any lock (e.g. `changedSince` → `filePaths` via git).
- `Tools/ToolBatch.cs` — the one batch runner: `ToolBatch.Of(arguments, "filePaths", item: "filePath")?.Run(ExecuteSingle) ?? ExecuteSingle(arguments)`. Top-level arguments apply to every item; each item is isolated.
- `SkippedElements.cs` — guard for solution-/file-wide walks: `skipped.Guard(element, () => ...)`, then append `skipped.Line`. Use it in every loop over types or members.

### Disk sync (`Disk/`)

Agents edit files on disk while Rider is in the background, and Rider reloads them late (0.1 s to 9 s,
measured). Before every call `McpServerComponent` runs `DiskSync.Run`:

1. Suspects = files the call names (`FileArguments`) + files `DiskChanges` (a `FileSystemWatcher` over the
   work tree and project directories) saw change + files found stale earlier.
2. Under a read lock, compare each suspect's document text with disk (line endings and BOM normalized).
3. Stale documents without unsaved edits: `DocumentOperationsImpl.SynchronizeDocumentContentsWithStorage` on the
   main thread under the write lock (Rider's own reconcile: an external change, file marked reconciled).
4. Ask the frontend to rescan stale files, new files and their folders: `FileSystemModel.RefreshPaths`
   (built by `RefreshRequests`, see gotchas), on the main thread. It is queued and debounced, not synchronous.
5. Poll until the documents match disk (10 s). Closed files match at once after step 3; a tab open in an editor
   matches whenever the frontend reloads it. A file still stale after that wait is "settled": it is not waited
   on again until its disk time changes.

Edit tools are refused while any suspect differs. Read tools get a note instead.

In Visual Studio steps 3 and 4 do not run. Once Visual Studio has been the active window and is no longer, ReSharper
commits no file system change until it is again, so a new file joins no project meanwhile: for suspects on disk in
no project, `DiskSync` calls `IFileSystemTracker.CommitChanges` on the main thread.

**Never change a document's text from the backend** (`DocumentBindingUtil.SyncDocumentsWithFiles`, `ChangeDocument`):
it is an in-memory edit, the document counts as unsaved, and Rider's autosave later writes it over disk. Observed:
it reverted a file the agent had just restored. `tests/live_disk_sync.py` checks for this.

**Visual Studio does not save what an edit changes.** ReSharper leaves the changed documents unsaved in Visual Studio,
so after a write tool, and after the main-thread change of an `IMcpAsyncTool` (`McpToolExecution.Changing`), `McpServerComponent`
saves them through `DocumentOperationsImpl.SaveDocument` (Visual Studio's
override saves through Visual Studio itself). A save sent right after the edit can reach Visual Studio before the edit
and be lost, so it is repeated until the disk has the document's text (10 s). Saved are only documents the call changed.
One left with the disk's text (a dry run, a conflict search or a failing tool rolls its change back, and Visual Studio then stops
reloading it from disk) gets a single save to clear its unsaved flag: some keep the flag however often they are saved.
Never saved: documents with the user's own unsaved edits before the call (text different from disk, line endings
included, or file unreadable), and a document the user edits or another program writes during the save window; the
result names each. A file rewritten with the text it had before the edit is not another program's: it is a save that reached Visual
Studio before the edit. A commit soon after Visual Studio saved a file the change touches can be refused while Visual
Studio reloads it (`EnsureWritableResult.CHANGES_DETECTED`, nothing written): tools commit through `PsiHelpers.Committed`,
which throws `CommitRefused`, and `McpServerComponent` runs the call once more after 2 s. `dryRun` counts only for tools whose schema declares it. Only `rename_symbol`, `safe_delete`,
`change_signature`, `move_to_namespace`, `move_to_folder`, `move_to_file`, `adjust_namespaces`, `move_static_members`, `extract_method`, `inline_symbol`, `introduce_symbol`, `pull_members_up`, `push_members_down`, `extract_interface`, `extract_superclass`, `encapsulate_field`, `make_static`, `make_non_static`, `move_instance_method`, `extract_class`, `transform_parameters`, `inline_parameter`, `use_base_type`, `convert`, `invert_boolean`, `copy_type`, `move_type_to_outer_scope`, `inline_class`, `change_nullability`, `move_into_matching_files`, `convert_using`, `rename_file`, `safe_delete_folder`, `apply_context_action`, `remove_unused_references`, `format_file`, `generate_members`, `apply_quick_fix`, `apply_suggestions` and `fix_usings` are registered in Visual Studio; `tests/live_vs_edits.py` and `tests/live_file_tools.py` check the saving.
`complete_at` is not: in Visual Studio it lists the same items wherever the caret is.

## Tools

| Tool | Description |
|------|-------------|
| `find_usages` | Find all references to a symbol (uses `IFinder.FindReferences()`) |
| `get_symbol_info` | Get detailed symbol info: kind, type, params, docs, base types, declaration location |
| `find_implementations` | Find implementations of interfaces/abstract classes and overrides of virtual members |
| `get_file_errors` | Compile errors and unresolved references from the PSI tree; deduped, capped, `changedSince` git mode |
| `search_symbol` | Search symbols by name (substring match) across the solution |
| `go_to_definition` | Navigate from a usage site or symbol name to the declaration location |
| `get_solution_structure` | List all projects, target frameworks, and project-to-project references |
| `browse_namespace` | Browse namespace hierarchy: child namespaces and types in a namespace |
| `list_symbols_in_file` | List all declarations in a file (types, methods, properties, etc.) |
| `list_solutions` | List all currently open solutions (server-level meta-tool) |
| `fix_usings` | Fix missing C# using directives by resolving unresolved type references against the symbol cache |
| `flow` | Describe control flow of a method or type: execution steps, branches, loops, error paths, inlined call targets, why-hints |
| `get_symbol_source` | Get the full declaration source code of a symbol (not just a truncated snippet) |
| `get_call_hierarchy` | ReSharper's Incoming / Outgoing Calls (`CallHierarchyFinder`) as an indented text tree; compiled callees counted unless `includeLibraries` |
| `get_type_hierarchy` | Get the inheritance hierarchy of a type: `supertypes` (base/interfaces) or `subtypes` (`FindInheritors`) |
| `value_origin` / `value_destination` | ReSharper's Value Origin / Destination tree (`ValueTrackingSessionEnvinonment`, `ValueTrackingFilteredModel`) |
| `navigate_to` | ReSharper's Navigate To targets, run through the context searches behind the menu (`IRequestContextSearch` and friends) on a headless data context |
| `get_diagnostics` | Run the daemon (`DaemonHighlightingCollector`) on a file: severity, inspection id, message, location, quick-fix availability |
| `inspect_code` | Inspect Code over a scope: files picked by `CollectFilesVisitor` (what ReSharper's action uses: settings exclusions, no generated code). With solution-wide analysis on, answers at once from `SolutionAnalysisManager.IssueSet` (errors, and warnings when its warnings setting runs them), leaving out files it has not finished; `wait` polls until it has. Otherwise each file through `DaemonHighlightingCollector` in its own interruptible read, several at a time, for 90 s or `wait`, then partial; `inspectionIds` filters by id prefix |
| `list_quick_fixes` | List ReSharper quick-fixes (bulb actions) available at a position |
| `complete_at` | Get code completion suggestions at a caret position (runs on the R# main thread) |

Mutation-capable tools (main-thread execution, with dispatch controlled by the marker):

| Tool | Marker | Description |
|------|--------|-------------|
| `rename_symbol` | `IMcpSelfTransactingWriteTool` | Semantic solution-wide rename via `RenameRefactoring`; manages its own transaction to support `dryRun` rollback |
| `generate_members` | `IMcpWriteTool` | Generate members via `GeneratorWorkflowFactory`; relies on the framework's auto-commit transaction |
| `apply_quick_fix` | `IMcpAsyncTool` | Apply a bulb action via `BulbActionExecutor` (which self-transacts) |
| `apply_suggestions` | `IMcpAsyncTool` | Apply scoped quick-fixes file-wide by inspection id via `IModernManualScopedAction.ExecuteAction` (ReSharper's "Fix all in file" engine); complements position-based `apply_quick_fix` |
| `safe_delete` | `IMcpSelfTransactingWriteTool` | `SafeDeleteWorkflow` driven like the refactoring executer's batch mode, with a data provider that limits it to the symbol itself (the pages' default deletes the whole hierarchy); conflicts searched first; solution transaction rolled back on dry run or refusal |
| `change_signature` | `IMcpSelfTransactingWriteTool` | `ClrChangeSignatureModel` edited directly, then `ChangeSignatureRefactoring`; adds a conflict for removed parameters still used in any body of the hierarchy, which ReSharper's own search misses |
| `move_to_namespace` | `IMcpSelfTransactingWriteTool` | `MoveToNamespaceWorkflow` with a `MoveToNamespaceDataProvider` set before `Initialize` (no page); adds conflicts for a type of the same name in the target and a target that is a type, which ReSharper does not check |
| `move_to_folder` | `IMcpSelfTransactingWriteTool` | `MoveToFolderWorkflow` on the files (a solution-explorer data context) with a `MoveToFolderDataProvider`, flat; a new target folder created inside the rolled-back transaction; refuses a file name the target already has, which ReSharper overwrites when forced, and a project folder missing on disk |
| `move_to_file` | `IMcpSelfTransactingWriteTool` | `MoveToFileWorkflow` with a `MoveToFileDataProvider` set before `Initialize` (no page); a type alone in its file gets the file renamed; refuses a file name the folder already has, since the rename deletes a file of that name the project does not list; no `SuccessfulFinish`, which opens the new file in the editor |
| `adjust_namespaces` | `IMcpSelfTransactingWriteTool` | `AdjustNamespacesWorkflow` on a solution-explorer data context with an `AdjustNamespacesDataProvider` (no page); the conflicts reach the provider during `Execute`, so the change runs in a PSI transaction that rolls back for a dry run or a refusal |
| `move_static_members` | `IMcpSelfTransactingWriteTool` | `MoveStaticMembersWorkflow` with an `IMoveStaticMembersBatchDataProvider` set before `Initialize` (no page) that picks the members and the target; the target must exist; conflicts from the workflow's own search |
| `extract_method` | `IMcpSelfTransactingWriteTool` | `CSharpExtractMethodFromStatementsWorkflow` or `...FromExpressionWorkflow`, subclassed: `IsAvailable` takes the selection instead of the editor's, and `ShowOccurrences` (the method / property / local function popup, behind `SelectOccurrenceBehaviour` in 2026.2) picks the method; the pages are committed with their defaults; the dialog's name check is replaced by a same-signature check on the change itself, in a PSI transaction that rolls back for a dry run or a refusal |
| `inline_symbol` | `IMcpSelfTransactingWriteTool` | `InlineMethodWorkflow` (methods, properties) with an `InlineMethodDataProvider` (no page: all usages, declaration removed), `InlineFieldWorkflow`, or `InlineVarWorkflow` subclassed: its `Initialize` refuses without a text control, which it uses only for tooltips, so the override runs the private `Analyse` through a delegate bound by reflection; the change runs in a PSI transaction that rolls back for a dry run or a refusal |
| `pull_members_up` | `IMcpSelfTransactingWriteTool` | `PullUpWorkflow`, subclassed only to set a `MoveMembersDataProvider`, which makes it skip its page; the model then gets the page's choices: `BaseType` and `SetTargetElementInfo` for the target, each member's `Included` and `MakeAbstract` (always for an interface target, as the page does), then `UpdateType`; conflicts from the workflow's own search |
| `push_members_down` | `IMcpSelfTransactingWriteTool` | `PushDownWorkflow`, subclassed to set a `MoveMembersDataProvider`, which makes it skip its page, and to build its `PushDownDataModel` as `Initialize` does, without the message boxes it shows for a type with no members or no inheritors; the model then gets the page's choices: each inheritor's and member's `Included`, each member's `MakeAbstract`, then `UpdateType`; conflicts from the workflow's own search |
| `extract_interface` | `IMcpSelfTransactingWriteTool` | `ExtractInterfaceWorkflow`, subclassed only to set a `MoveMembersDataProvider`, which makes it skip its page; the model then gets the page's choices: `ClassName`, `MoveSibling` for the same file, each member's `Included`; `PreExecute` creates the new file inside the solution transaction, which rolls back for a dry run or a refusal; refuses a file name the folder already has; conflicts from the workflow's own search |
| `extract_superclass` | `IMcpSelfTransactingWriteTool` | `ExtractSuperclassWorkflow`, subclassed only to set a `MoveMembersDataProvider`, which makes it skip its page; the model then gets the page's choices: `ClassName`, `MoveSibling` for the same file, each member's `Included` and `MakeAbstract`, then `UpdateType`; `PreExecute` creates the new file in the model's `DirectoryPath` inside the solution transaction, which rolls back for a dry run or a refusal; refuses a file name the folder already has; conflicts from the workflow's own search |
| `encapsulate_field` | `IMcpSelfTransactingWriteTool` | `EncapsulateFieldWorkflow`, subclassed only to return no page; the model gets the page's choices: `PropertyName`, `UseAutoProperty`, and for an auto-property, as the page does, every usage encapsulated, with `ExternalUsagesOnly` and `MakeFieldPrivate` off; `NonInteractive` keeps the user's Encapsulate Field settings, which the refactoring otherwise sets to these choices; the change runs in a PSI transaction that rolls back for a dry run or a refusal |
| `make_static` | `IMcpSelfTransactingWriteTool` | `MakeStaticWorkflow`; a method gets the dialog's `MakeStaticPage`, whose `Policy` and `ThisParameterName` take the choices before its `Commit` sets the data provider; a property gets no page; `PreExecute` builds the data model; the change runs in a PSI transaction that rolls back for a dry run or a refusal |
| `make_non_static` | `IMcpSelfTransactingWriteTool` | `MakeNonStaticWorkflow` with a `MakeNonStaticDataProvider` without UI (no page) holding the index of the parameter that becomes `this`, chosen among those the page lists (by value, of a class, struct or interface declared in source); the change runs in a PSI transaction that rolls back for a dry run or a refusal |
| `move_instance_method` | `IMcpSelfTransactingWriteTool` | `MoveInstanceMethodWorkflow` without its page; the target is set with `SetDataProvider`. `Initialize` is redone without the message box it shows for a method that can be overridden or implements another, which is refused: ReSharper's delegating move writes broken code. The change runs once, through the conflict searcher with `canPerformRefactoring` (kept when nothing conflicts); only `force` runs it again, from a new `PreExecute` |
| `extract_class` | `IMcpSelfTransactingWriteTool` | `ExtractClassWorkflow` with an `ExtractClassDataProvider` (no page: members by index in `AllMembers`, the field's name derived from the class's as the page does); the page's checkboxes set on the model: `UseTargetInSource`, and `UseSourceInTarget` when a moved member uses one that stays, which the model counts only as the page checks members. `Validate` is not called: it returns true only for a type without a valid declaration. `PreExecute` creates the new file before the PSI transaction and runs once; the conflict searcher runs the change once, kept when nothing conflicts |
| `transform_parameters` | `IMcpSelfTransactingWriteTool` | `TransformParametersWorkflow`, subclassed only to return no page; the view model gets the page's choices: each parameter's `Included`, `InEntityType` (class with properties, with fields, or record; a tuple is only for out parameters and throws) and `InTargetClassName`, whose default, `InClassName`, is replaced by the method's name and `Parameters`; the conflict searcher runs the change once, kept when nothing conflicts |
| `inline_parameter` | `IMcpSelfTransactingWriteTool` | `InlineParameterWorkflow` with an empty `InlineParameterDataProviderBase`, which makes it skip its page, whose `Commit` does nothing: the view model starts with the page's choices. Its availability check needs a text control, so the data context holds an `AnonymousTextControl` with the caret on the parameter; the parameter comes from `DECLARED_ELEMENTS`. Refuses calls passing different values: ReSharper inlines the first call's and drops the others' without a conflict. The conflict searcher runs the change once, kept when nothing conflicts |
| `use_base_type` | `IMcpSelfTransactingWriteTool` | `UseBaseTypeWorkflow` with a `UseBaseTypeDataProvider` (no page), which sets the `is` and typeof choices; the model's `Selected`, which the page sets and the provider does not, gets the base type; the conflict searcher runs the change once, kept when nothing conflicts |
| `convert` | `IMcpSelfTransactingWriteTool` | ReSharper's Convert workflows by `to`: `Property2FunctionWorkflow` and `Indexer2FunctionWorkflow` with a `PropertyToFunctionDataProvider`, `Function2PropertyWorkflow` with a `FunctionToPropertyDataProvider` (the three subclassed only to return no page), `Function2IndexerWorkflow`, `Property2AutoWorkflow`, `Abstract2InterfaceWorkflow`, `Interface2AbstractWorkflow`, `Static2ExtensionWorkflow` in either `Direction`, `Constructor2FactoryMethodWorkflow` with a data provider without UI, `Type2PartialWorkflow` subclassed only to return no page, its model given the members and the file path; it has no conflict searcher, and its `PreExecute` creates the file, so that runs before the PSI transaction and the solution transaction removes it again. The data context holds a text control and the source file, which Type to Partial reads. `ConstructorToPrimaryWorkflow` is left out: its executor only checks, and the change is the `ConvertToPrimaryConstructorFix` quick-fix. The conflict searcher runs the change once, kept when nothing conflicts |
| `invert_boolean` | `IMcpSelfTransactingWriteTool` | `InvertBoolWorkflow`, subclassed only to return no page; the view model, in the private field `myModel`, gets the page's `Name`. Parameters are refused: the C# helper negates their uses in the body but not the calls' arguments. The conflict searcher runs the change once, kept when nothing conflicts |
| `copy_type` | `IMcpSelfTransactingWriteTool` | `CopyTypeWorkflow` with a `CopyTypeDataProvider` holding the page's name and namespace, `NonInteractive` so no page; conflicts searched first; `PreExecute` copies the files (numbered when the name is taken) inside the solution transaction, outside the PSI one, and the transaction removes them again for a dry run or a failure; no `SuccessfulFinish`, which opens the copy in the editor |
| `move_type_to_outer_scope` | `IMcpSelfTransactingWriteTool` | `MoveTypeToOuterScopeWorkflow`, subclassed only to return no page, with a `MoveInnerClassTestDataProvider` set before `Initialize`: the name, and `NonInteractive`, so `SuccessfulFinish` does not open the type in the editor. The conflict searcher runs the change once, kept when nothing conflicts |
| `inline_class` | `IMcpSelfTransactingWriteTool` | `InlineClassWorkflow`, which has no page, on the field or property from `DECLARED_ELEMENTS`. The emptied file stays: the C# executer asks the removed declaration for its source file, gets none, and `PostExecute` has no file to remove. The conflict searcher runs the change once, kept when nothing conflicts |
| `change_nullability` | `IMcpSelfTransactingWriteTool` | `ChangeNullabilityWorkflow` (C#), subclassed only to return no page. The review page's estimation run (`EstimateTypeChanges`, private, by reflection) sets `EstimatedTypeChanges`, which the change applies; without it the change only estimates. Its propagation mode, fixed in `ChangeNullabilityContext`, updates no hierarchy. The conflict searcher runs the change once, kept when nothing conflicts |
| `move_into_matching_files` | `IMcpSelfTransactingWriteTool` | `MoveIntoMatchingFilesWorkflow` on a solution-explorer data context with a `MoveIntoMatchingFilesDataProvider` (no page); the collector the page sequence builds (`Commit`, `AssignProperLocations`, `GetConflicts`) is built by the tool. `PreExecute` creates the files and `PostExecute` renames them, outside the PSI transaction, inside the solution transaction, which removes them again on a failure |
| `convert_using` | `IMcpSelfTransactingWriteTool` | `ConvertToGlobalUsingWorkflow` with a `ConvertToGlobalUsingDataProvider`: the workflow is sealed, so the private `GetPage` the page sequence runs is called by reflection to fill the model's list of usings, the given ones checked; `PreExecute` adds the global usings file inside the solution transaction, then the documents are committed before the change reads it. `ConvertToNonGlobalUsingWorkflow` with a `ConvertToNonGlobalUsingDataProvider` (no page); its conflict searcher runs the change once, kept when nothing conflicts |
| `rename_file` | `IMcpSelfTransactingWriteTool` | `RenameFileWorkflow` on a solution-explorer data context with a `RenameFileDataProvider` (no page); `PostExecute` renames the file, outside the PSI transaction, inside the solution transaction. The type rename it offers is left out: `RenameRefactoringService.RenameFromDrivenContext` starts a nested refactoring that only the IDE's driver runs, and headless nothing changed |
| `safe_delete_folder` | `IMcpSelfTransactingWriteTool` | `SafeDeleteFolderWorkflow` on a solution-explorer data context; the page's commit, `CommitFirstPage`, searches the usages and returns the conflicts page when it finds any, whose usages are read from the private `myConflictReferences`. `PostExecute` removes the items, outside the PSI transaction, inside the solution transaction |
| `apply_context_action` | `IMcpAsyncTool` | `IContextActionDataBuilders.BuildCacheData` on an `AnonymousTextControl` with the caret or selection, then `IContextActionTable.EnumerateAvailableContextActions` (which applies the settings' disabled actions), each action's `CreateBulbItems`; items whose text ends in an ellipsis open a dialog and are left out. The chosen `IBulbAction.Execute` runs on the main thread inside a solution transaction, as an IDE command does; hotspots keep their default text |
| `remove_unused_references` | `IMcpSelfTransactingWriteTool` | `RemoveUnusedReferencesWorkflow` on a solution-explorer data context with the projects; `SearchUnusedModules`, which the page runs when it opens, then `AllUnusedAssemblyReferencePresentations` (the user's ignored references left out) as the list; the chosen ones go to `SelectedOccurrences`, as the page's `Commit` does. `Execute` removes the usings left redundant inside the PSI transaction; `PostExecute` removes the references, outside it, inside the solution transaction |
| `introduce_symbol` | `IMcpSelfTransactingWriteTool` | `IntroduceVariableWorkflow`, `IntroduceFieldWorkflow` (fields, constants) or `IntroduceParameterWorkflow`, subclassed: `ShowOccurrences` takes the selected expression or all of them. Their availability checks need a text control, so the data context holds an `AnonymousTextControl` on an unbound `TransportTextControl` with the expression selected. Field: an `IntroFieldData` with the dialog's defaults (private, static where the options require it, the first place the options allow), which the C# code reads instead of the view model. Parameter: an `IIntroduceParameterDataProvider` (no page). Variable: the name is set as text in the name hotspot's ranges, and no `SuccessfulFinish`, which starts the hotspots in the editor; the change runs in a PSI transaction that rolls back for a dry run or a refusal |

> `complete_at` is logically read-only but implements `IMcpSelfTransactingWriteTool` solely to obtain main-thread dispatch (the completion engine asserts the R# main thread); it performs no writes.

### Symbol resolution

All tools that take a symbol accept **two modes**:
- `filePath` + `line` + `column` (1-based) — resolve from a specific code position
- `symbolName` — resolve by name (e.g. `"MyClass"`, `"Namespace.MyClass"`, `"MyClass.MyMethod"`)
- Optional `kind` filter (`"type"`, `"method"`, `"property"`, `"field"`, `"event"`) to disambiguate

When multiple symbols match a name, tools return an **ambiguity error** listing all candidates with their qualified names, kinds, and locations — so the caller can pick the right one.

`search_symbol`, `get_file_errors`, `get_solution_structure`, `browse_namespace`, and `list_symbols_in_file` use their own input formats.

`search_symbol` excludes namespace declarations by default to reduce noise. Pass `includeNamespaces: true` or add `"namespace"` to the `kinds` filter to include them.

### Batch mode

Most tools support batch mode — processing multiple inputs in a single tool call:

- **Symbol-based tools** (`find_usages`, `get_symbol_info`, `find_implementations`, `go_to_definition`, `get_call_hierarchy`, `navigate_to`) accept a `symbols` array of objects, each with `{symbolName, kind, filePath, line, column}`.
- **File-based tools** (`get_file_errors`, `list_symbols_in_file`, `fix_usings`, `format_file`) accept a `filePaths` array of strings.
- **`search_symbol`** accepts a `queries` array of strings.
- **`browse_namespace`** accepts a `namespaceNames` array of strings.

Results are concatenated with `=== [N/total] label ===` separators. Shared options (e.g. `maxResults`, `kinds`, `mode`) are specified at the top level and apply to all items. Single-input parameters remain for backward compatibility.

### Language support

PSI file resolution is **language-agnostic** (`GetPsiFiles<KnownLanguage>()`), supporting C#, F#, VB, and any language with a ReSharper PSI implementation.

## Key Findings & Gotchas

### ReSharper SDK on Linux
- `JetBrains.ReSharper.SDK` 2025.3.3 **builds fine on Linux** with `dotnet build` targeting `net472`. The SDK provides reference assemblies.
- Rider 2025.3 loads `net472` plugins (confirmed by inspecting `ReSharperPlugin.HeapView.dll`).

### SolutionComponent attribute (2025.3 SDK)
The parameterless `[SolutionComponent]` constructor is **obsolete** in 2025.3. Must use:
```csharp
[SolutionComponent(Instantiation.ContainerAsyncAnyThreadSafe)]
```
The `Instantiation` enum lives in `JetBrains.Application.Parts`.

### Threading model
PSI reads run on ReSharper's JetPool through `McpToolExecution.Read`, using
`StartConstrainedReadActionAsync` and `IPsiFiles.AllDocumentsAreCommittedConstraint` (see below for why not
`AllDocumentsAreCommittedReadConstraint`).
Do not use ordinary .NET thread-pool tasks for PSI access. Read callbacks may be
interrupted and retried when IDE writes arrive; keep them free of side effects.

`IMcpAsyncTool` coordinates analysis and mutation. `ReadThenMain` prepares under a
background read lock and uses the SDK's main-thread continuation, which reruns
preparation if a write intervenes. `apply_suggestions` and `apply_quick_fix` use
this path; daemon analysis must never run under a write lock. Their scoped/bulb
actions own their write transactions. Listing and dry-run paths stay read-only.

Other `IMcpWriteTool` implementations retain main-thread write dispatch. Each
request has a solution-bound lifetime and a 120-second timeout; termination
cancels queued work and requests interruption of active background reads.

### ReSharper changes that write wrong text
A refactoring can leave a file's syntax tree out of step with its document, and every later edit of that tree then
writes at wrong offsets. Observed: Introduce Variable on a query in an expression-bodied member (`StatementUtil.ConvertToStatementBody`)
cut text from the next member, or threw when that range passed the end of the file. Two guards:
- Edit tools run their change through `PsiHelpers.ExecuteConditionally`, not `PsiTransactionCookie`'s: when a file
  the change touched has a tree whose text is not the document's, it throws, and the change rolls back.
- After a write tool fails or rolls back, `McpServerComponent` drops the trees of the files it touched that are out of
  step (all of them after a failure), so ReSharper parses those documents again.
- Neither reads the tree of a document with changes not parsed yet (`IPsiFiles.IsCommitted`), as `GetPsiFiles` asserts
  on it: the first skips that file, the second drops its tree. Nested transactions roll back during ordinary
  refactorings, so this case is common.

### Getting PSI files
`IPsiSourceFile.GetPrimaryPsiFile()` does not exist. For language-agnostic access:
```csharp
using JetBrains.ReSharper.Psi;
using JetBrains.ReSharper.Psi.Files;
sourceFile.GetPsiFiles<KnownLanguage>(PsiLanguageCategories.Primary); // the file's own tree, any language
```
Always pass `PsiLanguageCategories.Primary`. Without it, `GetPsiFiles` also builds injected-language files, which
runs ReSharper's injection scan over every string literal: slow, and it crashed with an NRE in `GetRuntimeFeatures`
on TPS files (the root cause of the old `go_to_definition` / `get_file_errors` crashes near string literals).
For a specific language: `sourceFile.GetDominantPsiFile<CSharpLanguage>()` (requires `T : PsiLanguageType`).

### Document coordinates
`DocumentCoords` takes typed intrinsics, not plain ints:
```csharp
var docLine = (Int32<DocLine>)(line - 1);    // 0-based
var docColumn = (Int32<DocColumn>)(column - 1);
var coords = new DocumentCoords(docLine, docColumn);
```

### Document range from tree nodes
`GetDocumentRange()` is an extension in `JetBrains.ReSharper.Psi.Tree.TreeNodeExtensions`. If overload resolution fails, call it explicitly:
```csharp
var range = TreeNodeExtensions.GetDocumentRange(node);
```

### Document offset to coordinates
`IDocument.GetCoordsByOffset()` is obsolete. Use:
```csharp
var coords = documentOffset.ToDocumentCoords();
```

### Type presentation
`PresentationLanguageForTests` does not exist. Use `CSharpLanguage.Instance` as fallback:
```csharp
var lang = declaredElement.PresentationLanguage ?? CSharpLanguage.Instance;
type.GetPresentableName(lang);
```

### Abstract check on types
`ITypeElement.IsAbstract()` doesn't exist. Cast to `IModifiersOwner`:
```csharp
if (typeElement is IModifiersOwner m) result["isAbstract"] = m.IsAbstract;
```
These are the metadata flags: `IsStatic` is true for every type, an interface is abstract, and a static class is
abstract and sealed.

### Namespace access
`GetContainingNamespace()` is on `ITypeElement`, not `IClrDeclaredElement`. For non-type elements, go via `GetContainingType().GetContainingNamespace()`.

### Symbol scope for namespace browsing
`LibrarySymbolScope` is in `JetBrains.ReSharper.Psi.Caches`:
```csharp
using JetBrains.ReSharper.Psi.Caches;
var symbolScope = psiServices.Symbols.GetSymbolScope(LibrarySymbolScope.NONE, caseSensitive: true);
var globalNs = symbolScope.GlobalNamespace;
globalNs.GetNestedNamespaces(symbolScope);
globalNs.GetNestedTypeElements(symbolScope);
```

### Project references (2025.3 SDK)
`GetProjectReferences` requires a `TargetFrameworkId`:
```csharp
using JetBrains.ProjectModel.Impl;
foreach (var tfm in project.TargetFrameworkIds)
    foreach (var reference in project.GetProjectReferences(tfm))
        var name = ProjectReferenceExtension.GetReferencedName(reference);
```
`IProjectToProjectReference` does **not** have `ResolveReferencedProject()` — use `GetReferencedName()`.

### Headless refactorings need a CompilationContextCookie
ReSharper's refactoring machinery reads the ambient `CompilationContextCookie` (e.g. the naming
suggestions built inside the `RenameDataModel` constructor resolve runtime features through it).
The IDE's actions establish that cookie before invoking a workflow; a headless caller must do it
itself, otherwise the machinery falls back to the universal context and NREs deep inside
`ModuleReferenceResolveContextExtensions.GetRuntimeFeatures` (observed on Rider 2026.2):
```csharp
var resolveContext = declaredElement.GetSourceFiles().FirstOrDefault()?.ResolveContext;
using var cookie = CompilationContextCookie.GetOrCreate(resolveContext);
```

### Rider protocol differs across versions: `RdFsRefreshRequest`
2025.3 (the SDK) builds `RdFsRefreshRequest(List<string>, bool)`; 2026.x builds `RdFsRefreshRequest(List<RdPath>, bool)`,
with `JetBrains.IDE.PathExtensions.ToRd(VirtualFileSystemPath)` in `JetBrains.Platform.Ide`. Binding either at
compile time breaks the other at run time, so `Disk/RefreshRequests.cs` finds the constructor by reflection.
`RdCall.Start` asserts the protocol thread: call it inside `IShellLocks.Tasks.StartNew(lifetime, Scheduling.MainGuard, ...)`.

### `AllDocumentsAreCommittedReadConstraint` is internal from 2026.3
The 2025.3 SDK has it public, so constructing it compiles, but Rider 2026.3 made the class internal, and every
tool call then failed with a `MethodAccessException` in `McpToolExecution`'s constructor. Use the public
`IPsiFiles.AllDocumentsAreCommittedConstraint`, which both versions have: in 2025.3 it is that same constraint; in
2026.3 it also requires that no PSI transaction is running (`IPsiTransactions.NoPsiTransactionConstraint`).

### Position resolution near string literals
Asking a string literal for references runs ReSharper's language-injection analysis, which NREs in
`GetRuntimeFeatures` without an ambient `CompilationContextCookie`. `PsiHelpers.ResolveAt` sets the cookie, skips
literal nodes (`PsiHelpers.IsLiteral`), and falls back to resolving the identifier text by name.

### Decompiled sources
`DecompiledSource` calls `IMetadataTranslator.TranslateTopLevelTypeElement` with the user's `TranslatorOptions`.
Method bodies only when `DecompilerSettings.DecompilerLegalNoticeAccepted` is set; otherwise a metadata view.
Never show the notice from a tool (it is a modal `MessageBox`).

### Small API traps
- `IPsiSourceFile.PsiModule` is a property; there is no `GetPsiModule()` extension for it.
- `psiFile.Descendants().OfType<T>()` returns a struct enumerator, not `IEnumerable<T>`: `foreach` it, no LINQ.
- A progress indicator serves one task: a second `Start`, or advancing past its total, logs an error (over a thousand for
  one conflict search). Give each ReSharper call its own `NullProgressIndicator.Create()`.
- A driven workflow's `ConflictSearcher.SearchConflicts` runs `PreExecute` and the change itself. `Execute` run again on
  the same data model reuses what that run left: Move Instance Method then added arguments twice and bound to a property
  rolled back. Run the change again only after a new `PreExecute`.
- ReSharper's scoped executor (`IModernManualScopedAction.ExecuteAction`) asserts that a document transaction is open and
  no PSI transaction is. An IDE command opens one; a tool opens it with `ISolution.CreateTransactionCookie`.

### Daemon API
`IDaemon` has no public "get current highlightings" API. For file errors, walk the PSI tree:
- `IErrorElement` nodes for syntax errors
- `reference.Resolve().ResolveErrorType` for unresolved references
`ResolveErrorType` is in `JetBrains.ReSharper.Psi.Resolve`.

Stages marked `GlobalAnalysisStage` (unused non-private types, members and parameters: `UnusedGlobalDeclarationStage`)
run only in a `DaemonProcessKind.GLOBAL_WARNINGS` pass, which the editor starts after the visible one once the
solution-wide analysis has the file's usages. `DaemonHighlightingCollector` runs that pass when the analysis has a
usage checker.

### Solution-wide analysis results
`SolutionAnalysisManager.IssueSet.AllIssues` holds the analysis' issues per file (`sourceFile.Ptr()`). Right after a
change, `IsFileUpToDate` is still true for files the analysis has not reached yet (the callers of a changed member are
marked later), while `SolutionAnalysisConfiguration.Completed` is already false: trust a file only when both say so.
`IIssueSet.TotalFilesToBeAnalyzed` counts the current pass, not the solution. With `WarningsMode` at
`DoNotShowAndDoNotRun`, the analysis keeps no warnings.

## File Map

```
CLAUDE.md                              # this file
README.md                              # user-facing docs
install-rider.sh                       # build + install script (auto-detects Rider version)
ReSharperMcp.sln                       # solution file
rider-plugin/META-INF/plugin.xml       # IntelliJ plugin descriptor
src/ReSharperMcp/
  ReSharperMcp.csproj                  # targets net472, refs JetBrains.ReSharper.SDK 2025.3.3
  McpShellComponent.cs                 # ShellComponent — owns HTTP server (process-level singleton)
  McpServerComponent.cs                # SolutionComponent — registers tools per solution
  McpHttpServer.cs                     # HttpListener-based MCP server with multi-solution routing
  PsiHelpers.cs                        # Shared: file lookup, name/position resolution, suggestions, snippets
  SymbolName.cs                        # Parses "Ns.Type.Member<T>(...)" as agents write it
  SolutionRoot.cs                      # Where relative paths start: solution directory and the work tree above it
  CompilationContexts.cs               # Ambient CompilationContextCookie of an element's own file
  SkippedElements.cs                   # Per-element guard for walks + the "skipped N elements" line
  DecompiledSource.cs                  # ReSharper decompiler / metadata view for compiled types
  McpInstructions.cs                   # Usage guide sent in the initialize response
  McpToolExecution.cs                  # Interruptible PSI reads and read-then-main-thread continuations
  Disk/
    DiskChanges.cs                     # FileSystemWatcher: source files changed since last taken
    DiskSync.cs                        # Reconcile + rescan + wait until Rider's copy matches disk; stale tracking
    RiderInternals.cs                  # Rider API missing from the SDK, found by reflection (RdPath)
    RefreshRequests.cs                 # RdFsRefreshRequest across Rider versions (reflection)
    GitChanges.cs                      # Files changed since a git ref (for get_file_errors changedSince)
  DaemonHighlightingCollector.cs       # Runs the daemon on a file and collects highlightings (used by diagnostics/quick-fix tools)
  Protocol/
    JsonRpc.cs                         # JSON-RPC request/response/error types
    McpTypes.cs                        # MCP types: InitializeResult, ToolDefinition, etc.
  Tools/
    IMcpTool.cs                        # Tool interface: Name, Description, InputSchema, Execute
    IMcpWriteTool.cs                   # Marker interface for write tools (write lock + PsiTransaction)
    IMcpEditTool.cs                    # Markers: edits source files (stale guard); expands arguments
    IMcpAsyncTool.cs                   # Read phase, then mutation phase, no lock held in between
    ToolBatch.cs                       # Batch runner with per-item isolation; ToolText
    ToolFailure.cs                     # One-line crash text
    FileArguments.cs                   # filePath / filePaths / symbols[].filePath of a call
    FindUsagesTool.cs                  # find_usages — IFinder.FindReferences()
    GetSymbolInfoTool.cs               # get_symbol_info — detailed symbol metadata
    FindImplementationsTool.cs         # find_implementations — FindInheritors/FindImplementingMembers
    GetFileErrorsTool.cs               # get_file_errors — PSI tree walk for errors
    SearchSymbolTool.cs                # search_symbol — substring search across declarations
    GoToDefinitionTool.cs              # go_to_definition — navigate to symbol declaration
    GetSolutionStructureTool.cs        # get_solution_structure — projects, TFMs, references
    BrowseNamespaceTool.cs             # browse_namespace — namespace hierarchy exploration
    ListSymbolsInFileTool.cs           # list_symbols_in_file — all declarations in a file
    FixUsingsTool.cs                   # fix_usings — add missing C# using directives
    FlowTool.cs                        # flow — control-flow summary with branch/loop/call inlining
    FormatFileTool.cs                  # format_file — CodeCleanupRunner (self-transacting write tool)
    GetSymbolSourceTool.cs             # get_symbol_source — full declaration source text
    GetCallHierarchyTool.cs            # get_call_hierarchy — incoming/outgoing call tree
    GetTypeHierarchyTool.cs            # get_type_hierarchy — supertype/subtype tree
    ValueTrackingTool.cs               # value_origin, value_destination: value tracking tree
    NavigateToTool.cs                  # navigate_to: Navigate To targets (base, derived, overloads, ...)
    GetDiagnosticsTool.cs              # get_diagnostics — daemon inspections with quick-fix availability
    InspectCodeTool.cs                 # inspect_code: daemon over a scope, issues as compact lines
    ListQuickFixesTool.cs              # list_quick_fixes — bulb actions at a position
    CompleteAtTool.cs                  # complete_at — code completion suggestions (main-thread dispatch)
    RenameSymbolTool.cs                # rename_symbol — semantic solution-wide rename (self-transacting write)
    GenerateMembersTool.cs             # generate_members — generate type members (write)
    ApplyQuickFixTool.cs               # apply_quick_fix — apply a bulb action (self-transacting write)
    ApplySuggestionsTool.cs            # apply_suggestions — file-wide scoped quick-fixes by inspection id
    SafeDeleteTool.cs                  # safe_delete: ReSharper's Safe Delete workflow, headless
    ChangeSignatureTool.cs             # change_signature: ReSharper's Change Signature model and refactoring
    MoveToNamespaceTool.cs             # move_to_namespace: ReSharper's Move to Namespace workflow, headless
    MoveToFolderTool.cs                # move_to_folder: ReSharper's Move to Folder workflow on files, headless
    MoveToFileTool.cs                  # move_to_file: ReSharper's Move to Another File workflow, headless
    AdjustNamespacesTool.cs            # adjust_namespaces: ReSharper's Adjust Namespaces workflow, headless
    MoveStaticMembersTool.cs           # move_static_members: ReSharper's Move Static Members workflow, headless
    ExtractMethodTool.cs               # extract_method: ReSharper's C# Extract Method workflows on a given selection, headless
    InlineSymbolTool.cs                # inline_symbol: ReSharper's Inline on a method, property, field or local variable, headless
    IntroduceSymbolTool.cs             # introduce_symbol: ReSharper's Introduce Variable, Field and Parameter on an expression, headless
    PullMembersUpTool.cs               # pull_members_up: ReSharper's Pull Members Up to a base class or interface, headless
    PushMembersDownTool.cs             # push_members_down: ReSharper's Push Members Down to the inheritors of a type, headless
    ExtractInterfaceTool.cs            # extract_interface: ReSharper's Extract Interface from a type, headless
    ExtractSuperclassTool.cs           # extract_superclass: ReSharper's Extract Superclass from a class, headless
    EncapsulateFieldTool.cs            # encapsulate_field: ReSharper's Encapsulate Field, headless
    MakeStaticTool.cs                  # make_static: ReSharper's Make Static on a method or property, headless
    MakeNonStaticTool.cs               # make_non_static: ReSharper's Make Non-Static on a static method, headless
    MoveInstanceMethodTool.cs          # move_instance_method: ReSharper's Move Instance Method on an instance method, headless
    ExtractClassTool.cs                # extract_class: ReSharper's Extract Class from members of a class or struct, headless
    TransformParametersTool.cs         # transform_parameters: ReSharper's Transform Parameters on a method or constructor, headless
    InlineParameterTool.cs             # inline_parameter: ReSharper's Inline Parameter on a parameter of a method or constructor, headless
    UseBaseTypeTool.cs                 # use_base_type: ReSharper's Use Base Type where Possible on a type, headless
    ConvertTool.cs                     # convert: ReSharper's Convert refactorings on members and types, headless
    InvertBooleanTool.cs               # invert_boolean: ReSharper's Invert Boolean on a field, property, method or local variable, headless
    CopyTypeTool.cs                    # copy_type: ReSharper's Copy Type, headless
    MoveTypeToOuterScopeTool.cs        # move_type_to_outer_scope: ReSharper's Move Type to Outer Scope, headless
    InlineClassTool.cs                 # inline_class: ReSharper's Inline Class, headless
    ChangeNullabilityTool.cs           # change_nullability: ReSharper's Change Nullability, headless
    MoveIntoMatchingFilesTool.cs       # move_into_matching_files: ReSharper's Move Types into Matching Files, headless
    ConvertUsingTool.cs                # convert_using: ReSharper's Convert to Global Using and back, headless
    RenameFileTool.cs                  # rename_file: ReSharper's Rename File, headless
    SafeDeleteFolderTool.cs            # safe_delete_folder: ReSharper's Safe Delete on folders and files, headless
    ApplyContextActionTool.cs          # apply_context_action: ReSharper's context actions at a caret or a selection
    RemoveUnusedReferencesTool.cs      # remove_unused_references: ReSharper's Remove Unused References, headless
    RefactoringConflicts.cs            # Conflicts as 'severity: description  path:line' lines
  HeadlessContext.cs                   # The data context the editor would give with the caret on a symbol or an expression selected
```

## Building & Installing

```bash
./install-rider.sh              # builds Release, creates JAR, copies to Rider plugin dir
# then restart Rider
```

Safe while Rider runs: the script deletes the old DLL before copying, so the running backend keeps its mapped copy.
Copying over it in place corrupted the mapped image and crashed the backend ("Bad IL range" on a watcher thread).
Rider asks to confirm exit; `kill -TERM` on the frontend process quits it gracefully without the dialog.

Override port: `RESHARPER_MCP_PORT=9999`

## Publishing

```bash
./publish.sh                    # builds plugin ZIP, uploads to JetBrains Marketplace
```

Requires `JB_MARKETPLACE_PAT` env var (or in `.env` file). Get a token at https://plugins.jetbrains.com/author/me/tokens.

Version is defined in `rider-plugin/src/main/resources/META-INF/plugin.xml` — update `<version>` and `<change-notes>` before publishing.

## Testing

```bash
# Initialize handshake
curl -s http://127.0.0.1:23741/ -X POST -H "Content-Type: application/json" \
  -d '{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"capabilities":{}}}'

# List tools
curl -s http://127.0.0.1:23741/ -X POST -H "Content-Type: application/json" \
  -d '{"jsonrpc":"2.0","id":2,"method":"tools/list","params":{}}'

# Find usages
curl -s http://127.0.0.1:23741/ -X POST -H "Content-Type: application/json" \
  -d '{"jsonrpc":"2.0","id":3,"method":"tools/call","params":{"name":"find_usages","arguments":{"filePath":"/path/to/File.cs","line":10,"column":18}}}'

# Get symbol info
curl -s http://127.0.0.1:23741/ -X POST -H "Content-Type: application/json" \
  -d '{"jsonrpc":"2.0","id":4,"method":"tools/call","params":{"name":"get_symbol_info","arguments":{"filePath":"/path/to/File.cs","line":10,"column":18}}}'

# Find implementations
curl -s http://127.0.0.1:23741/ -X POST -H "Content-Type: application/json" \
  -d '{"jsonrpc":"2.0","id":5,"method":"tools/call","params":{"name":"find_implementations","arguments":{"filePath":"/path/to/IFoo.cs","line":5,"column":18}}}'

# Get file errors
curl -s http://127.0.0.1:23741/ -X POST -H "Content-Type: application/json" \
  -d '{"jsonrpc":"2.0","id":6,"method":"tools/call","params":{"name":"get_file_errors","arguments":{"filePath":"/path/to/File.cs"}}}'

# Search symbols by name
curl -s http://127.0.0.1:23741/ -X POST -H "Content-Type: application/json" \
  -d '{"jsonrpc":"2.0","id":7,"method":"tools/call","params":{"name":"search_symbol","arguments":{"query":"Player","maxResults":10}}}'

# Go to definition (by name)
curl -s http://127.0.0.1:23741/ -X POST -H "Content-Type: application/json" \
  -d '{"jsonrpc":"2.0","id":8,"method":"tools/call","params":{"name":"go_to_definition","arguments":{"symbolName":"MyClass"}}}'

# Find usages by symbol name (no need for file:line:col)
curl -s http://127.0.0.1:23741/ -X POST -H "Content-Type: application/json" \
  -d '{"jsonrpc":"2.0","id":9,"method":"tools/call","params":{"name":"find_usages","arguments":{"symbolName":"IConnection"}}}'

# Find implementations by symbol name
curl -s http://127.0.0.1:23741/ -X POST -H "Content-Type: application/json" \
  -d '{"jsonrpc":"2.0","id":10,"method":"tools/call","params":{"name":"find_implementations","arguments":{"symbolName":"IConnection"}}}'

# List open solutions (multi-solution support)
curl -s http://127.0.0.1:23741/ -X POST -H "Content-Type: application/json" \
  -d '{"jsonrpc":"2.0","id":11,"method":"tools/call","params":{"name":"list_solutions","arguments":{}}}'

# Target a specific solution (when multiple are open)
curl -s http://127.0.0.1:23741/ -X POST -H "Content-Type: application/json" \
  -d '{"jsonrpc":"2.0","id":12,"method":"tools/call","params":{"name":"search_symbol","arguments":{"query":"Player","maxResults":10,"solutionName":"MyProject"}}}'
```

## Next Steps / Ideas

- SSE support for streaming results on large solutions
- NuGet packaging / JetBrains Marketplace distribution
- GitHub CI with release artifacts
- Proper Rider plugin with settings UI (port config, enable/disable)
### Symbol name resolution (`PsiHelpers.ResolveSymbolByName`)
Walks all PSI files looking for declarations matching the given name. Supports:
- Short names: `"MyClass"` → first match
- Qualified names: `"Namespace.MyClass"` → exact FQN match, falls back to short name match
- Nested types: `"MyClass.InnerType"`
- Skips `INamespace` elements to avoid noise
