# ReSharper MCP Server

An MCP (Model Context Protocol) server that runs inside the ReSharper/Rider backend process, exposing code intelligence features to AI assistants via HTTP.

Supports C#, F#, VB, and any language with a ReSharper PSI implementation.

## Tools

| Tool | Description |
|------|-------------|
| `find_usages` | Find all references to a symbol; rg-shaped `path` / `line: code` output, `mode: "files"`, `pathPrefix`, `excludeTests` |
| `get_symbol_info` | Detailed symbol info: kind, type, params, docs, base types, members |
| `find_implementations` | Find implementations of interfaces/abstract classes and overrides |
| `get_file_errors` | Fast compile check: syntax errors and unresolved references; `changedSince: "<git ref>"` checks every changed file |
| `search_symbol` | Search symbols by name (substring match) across the solution; `includeLibraries` adds referenced DLLs |
| `go_to_definition` | Navigate to a symbol's declaration with source text |
| `get_solution_structure` | List projects, target frameworks, and project references |
| `browse_namespace` | Browse namespace hierarchy: child namespaces and types |
| `list_symbols_in_file` | List all declarations in a file |
| `list_solutions` | List all open solutions across Rider instances |
| `fix_usings` | Fix missing using directives in C# files |
| `format_file` | Format, clean up, or apply code style to a file |
| `flow` | Describe control flow of a method or type: execution steps, branches, loops, error paths, inlined call targets |
| `get_symbol_source` | Get the full declaration source code of a symbol; decompiled source for symbols compiled into DLLs |
| `get_call_hierarchy` | Callers or callees of a member, from ReSharper's call tracking: interface and base calls, constructors, accessors, events and lambdas included |
| `get_type_hierarchy` | Get the inheritance hierarchy of a type: supertypes (base/interfaces) or subtypes |
| `value_origin` | Where a field, property, parameter, local or method result gets its values: ReSharper's Value Origin tree |
| `value_destination` | Where those values go: ReSharper's Value Destination tree |
| `navigate_to` | ReSharper's Navigate To: base, derived, implementations, type, overloads, extension methods, exposing and consuming APIs, referenced code, related files |
| `get_diagnostics` | Run daemon inspections on a file; reports severity, inspection id, message, location, and quick-fix availability |
| `inspect_code` | ReSharper's Inspect Code over the solution, or over projects, folders and files: one line per issue at or above `minSeverity`, with counts per inspection; `minSeverity: "error"` is the solution-wide compile check. With ReSharper's solution-wide analysis on, it answers at once and says what share of files is current; `wait` lets the analysis finish first, sending progress messages; `inspectionIds` keeps the inspections whose id starts with those given (`Unused` for unused code, non-private code only while the analysis is on, which the answer states) |
| `list_quick_fixes` | List the ReSharper quick-fixes (bulb actions) available at a position |
| `complete_at` | Get code completion suggestions at a caret position |

Write tools (modify source — require a write lock):

