# Changelog

All notable changes to Uno & Avalonia XAML Tools are documented in this file.

## 0.2.0 — Avalonia support

- `.axaml` files open as XAML; Avalonia documents are detected by their root xmlns.
- Metadata: `[XmlnsDefinition]` mappings (Avalonia's default namespace), `[Content]` on properties,
  `AttachedProperty<T>` value types, members inherited through generic base classes, and markup
  extensions usable without their `Extension` suffix (`<OnPlatform>`).
- Source scan: `AvaloniaProperty.RegisterAttached<TOwner, THost, T>`, properties backed by a
  registered `XProperty` field (Avalonia styled properties and WinUI dependency properties), and
  public events.
- Completion: Avalonia markup extensions, binding members and modes, binding paths from
  `x:DataType`, `x:DataType`/`x:CompileBindings` directives, the Avalonia xmlns URI, and named colors
  for `IBrush`/`Color` properties.
- Diagnostics: no false positives for `Classes.name`, `Owner.Property` re-exposed attached
  properties, non-control classes used as elements (converters, view locators), or the `{}` escape
  inside a member value (`StringFormat={}{0:N2}`). Uno conditional-XAML rules skip Avalonia documents.
- Scaffolding: Avalonia Window, UserControl, ResourceDictionary and Styles; code-behind switching
  for `.axaml`.
- Explorer file nesting on by default: `Foo.xaml.cs` / `Foo.axaml.cs` (and `.xaml.*.cs` partials)
  fold under their markup file, as in Visual Studio. A user-level `explorer.fileNesting.patterns`
  replaces these defaults, so add the two patterns there if you already have your own.
- Uno projects also benefit: dependency-property-backed custom-control properties, source events
  and attached properties with an instance twin (`ScrollViewer.VerticalScrollBarVisibility`) are no
  longer reported as unknown.

## 0.1.0 — initial release

Self-contained XAML language support for Uno Platform projects.

- Syntax highlighting (TextMate grammar) for `.xaml`, including Uno's conditional-XAML prefixes.
- Completion: elements, properties, attached properties, enum values, markup extensions
  (`{Binding}`, `{StaticResource}`, `{x:Bind}`, ...), and resource keys — driven by a merged
  view of NuGet metadata and your project's own source types.
- Diagnostics: malformed markup, duplicate `x:Name`/`x:Key`, unknown elements/properties, invalid
  enum literals, and Uno conditional-XAML prefix mistakes (`UNO0001`–`UNO0204`).
- Hover, Go to Definition, and Find References for resource keys, `x:Name` targets, and
  `{x:Bind}` paths.
- Document symbols / outline view.
- Format Document and Format Selection.
- Scaffolding commands: New Page, New UserControl, New ResourceDictionary, and a XAML ↔
  code-behind switch command.
- Degrades gracefully with no .NET runtime installed and before the first `dotnet restore`.
