# XAML (Uno & Avalonia)

> The client is in `src/xaml/`, the .NET language server in `xaml-server/`, and the grammar, templates and language configuration in `resources/xaml/`.

Self-contained XAML language support for [Uno Platform](https://platform.uno/) and
[Avalonia UI](https://avaloniaui.net/) projects in VS Code: highlighting, completion, diagnostics,
navigation, formatting, and scaffolding — with particular attention to Uno's platform-conditional
XAML (`xmlns:android="http://uno.ui/android"` and friends), which no general-purpose XAML
extension checks.

This extension is a community project and is **not affiliated with, endorsed by, or sponsored by
Uno Platform or AvaloniaUI**.

## Why this exists

Most XAML support in VS Code comes from extensions built for WPF/UWP that don't know Uno's
conditional-XAML dialect, or from heavier IDEs. RT4VSC's XAML support needs no other extension, and it degrades gracefully — from full
IntelliSense down to plain syntax highlighting — depending on what's installed in your
environment, rather than failing outright.

## Features

| Feature | Description |
|---|---|
| Syntax highlighting | TextMate grammar for `.xaml`, including markup extensions and Uno's conditional prefixes. |
| Semantic highlighting | LSP semantic tokens layered over the grammar, so the editor colors what the server can actually prove: resolved element and attached-property owners as types (framework types distinguished from your own controls), attribute names as properties or events, valid enum literals, `x:Name`/`x:Key` declarations, markup-extension names, and resource keys that really exist. Anything unresolved keeps the grammar's color rather than being guessed at. |
| Completion | Elements, properties, attached properties, enum values, named colors for `Brush`- and `Color`-typed properties, markup extensions (`{Binding}`, `{StaticResource}`, `{x:Bind}`, ...), and resource keys, drawn from a merged view of your restored NuGet packages and your project's own source types. Candidates are ordered by relevance: an element's own properties before inherited ones, then attached properties, then `x:` directives; enum values in declaration order. Inside a parent, child-element candidates are ranked by its `[ContentProperty]` — the types that can actually go there come first (a `Border`'s single child, a `Panel`'s children), and that property's own property element heads the property-element group. Nothing is filtered out, only reordered. |
| Color decorators | An inline swatch on every recognized color literal — `#RGB`/`#RRGGBB`, `#ARGB`/`#AARRGGBB` (alpha first, XAML's own convention), and the 141 named colors, case-insensitive — on `Brush`- and `Color`-typed attributes, `<Color>` element text, and `Setter` values, plus a click-through color picker that writes the edit back in whichever of those spellings you choose. |
| Diagnostics | Malformed markup, duplicate `x:Name`/`x:Key`, unknown elements/properties, invalid enum literals, and — the headline feature — Uno conditional-XAML prefix mistakes. See [Diagnostics](#diagnostics) below. |
| Quick fixes | Lightbulb repairs for most of those diagnostics: add a missing prefix to `mc:Ignorable` (declaring `xmlns:mc` too when the file has none) or take a wrongly-listed one out, rebind an included-on-Windows prefix to the presentation namespace, delete a duplicate attribute, close or rename an unmatched tag, and correct a misspelled property or enum literal to the nearest real one. |
| Hover | Type and member documentation for elements, attributes, and resource references. |
| Go to Definition / Find References | Jump from a `StaticResource`/`ThemeResource` key, a custom control element, or an `{x:Bind}` path segment to where it is declared, and find every place a resource key or an `x:Name` is used. |
| Rename Symbol | Renames a resource key (`x:Key`, updating every `{StaticResource}`/`{ThemeResource}` usage) across the current project and the projects it references — other consumers of a shared library's key, outside that reference closure, are not updated, so rename from the library's own declaration to reach only it, or run Find References first. An element name (`x:Name`, updating every `ElementName=`/`Storyboard.TargetName` usage) is renamed across the current project's own `.xaml` files, since an `x:Name` never crosses a project boundary. XAML-only: an `{x:Bind}` reference to a code-behind member is left untouched, since that's a C# field/property rename — handled by your C# extension, not this one. |
| Document symbols | Populates the Outline view and editor breadcrumbs with the document's element tree. |
| Formatting | Format Document and Format Selection, with configurable attribute wrapping and ordering. |
| File nesting | Turns on VS Code's Explorer file nesting, so `Foo.xaml.cs` and `Foo.axaml.cs` fold under their markup file. Set `explorer.fileNesting.enabled` to `false` to undo it. |
| Scaffolding | `Uno: New Page`, `Uno: New UserControl`, `Uno: New ResourceDictionary`; `Avalonia: New Window`, `Avalonia: New UserControl`, `Avalonia: New ResourceDictionary`, `Avalonia: New Styles` (explorer context menu, showing the set that matches the workspace), and `XAML: Switch Markup ↔ Code-Behind`. |

## Avalonia

`.axaml` files (and `.xaml` files whose root declares `xmlns="https://github.com/avaloniaui"`) get
the same feature set, adapted to Avalonia:

- The default namespace resolves through the `[XmlnsDefinition]` attributes in your restored
  packages, so Avalonia's controls and any third-party library mapped onto
  `https://github.com/avaloniaui` (Fluent theme, Xaml.Behaviors, ...) complete and validate.
- Content properties come from Avalonia's `[Content]` attribute; attached properties from
  `AttachedProperty<T>` fields; custom controls from `AvaloniaProperty.Register*` calls in your source.
- `{Binding}`, `{CompiledBinding}` and `{ReflectionBinding}` paths complete against the nearest
  `x:DataType`. Markup-extension completion offers Avalonia's set (`{DynamicResource}`,
  `{x:Static}`, `{RelativeSource}`, `{OnPlatform}`, ...), and `{DynamicResource}` keys navigate
  and rename like `{StaticResource}` ones.
- `x:DataType` and `x:CompileBindings` complete as directives; `Classes.name="..."` toggles and
  `Owner.Property` forms such as `TextElement.FontSize` are not flagged.
- Uno's conditional-XAML rules (`UNO0201`–`UNO0204`) never run on an Avalonia document.

If the official Avalonia extension is also installed, both will offer features on `.axaml`
files; VS Code merges the results.

## Requirements

- **.NET 8.0 runtime or later**, for the language server (completion, diagnostics, hover,
  navigation, formatting, document symbols). The extension looks for `dotnet` on your `PATH`
  first, then under `DOTNET_ROOT` and the standard install locations (`/usr/local/share/dotnet`,
  `/opt/homebrew/bin`, `/usr/share/dotnet`, `/usr/lib/dotnet`, `~/.dotnet`, `%ProgramFiles%\dotnet`,
  `%LOCALAPPDATA%\Microsoft\dotnet`). Without one, the extension still activates in a degraded
  mode: syntax highlighting and the scaffolding/switch commands keep working, since they're
  implemented entirely in the client.
- **`dotnet restore`** run at least once on your Uno project, for full IntelliSense against your
  NuGet packages (element/property completion for `Grid`, `TextBlock`, and the rest of the WinUI
  surface, plus diagnostics that need to know a type exists). Before the first restore, completion
  and diagnostics still work for your **own** source-defined controls and properties — just not
  for anything that ships in a package. Semantic highlighting follows the same line: your own
  controls and their members are highlighted before a restore, library types only after one.
- **`<ProjectReference>` is followed**, so the custom controls, attached properties and
  `x:Key` resources declared in a referenced class library are visible to the XAML in the
  project that references it — the standard Uno App + shared-library layout works as one.
- No dependency on any other VS Code extension. It's a plain XAML `TextMate` grammar plus an
  independent language server, so it works whether or not you also have a C# extension installed.

### Works alongside your C# extension of choice

RT4VSC's XAML support only registers the `xaml` language and its own commands — it does not touch C#
files, does not register a C# language server, and does not conflict with
[ReSharper for VS Code](https://www.jetbrains.com/resharper-vscode/), the official C# extension,
or any other C# tooling. Use whichever one you already have for `.cs` editing; this extension
handles `.xaml` alongside it.

## The degradation ladder

Every layer below is optional. Losing one narrows what the extension can do — it never breaks
what's left:

1. **No .NET runtime found** → the extension activates in client-only mode: syntax highlighting,
   New Page / New UserControl / New ResourceDictionary, and Switch XAML ↔ Code-Behind all work.
   Completion, diagnostics, semantic highlighting, hover, navigation, formatting, and document
   symbols are unavailable until a .NET 8+ runtime is installed (a one-click prompt links to the
   download).
2. **.NET runtime present, no `dotnet restore` yet** → the language server starts, but no
   project's NuGet metadata is loaded. Well-formedness (`UNO0001`–`UNO0003`), the Uno
   conditional-XAML rules (`UNO0201`–`UNO0204`) and the duplicate `x:Name`/`x:Key` checks
   (`UNO0104`/`UNO0105`) all still run — none of them needs a type to exist, only the document's
   own text. Completion and hover still work for source-defined types in your own project (a
   custom `Control` subclass and its properties, for example). What waits for the restore is
   everything that has to know a type exists: unknown element (`UNO0101`), unknown property
   (`UNO0102`), invalid enum literal (`UNO0103`), and completion for anything defined in a
   referenced package (WinUI's own controls, or a NuGet component library).
3. **Restored, but a project fails to resolve** (a missing `project.assets.json`, a broken
   reference) → that one project's XAML degrades to step 2's behavior; other projects in the
   workspace are unaffected.
4. **Fully restored project** → complete completion, diagnostics, hover, and navigation against
   both your source and your package references.

At every step, an unresolvable construct (an unknown prefix, an unresolvable type, a malformed
value) produces **silence, not a wrong answer** — a missing suggestion or diagnostic is a
nuisance; a wrong one trains you to ignore the tool.

## Diagnostics

| Code | Severity | Meaning |
|---|---|---|
| `UNO0001` | Error | Malformed markup — a missing end tag. |
| `UNO0002` | Error | A duplicate attribute on one element. |
| `UNO0003` | Error | A malformed markup-extension attribute value (e.g. an unbalanced `{Binding ...}`). |
| `UNO0101` | Warning | Unknown element (not found in your project's resolved metadata). |
| `UNO0102` | Warning | Unknown property or attached property. |
| `UNO0103` | Error | A literal value that isn't a member of the property's enum type. |
| `UNO0104` | Error | A duplicate `x:Name` within one namescope and one conditional-XAML platform bucket. |
| `UNO0105` | Error | A duplicate `x:Key` among the direct children of one element (one resource dictionary). |
| `UNO0201` | Error | An excluded-on-Windows conditional prefix (`android`, `ios`, `wasm`, `macos`, `skia`, `netstdref`, `not_win`) is declared but missing from `mc:Ignorable` — the Windows XAML parser will fail on the file. |
| `UNO0202` | Error | An included-on-Windows prefix (`win`, `not_android`, `not_ios`, `not_wasm`, `not_macos`, `not_skia`, `not_netstdref`) is listed in `mc:Ignorable` — that platform's markup will silently disappear everywhere. |
| `UNO0203` | Error | An included-on-Windows prefix's xmlns doesn't resolve to the WinUI presentation namespace. |
| `UNO0204` | Hint | A `http://uno.ui/...` conditional URI whose platform token isn't recognized (usually a typo). |

`UNO0001`–`UNO0003` and `UNO0201`–`UNO0204` need no project metadata and no restore — they fire
on the very first keystroke of a new file, since they're judged purely from the document's own
markup, `xmlns` and `mc:Ignorable` declarations. `UNO0104` and `UNO0105` are the same kind of
check — a duplicate name is a duplicate whether or not any assembly ever resolved — so they need
no restore either. Only `UNO0101`–`UNO0103` follow the degradation ladder above.

Every code above except `UNO0003`, `UNO0101`, `UNO0104`, `UNO0105` and `UNO0204` offers a quick
fix on the lightbulb (`⌘.` / `Ctrl+.`); the rest have no single right repair, and a wrong quick fix
is worse than none.

## Settings

| Setting | Type | Default | Description |
|---|---|---|---|
| `rt4vsc.xaml.format.attributesPerLineThreshold` | number | `3` | When an element has more attributes than this, Format Document puts each attribute on its own line. |
| `rt4vsc.xaml.format.orderAttributes` | boolean | `true` | Sort attributes into conventional XAML order when formatting. See [Formatting](#formatting) for the exact groups. |
| `rt4vsc.xaml.trace.server` | string (`off` \| `messages` \| `verbose`) | `off` | LSP protocol tracing between the client and the language server, for diagnosing extension issues. |

### Formatting

Format Document rebuilds the file from its parse tree. Attribute *values*, comments, CDATA and
text content are copied out of the original byte-for-byte — only their position changes.

With `rt4vsc.xaml.format.orderAttributes` on (the default), attributes sort into four groups, in this
order:

1. `x:Class`, `x:Key`, `x:Uid`, `x:Name`, `Name` — in that order.
2. Layout attached properties: `Grid.Row`, `Grid.RowSpan`, `Grid.Column`, `Grid.ColumnSpan`,
   `Canvas.Left`, `Canvas.Top`, `Canvas.ZIndex` — in that order.
3. Sizing and alignment: `Width`, `Height`, `MinWidth`, `MinHeight`, `MaxWidth`, `MaxHeight`,
   `Margin`, `Padding`, `HorizontalAlignment`, `VerticalAlignment` — in that order.
4. Everything else, alphabetically. Event handlers are ordinary attributes here — they sort
   alphabetically among the rest rather than being pushed to the end.

Turning the setting off leaves attributes in the order you wrote them. One thing it does *not*
change: on the root element the `xmlns` declarations are always pulled to the front and always
printed one per line — default `xmlns` first, then `xmlns:x`, then the rest alphabetically by
prefix — no matter what `orderAttributes` or `attributesPerLineThreshold` say. That block is a
file's header, and a wrapped or reordered one is the first thing that makes an Uno page hard to
read.

Format Selection runs the same printer at element granularity. Your selection is rounded out to
whole lines, and every element that fits inside it completely is reprinted where it already sits —
outermost first, so selecting the outer half of a nested pair reformats the whole subtree. Nothing
outside those elements changes: not the siblings above and below, not the comments between them,
not the selected element's own indentation, which is what the reprinted subtree is laid out
relative to.

## Known limitations (v1)

- **No Hot Reload or debugging integration.** This extension is XAML editing tooling only; it
  doesn't launch, attach to, or hot-reload a running Uno app. Use your existing .NET debugging
  setup for that.
- **A custom control is only validated when its base chain reaches a restored package type.**
  Your own controls are validated like any other element — unknown properties (`UNO0102`) and
  invalid enum literals (`UNO0103`) fire on them, judged against their declared properties plus
  everything they inherit, once the chain of base classes (through your other source types) lands
  on a type from your restored packages. `class Badge : Control` gets `Width` and the rest of
  `FrameworkElement` that way. A control whose base chain never reaches those packages — an
  unresolvable base class, or no restore yet — is left unvalidated instead (silence, not a false
  positive): the picture is incomplete, and a property missing from an incomplete picture is no
  evidence of a mistake.
- **Format Selection only touches elements your selection contains completely.** The selection is
  rounded out to whole lines and every element that fits inside it is reprinted in place; an
  element the selection merely clips — its start tag but not its end tag, or just an attribute —
  is left alone. So a partial selection can legitimately come back as "nothing changed". Format
  Document is unaffected.
- **A `files.watcherExclude` that excludes `**/obj/**` suppresses automatic restore detection.**
  The language server watches `**/obj/project.assets.json` to know the moment a `dotnet restore`
  finishes, so it can pick up newly available package metadata without you touching the file. If
  your workspace settings exclude `obj/` from file watching (common in C#-focused setups), that
  signal never arrives — completion and diagnostics will still catch up, just on your next edit
  to a `.xaml` file rather than immediately after the restore.
- **`{x:Bind}` completion is syntax-level best-effort.** Path segments complete against the
  x:DataType (when declared) or the code-behind class found by convention, but this isn't a full
  C# binding-expression evaluator — deeply nested or unusual binding paths may not complete.

## Commands

| Command | Where |
|---|---|
| `Uno: New Page` | Explorer context menu (folder) |
| `Uno: New UserControl` | Explorer context menu (folder) |
| `Uno: New ResourceDictionary` | Explorer context menu (folder) |
| `Avalonia: New Window` | Explorer context menu (folder), in an Avalonia workspace |
| `Avalonia: New UserControl` | Explorer context menu (folder), in an Avalonia workspace |
| `Avalonia: New ResourceDictionary` | Explorer context menu (folder), in an Avalonia workspace |
| `Avalonia: New Styles` | Explorer context menu (folder), in an Avalonia workspace |
| `XAML: Switch Markup ↔ Code-Behind` | Editor title bar, when a `.xaml` or `.axaml` file is active |

## License

[MIT](../../LICENSE) © 2026 Jake (rarisma)