| Tool | Description |
|------|-------------|
| `rename_symbol` | Semantic, solution-wide rename of a symbol and all its references (supports `dryRun`) |
| `generate_members` | Generate members on a type (constructors, overrides, equality members, etc.) |
| `apply_quick_fix` | Apply a ReSharper quick-fix (bulb action) at a position |
| `apply_suggestions` | Apply inspection quick-fixes file-wide by inspection id (e.g. convert explicit constructor → primary constructor); position-free, `dryRun`/`all` supported |
| `safe_delete` | ReSharper's Safe Delete of a member, type or parameter, and only that one: refuses while usages would break (`force` overrides), removes a deleted parameter's arguments at every call; `dryRun` reports conflicts |
| `change_signature` | ReSharper's Change Signature: new name, return type and parameter list (add with a value for existing calls, remove, reorder, rename, retype), updating every call and override; refuses on conflicts and on removed parameters still used in a body |
| `move_to_namespace` | ReSharper's Move to Namespace: a type's namespace declaration changes and every file using it gets the using directives it needs; refuses on a type of the same name in the target (`force` overrides); `dryRun` reports conflicts |
| `move_to_folder` | ReSharper's Move to Folder: files of one project move to another folder (created if missing), their namespaces follow it, and files using their types get the using directives they need; refuses a file name the target already has; `dryRun` reports conflicts |
| `move_to_file` | ReSharper's Move to Another File: a type declaration moves to a new file in the same folder (named after the type by default) with the namespace and using directives it needs; a type alone in its file gets the file renamed; refuses a file name the folder already has |
| `adjust_namespaces` | ReSharper's Adjust Namespaces: in projects, folders or files, namespace declarations change to match their folders and files using the types get the using directives they need; refuses on conflicts (`force` overrides); `dryRun` lists the changes |
| `move_static_members` | ReSharper's Move Static Members: static methods, properties, fields and events of one type move to an existing class or struct, and every usage goes through it; refuses on conflicts (`force` overrides); `dryRun` lists the conflicts |
| `extract_method` | ReSharper's Extract Method on C# statements (by lines) or one expression (by columns): a new method in the same type takes the variables the code reads as parameters, and the selection becomes a call; refuses on conflicts (`force` overrides), such as a method of the same name and parameters; `dryRun` shows the new method |
| `inline_symbol` | ReSharper's Inline on a method, property, field or local variable: every usage gets the body or the value, and the declaration is removed; refuses on conflicts (`force` overrides), such as a private member the call site cannot reach; `dryRun` changes nothing |
| `pull_members_up` | ReSharper's Pull Members Up: members of one type move to a base class or interface declared in source; to an interface, or with `makeAbstract`, the target gets abstract declarations and the members stay as their implementations; refuses on conflicts (`force` overrides), such as a moved member that uses one left behind; `dryRun` lists the conflicts |
| `push_members_down` | ReSharper's Push Members Down: members of one type move to its direct inheritors declared in source, all or those in `targetTypes` (from an interface, only inheriting interfaces); with `makeAbstract`, the type keeps abstract declarations that the copies override; refuses on conflicts (`force` overrides), such as a usage through the type that loses the member; `dryRun` lists the conflicts |
| `extract_interface` | ReSharper's Extract Interface: a new interface declares the `members` chosen (by default the public instance members the type declares), and the type implements it; in a new file named after it, or with `sameFile` in the type's file; refuses on conflicts (`force` overrides), such as a type of that name in the namespace; `dryRun` lists the conflicts |
| `extract_superclass` | ReSharper's Extract Superclass: a new class between a class and its base type gets the `members` chosen (none by default), and the class inherits it; members in `abstractMembers` stay and get abstract declarations in the new class; in a new file named after it, or with `sameFile` in the class's file; refuses on conflicts (`force` overrides), such as a moved member that uses one left behind; `dryRun` lists the conflicts |
| `encapsulate_field` | ReSharper's Encapsulate Field: a property wraps a field and its usages use it; the one property that already returns the field, if there is one, is used instead; `propertyName` defaults to ReSharper's suggestion, `autoProperty` replaces the field with an auto-property; refuses on conflicts (`force` overrides); `dryRun` lists the conflicts |
| `make_static` | ReSharper's Make Static: an instance method or property becomes static and its callers are updated; `option` says what replaces the instance the body uses: `addThis` (a parameter of the containing type, `thisParameterName`), `addParameters` (a parameter for each instance value used) or `noParameters`; default ReSharper's choice; a property is made static as is; refuses on conflicts (`force` overrides); `dryRun` lists the conflicts |
| `make_non_static` | ReSharper's Make Non-Static: a static method moves to the type of `thisParameter` (default: the first parameter of a class, struct or interface declared in source), which becomes `this`, and callers call it on the argument; refuses on conflicts (`force` overrides), such as a member of that signature in the target type; `dryRun` lists the conflicts |
| `move_instance_method` | ReSharper's Move Instance Method: an instance method moves to the type of `target`, a parameter, field or property (default: the first parameter that can receive it), and callers call it on that value; what the body used from the old type comes through a parameter, and a non-public field it used through a new property; refuses a method that can be overridden or implements another member, and refuses on conflicts (`force` overrides), such as a member of that signature in the target type or a field to wrap; `dryRun` lists the conflicts |
| `extract_class` | ReSharper's Extract Class: `members` of a class or struct move to a new class, which the type holds in a field (`fieldName`), and their usages go through it; `delegateMembers` move too and leave a member delegating to them; the new class goes to a new file named after it (`className`, default ReSharper's), or with `sameFile` into the type's file; refuses a file name that exists, and refuses on conflicts; `dryRun` lists the conflicts |
| `transform_parameters` | ReSharper's Transform Parameters: `parameters` of a method or constructor (default: those passed by value) replaced by one parameter of a new type, a class with properties, a class with fields, or a record (`as`), named `className` (default: the method's name and `Parameters`); every call and override follows; refuses on conflicts; `dryRun` lists the conflicts |
| `introduce_symbol` | ReSharper's Introduce Variable, Field and Parameter on an expression selected by line and columns: a local variable, field, constant or parameter takes its value, and the expression, or every equal one with `allOccurrences`, becomes its name; a parameter is passed by every call; refuses on conflicts (`force` overrides), such as a parameter name already in use; `dryRun` changes nothing |
| `inline_parameter` | ReSharper's Inline Parameter: a `parameter` of a method or constructor removed, with the value every call passes, or its default, put in the body, overrides included; refuses calls passing different values, a `params` method, and conflicts; `dryRun` lists the conflicts |
| `use_base_type` | ReSharper's Use Base Type where Possible: a type replaced with a `baseType` (default: the only one, `object` aside) in the variables, parameters, fields and return types that use only what it has; `changeIs` and `changeTypeOf` for `is` checks and typeof; refuses on conflicts; `dryRun` lists the conflicts |
| `convert` | ReSharper's Convert refactorings, `to`: `method` (from a property or indexer), `property` or `indexer` (from a method), `auto_property`, `interface` (from an abstract class), `abstract_class` (from an interface), `extension` or `static` (a static method and an extension method, both ways), `factory_method` (from a constructor), `partial` (`members` moved to a new part in a new file, `fileName`); `name` for the new member; usages follow; refuses on conflicts; `dryRun` lists the conflicts. A primary constructor comes from `apply_quick_fix`, fixId `ConvertToPrimaryConstructorFix` |
| `invert_boolean` | ReSharper's Invert Boolean on a boolean field, property, method or local variable: the new `name` and the opposite value, every usage negated; parameters refused, since ReSharper leaves the calls' arguments as they are; refuses on conflicts; `dryRun` lists the conflicts |
| `copy_type` | ReSharper's Copy Type: a copy of a type under a new `name`, in a new file next to each of its files, with its usings; `namespace` for another namespace; a nested type is copied within its containing type; refuses on conflicts; `dryRun` lists the conflicts |
| `move_type_to_outer_scope` | ReSharper's Move Type to Outer Scope: a nested type moved next to its containing type, `name` to rename it, usages updated; refuses on conflicts; `dryRun` lists the conflicts |
| `inline_class` | ReSharper's Inline Class on a field or property: the members of its class move into the type holding it, usages through the field call them directly, the class is deleted (its file stays); refuses on conflicts; `dryRun` lists the conflicts |
| `change_nullability` | ReSharper's Change Nullability: a field, property, method's return, parameter or local variable made nullable (`string` to `string?`); as in ReSharper, implementations, overrides and readers are left as they are; refuses on conflicts; `dryRun` lists the conflicts |
| `move_into_matching_files` | ReSharper's Move Types into Matching Files over a `scope` of projects, folders and files: types sharing a file move to new files of their names, a file holding one type of another name is renamed; lists each move; refuses on conflicts; `dryRun` lists them |
| `convert_using` | ReSharper's Convert to Global Using and back: `to` `global` moves a using of `namespace` into the project's global usings file (`fileName`, created when missing) and removes it from every file; `to` `local` removes a global using and adds a using to each file that needs it; refuses on conflicts; `dryRun` lists them |
| `rename_file` | ReSharper's Rename File: a source file renamed in its project; its types keep their names (`rename_symbol` renames a type); refuses a name the folder already has; `dryRun` checks without changing anything |
| `safe_delete_folder` | ReSharper's Safe Delete on folders and files: deleted from the project and from disk; refused while code outside them uses what they declare, each usage listed; usings of namespaces left empty removed; `dryRun` lists the usages |
| `apply_context_action` | ReSharper's context actions at a caret or a selection (introduce or inline a type alias, to statement body, target-typed new, ...): listed without `action`, the chosen one run by type, text or index; actions that open a dialog left out |
| `remove_unused_references` | ReSharper's Remove Unused References: the assembly, project and NuGet package references no code of a project uses, listed with `dryRun`, removed otherwise (all, or the names given) |

### Symbol resolution

Tools that operate on a symbol accept two modes:
- **By position** — `filePath` + `line` + `column` (1-based)
- **By name** — `symbolName` (e.g. `"MyClass"`, `"MyClass.MyMethod"`, `"Namespace.MyClass"`, `"Wait<M>"`, `"Execute(int)"`)

Names are looked up in sources first, then in referenced assemblies (types and `Type.Member`), then in sources ignoring case. An optional `kind` filter (`"type"`, `"method"`, `"property"`, `"field"`, `"event"`) helps disambiguate. When multiple symbols match, tools return an ambiguity error listing all candidates with their qualified names, kinds, and locations. When nothing matches, the error lists up to five similar names.

File paths may be absolute, or relative to the repository root or the solution's folder.

### Files edited outside Rider

Before every call the server checks the files the call names, and the files it saw change on disk, against Rider's copy. A stale copy is reconciled with disk the way Rider does when its own file watcher reports a change, and Rider is asked to rescan, so a new file joins its project. A file open in an editor tab reloads at Rider's pace; the call waits up to 10 s for it. A copy with unsaved edits in Rider is never touched; the result notes that it reflects Rider's copy.

Edit tools (`fix_usings`, `format_file`, `rename_symbol`, `generate_members`, `apply_quick_fix`, `apply_suggestions`) refuse to run while Rider's copy of a named or changed file still differs from disk, because the edit would be applied to the old text and saved over the new one. `dryRun: true` calls are never refused.

### Failures

- A type or member ReSharper cannot read is skipped, and the result ends with `skipped N elements ReSharper failed to read (...)`.
- In a batch, a failing item reports one error line under its header; the other items still answer.
- A crash is reported as one line (`ReSharper failed on <tool>: <ExceptionType>: <message>`). The stack trace goes to the Rider log.

### Batch mode

Most tools support batch mode — processing multiple inputs in a single call. This reduces round-trips when querying several symbols or files at once:

- **Symbol-based tools** (`find_usages`, `get_symbol_info`, `find_implementations`, `go_to_definition`, `get_call_hierarchy`, `navigate_to`) accept a `symbols` array of `{symbolName, kind, filePath, line, column}` objects.
- **File-based tools** (`get_file_errors`, `list_symbols_in_file`, `fix_usings`, `format_file`) accept a `filePaths` array of strings.
- **`search_symbol`** accepts a `queries` array of strings.
- **`browse_namespace`** accepts a `namespaceNames` array of strings.

Results are concatenated with `=== [N/total] label ===` separators. Shared options (e.g. `maxResults`, `kinds`, `mode`) apply to all items in the batch. Original single-input parameters remain for backward compatibility.

### Health check

`GET http://127.0.0.1:23741/health` answers plain JSON without an MCP session, e.g. for a session-start hook:

```json
{"solutions":[{"name":"TPS.All","path":"/…/TPS.All.sln","indexing":false,"pendingDiskChanges":0}],"indexing":false,"pendingDiskChanges":0}
```

While indexing is in progress, tool results end with `(index still building — results may be incomplete)`. The `initialize` response carries a short usage guide in `instructions`.

## Installation

### From JetBrains Marketplace

Install the plugin from Rider: **Settings → Plugins → Marketplace** → search for "MCP Server for Code Intelligence".

### From source

```bash
./install-rider.sh
# Restart Rider
```

The script builds the plugin and copies it to your local Rider plugin directory.

### ReSharper in Visual Studio

Requires ReSharper 2026.2 in Visual Studio 2026. Visual Studio gets the read-only tools above (without `complete_at`)
and forty edit tools, `rename_symbol`, `safe_delete`, `change_signature`, `move_to_namespace`, `move_to_folder`, `move_to_file`,
`adjust_namespaces`, `move_static_members`, `extract_method`, `inline_symbol`, `introduce_symbol`, `pull_members_up`, `push_members_down`, `extract_interface`, `extract_superclass`, `encapsulate_field`, `make_static`, `make_non_static`, `move_instance_method`, `extract_class`, `transform_parameters`, `inline_parameter`, `use_base_type`, `convert`, `invert_boolean`, `copy_type`, `move_type_to_outer_scope`, `inline_class`, `change_nullability`, `move_into_matching_files`, `convert_using`, `rename_file`, `safe_delete_folder`, `apply_context_action`, `remove_unused_references`, `format_file`, `generate_members`, `apply_quick_fix`, `apply_suggestions` and `fix_usings`, which save the files they change. A file that already had unsaved edits in Visual Studio is changed but not saved, and the result names it.

#### Set up with an agent

Steps for a coding agent that sets this up on a Windows machine. Step 4 is for the person at the machine: it happens
in ReSharper's own window, which has no command line.

1. Check the requirements: Visual Studio 2026 with ReSharper 2026.2.x (Visual Studio menu Extensions, ReSharper,
   Help, About). The package loads on ReSharper 2026.2 only.
2. Download the latest package into a local folder:

   ```powershell
   $dir = "$env:LOCALAPPDATA\ReSharperMcp\packages"
   New-Item -ItemType Directory -Force $dir | Out-Null
   $release = Invoke-RestMethod https://api.github.com/repos/sonatique/resharper-mcp/releases/latest
   $asset = $release.assets | Where-Object name -like "*.nupkg" | Select-Object -First 1
   Invoke-WebRequest $asset.browser_download_url -OutFile "$dir\$($asset.name)"
   ```

3. Register the server in the MCP client as an HTTP server named `resharper` at `http://127.0.0.1:23741/` (see
   [MCP client configuration](#mcp-client-configuration)). The tools appear in a session started after step 4.
4. Ask the person to install the package:
   1. In Visual Studio: Extensions, ReSharper, Extension Manager. Click Options, then Add: name `Local`, source the
      folder from step 2. Save.
   2. Back in Extension Manager, search for "MCP Server for Code Intelligence" and install it.
   3. Close every Visual Studio window, and check in Task Manager that no `devenv.exe` or `ReSharper.Backend64c.exe`
      is left: ReSharper applies the package then.
   4. Start Visual Studio and open a solution.
5. Check: `Invoke-RestMethod http://127.0.0.1:23741/health` lists the open solution with `indexing` false.

Do not run a ReSharper installer and do not edit ReSharper's settings files: both can disturb ReSharper in an open
Visual Studio.

To update, download the new package into the same folder (step 2) and repeat step 4; Extension Manager offers it as an
update.

#### Build it yourself

```powershell
.\build-vs.ps1    # writes visual-studio\out\ReSharperMcp.CodeIntelligence.<version>.nupkg
```

Add `visual-studio\out` as the Extension Manager source in step 4 above.

To try it without touching your Visual Studio, install it in an experimental hive. The installer must be the ReSharper
offline installer (`JetBrains.ReSharper.<version>.Checked.exe`) of the version the package was built for:

```powershell
.\install-vs-hive.ps1 -Installer <path to the installer> -Solution <path to a .sln>
```

The server works with ReSharper in-process and out-of-process. Out-of-process, it runs in the `ReSharper.Backend`
process that each Visual Studio window starts. Several Visual Studio windows share one endpoint, as several Rider
instances do.

## MCP client configuration

Add to your MCP client config (e.g. Claude Code `settings.json`):

```json
{
  "mcpServers": {
    "resharper": {
      "type": "http",
      "url": "http://127.0.0.1:23741/"
    }
  }
}
```

The server starts automatically when you open a solution in Rider or Visual Studio.

Set `RESHARPER_MCP_PORT` environment variable to override the default port.

With several solutions open, pass `solutionName`, or a `filePath` that picks one: an absolute path picks the solution whose git work tree contains it; a relative path picks the one solution where it exists (in several, the call asks for `solutionName`).

### Point agents at the tools

The `initialize` response carries a short guide that maps questions to tools (who calls what, where a value comes
from, base and derived symbols, ...), and MCP clients pass it to the agent. While the IDE is closed there is no
server, so the agent gets neither the tools nor the guide. Add this to the C# repository's agent instructions file
(for example `AGENTS.md`), with the solution path filled in:

```markdown
## Code navigation

This C# solution has ReSharper MCP (the `resharper` tools). For structure questions (architecture, who calls what,
where a value comes from, base and derived types), use the `resharper` tools before text search or reading whole files.

If the `resharper` tools are missing, the solution is not open in Visual Studio:
1. Open it: `Invoke-Item "<path to the .sln or .slnx>"`.
2. Wait until `Invoke-RestMethod http://127.0.0.1:23741/health` lists the solution with `indexing` false.
3. Call a `resharper` tool again, or start a new session, so the client connects.
```

If the agent's client can run a command when a session starts, this one tells the agent at once whether the tools
are ready:

```powershell
try {
    $health = Invoke-RestMethod http://127.0.0.1:23741/health -TimeoutSec 2
    "ReSharper MCP ready: " + (($health.solutions | ForEach-Object { "$($_.name) (indexing: $($_.indexing))" }) -join ", ")
} catch {
    "ReSharper MCP is not running: open the solution in Visual Studio first."
}
```

## Building

```bash
# Build the .NET backend
dotnet build src/ReSharperMcp/ReSharperMcp.csproj -c Release

# Build a distributable plugin ZIP
./build-plugin.sh
```

## Architecture

- Runs as a ReSharper `SolutionComponent` (activated when a solution opens, stopped when it closes)
- Hosts an HTTP server on `127.0.0.1:23741` implementing MCP over JSON-RPC 2.0
- Uses ReSharper's PSI (Program Structure Interface) APIs for code analysis
- Two-part Rider plugin: minimal JVM JAR (plugin descriptor) + .NET backend DLL
- Targets `net472` (required by the ReSharper host process)
