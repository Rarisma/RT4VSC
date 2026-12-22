using Microsoft.Language.Xml;
using UnoLsp.Metadata;
using UnoLsp.Parsing;

namespace UnoLsp.Features.Navigation;

/// <summary>One navigable location: an absolute file path plus a document offset into it.</summary>
public sealed record NavTarget(string FilePath, int Offset);

/// <summary>
/// The pure half of <c>textDocument/definition</c> and <c>textDocument/references</c>. Three
/// things in a XAML document have a "definition" to jump to, and one directive value (plus the
/// usages that name it) can be found workspace-wide:
///
/// <list type="bullet">
/// <item>a <c>{StaticResource K}</c>/<c>{ThemeResource K}</c> usage -&gt; the <c>x:Key="K"</c>
///     declaration (<see cref="ResolveAt"/> rule 1);</item>
/// <item>a custom-control element's tag name (prefix or local part) -&gt; its class declaration,
///     when the prefix resolves through a <c>using:</c>/<c>clr-namespace:</c> xmlns to a project
///     source type (rule 2);</item>
/// <item>an <c>{x:Bind path}</c> -&gt; the resolved member declaration on the document's
///     <c>x:Class</c> type, walking dotted segments the same way
///     <c>CompletionEngine.BindPathCandidates</c> does (rule 3);</item>
/// <item><see cref="ReferencesAt"/>: from an <c>x:Key</c>/<c>x:Name</c> declaration OR (for
///     resource keys only - see below) from inside a usage, every reference to it
///     across every .xaml file in the project, declaration included.</item>
/// </list>
///
/// Silence over noise, exactly like completion/hover/diagnostics: anything that cannot be
/// resolved yields null/empty rather than a guess. Never throws.
/// </summary>
public static class DefinitionResolver
{
    private const string XBindExtensionName = "x:Bind";

    // Path identity follows the platform's own filesystem rules, exactly as WorkspaceIndexer
    // decides it (see its own comment): Windows and macOS default to case-insensitive, Linux is
    // case-sensitive, where two spellings genuinely are two different files. Duplicated here
    // rather than shared because WorkspaceIndexer's copy is private to UnoLsp.Metadata and
    // it isn't worth a new cross-assembly surface.
    private static readonly bool PathsAreCaseInsensitive = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS();
    private static readonly StringComparer PathComparer =
        PathsAreCaseInsensitive ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    /// <param name="project">The document's project context. Unlike <c>CompletionEngine</c>/
    /// <c>HoverBuilder</c>, this is non-nullable: callers (the LSP
    /// handlers) already gate on a resolved project before calling in, since there is nothing
    /// useful this resolver can do without one.</param>
    public static NavTarget? ResolveAt(XamlDocument doc, int offset, ProjectContext project)
    {
        try
        {
            if (doc is null || project is null)
            {
                return null;
            }

            int caret = Math.Clamp(offset, 0, (doc.Text ?? string.Empty).Length);

            if (doc.FindElementAt(caret) is not { } element)
            {
                return null;
            }

            // Rule 2: cursor on the element's own tag name (start or end tag - either paired
            // token can be under the caret).
            if (NameNodeAt(element, caret) is { } nameNode)
            {
                return ResolveElementDefinition(doc, element, nameNode, project);
            }

            // Rules 1 and 3: cursor inside one of this element's attribute values.
            foreach (var attribute in element.Attributes)
            {
                if (ResolveInAttributeValue(doc, attribute, caret, project) is { } target)
                {
                    return target;
                }
            }

            return null;
        }
        catch
        {
            // A go-to-definition request is user-initiated but must never surface as an error
            // toast over unanticipated markup - no navigation is always the better failure.
            return null;
        }
    }

    /// <summary>
    /// References on a resource key fire from the <c>x:Key</c> declaration OR
    /// from inside any <c>{StaticResource K}</c>/<c>{ThemeResource K}</c> usage; references on an
    /// element name fire from the <c>x:Name</c> declaration only (usage-triggering does not
    /// extend to names the way it does for keys). Either way, the declaration
    /// itself is always included in the result (LSP's conventional <c>includeDeclaration: true</c>
    /// behavior - the request's own flag is ignored in this v1).
    /// </summary>
    public static IReadOnlyList<NavTarget> ReferencesAt(XamlDocument doc, int offset, ProjectContext project) =>
        ReferencesAt(doc, offset, project, textProvider: null);

    /// <summary>
    /// <see cref="ReferencesAt(XamlDocument,int,ProjectContext)"/>, but reading every scanned
    /// file's text through <paramref name="textProvider"/> instead of straight off disk.
    ///
    /// <para>This keeps a rename from corrupting a file that has unsaved edits.
    /// Every offset this method returns is only meaningful relative to SOME text; a caller that
    /// then measures LSP ranges in a DIFFERENT text (the editor's unsaved buffer) lands the edit
    /// somewhere else entirely. So the resolver takes the text source as a parameter: pass a
    /// provider that returns the editor's current buffer for open documents (and null for
    /// anything else, which falls back to <see cref="File.ReadAllText(string)"/>) and every
    /// offset out of here is measured in exactly the text the caller will measure ranges in.</para>
    ///
    /// <para>The consequence worth spelling out: when a provider is supplied, DECLARATIONS are
    /// not taken from <see cref="ProjectContext.Xaml"/>/<see cref="ProjectContext.VisibleXaml"/>'s
    /// pre-scanned offsets either - those are derived from disk and would be stale in exactly the
    /// same way. Both declarations and usages are re-derived from the provider's text for every
    /// file in the candidate set, in one pass (which also costs nothing extra: that walk already
    /// parsed every one of those files to find usages). The parameterless overload passes null,
    /// i.e. plain disk reads, which is what every read-only caller (go-to-definition,
    /// find-references) wants.</para>
    /// </summary>
    /// <param name="textProvider">Given an absolute file path, that file's current text, or null
    /// to read it from disk. Null itself means "always disk". Never expected to throw; if it
    /// does, this method's own catch-all returns an empty result rather than surfacing it.</param>
    public static IReadOnlyList<NavTarget> ReferencesAt(
        XamlDocument doc, int offset, ProjectContext project, Func<string, string?>? textProvider)
    {
        try
        {
            if (doc is null || project is null)
            {
                return Array.Empty<NavTarget>();
            }

            int caret = Math.Clamp(offset, 0, (doc.Text ?? string.Empty).Length);

            if (doc.FindElementAt(caret) is not { } element)
            {
                return Array.Empty<NavTarget>();
            }

            if (FindDirectiveValueAt(doc, element, caret, "Key") is { } key)
            {
                return ResourceKeyReferences(key, project, textProvider);
            }

            if (FindDirectiveValueAt(doc, element, caret, "Name") is { } name)
            {
                return NameReferences(name, project, textProvider);
            }

            foreach (var attribute in element.Attributes)
            {
                if (FindResourceKeyInMarkupExtension(attribute, caret) is { } usageKey)
                {
                    return ResourceKeyReferences(usageKey, project, textProvider);
                }
            }

            return Array.Empty<NavTarget>();
        }
        catch
        {
            return Array.Empty<NavTarget>();
        }
    }

    // ==== Rule 1: {StaticResource K} / {ThemeResource K} ========================================

    private static NavTarget? ResolveResourceKeyTarget(MarkupExtensionNode node, ProjectContext project)
    {
        string? key = FirstPositionalValue(node);
        if (string.IsNullOrEmpty(key))
        {
            return null;
        }

        // Widened from project.Xaml (own project only) to project.VisibleXaml (own
        // project, then the ProjectReference closure) - a resource key declared in a referenced
        // library is a legitimate F12 target from a {StaticResource}/{ThemeResource} usage in the
        // referencing project's own XAML.
        var resource = project.VisibleXaml.SelectMany(x => x.Resources).FirstOrDefault(r => r.Key == key);
        return resource is null ? null : new NavTarget(resource.FilePath, resource.Offset);
    }

    private static string? FirstPositionalValue(MarkupExtensionNode node) =>
        node.Members.FirstOrDefault(m => m.Name is null)?.StringValue;

    // ==== Rule 2: custom-control element name ====================================================

    /// <summary>
    /// Cursor anywhere on the element name - prefix or local part, both live in the same
    /// combined <see cref="XmlNameSyntax"/> span - resolves the prefix's xmlns to its
    /// <c>using:</c>/<c>clr-namespace:</c>-declared CLR namespace(s) (an Uno-conditional
    /// <c>#using:</c> fragment can name more than one) and looks up <c>ns + "." + localName</c> in
    /// the project's own source index. The bare presentation/default namespace and any URI naming
    /// no explicit CLR namespace never reach here - <see cref="UnoNamespaces.ClrNamespacesFrom"/>
    /// returns nothing for them, so there is nothing to search (a framework-provided control has
    /// no source declaration to jump to anyway).
    /// </summary>
    private static NavTarget? ResolveElementDefinition(
        XamlDocument doc, IXmlElementSyntax element, XmlNameSyntax nameNode, ProjectContext project)
    {
        string prefix = nameNode.Prefix ?? string.Empty;
        string localName = nameNode.LocalName ?? string.Empty;

        // A property element ("Grid.RowDefinitions") names a member of its parent, not a type.
        if (localName.Length == 0 || localName.Contains('.'))
        {
            return null;
        }

        string? uri = doc.GetNamespaces(element).UriFor(prefix);
        if (uri is null)
        {
            return null;
        }

        // Widened from project.Sources (own project only) to a first-match search over
        // project.VisibleSources, so F12 on a referenced library's custom-control element (e.g.
        // lib:Gauge) lands in that library's own declaration.
        foreach (var clrNamespace in UnoNamespaces.ClrNamespacesFrom(uri))
        {
            if (FindVisibleSourceType(project, clrNamespace + "." + localName) is { } type)
            {
                return new NavTarget(type.FilePath, type.Offset);
            }
        }

        return null;
    }

    /// <summary>The name node the caret is actually on: an element's start-tag name, or - for a
    /// paired element - its end-tag name, mirroring <c>HoverBuilder.NameNodeAt</c>.</summary>
    private static XmlNameSyntax? NameNodeAt(IXmlElementSyntax element, int caret)
    {
        if (element.NameNode is { } startName && Contains(startName.Span, caret))
        {
            return startName;
        }

        if (element is XmlElementSyntax paired && paired.EndTag?.NameNode is { } endName && Contains(endName.Span, caret))
        {
            return endName;
        }

        return null;
    }

    // ==== Rule 3: {x:Bind path} ==================================================================

    private static NavTarget? ResolveBindTarget(XamlDocument doc, MarkupExtensionNode node, ProjectContext project)
    {
        string? path = FirstPositionalValue(node);
        if (string.IsNullOrEmpty(path))
        {
            return null;
        }

        string? xClassFullName = XamlDirectives.RootClassName(doc);
        if (xClassFullName is null)
        {
            return null;
        }

        // Widened to a first-match search over VisibleSources, mirroring
        // CompletionEngine.BindPathCandidates' own root-type lookup.
        var rootType = FindVisibleSourceType(project, xClassFullName);
        return rootType is null ? null : ResolveBindPath(project, rootType, path);
    }

    /// <summary>
    /// The first segment always resolves against the <c>x:Class</c> type's own members. A
    /// dotted deeper path walks the chain exactly like
    /// <c>CompletionEngine.BindPathCandidates</c> (source type, then rootNamespace-qualified
    /// source type, then assembly type, at each hop); the FINAL segment's member is the target
    /// when it resolves to a source member (one with a file+offset to jump to) - an assembly
    /// member is compiled, with nowhere to navigate - falling back to the first segment's member
    /// whenever the chain breaks or the final segment lands on an assembly-only member.
    /// </summary>
    private static NavTarget? ResolveBindPath(ProjectContext project, SourceTypeInfo rootType, string path)
    {
        string[] segments = path.Split('.');
        if (segments.Length == 0 || segments[0].Length == 0)
        {
            return null;
        }

        SourceTypeInfo? currentSource = rootType;
        XamlTypeInfo? currentAssembly = null;
        NavTarget? firstTarget = null;

        for (int i = 0; i < segments.Length; i++)
        {
            SourceMemberInfo? sourceMember = null;
            string? typeText = null;

            if (currentSource is not null)
            {
                sourceMember = currentSource.Members.FirstOrDefault(m => m.Name == segments[i]);
                typeText = sourceMember?.TypeText;
            }
            else if (currentAssembly is not null)
            {
                var assemblyMember = AssemblyMembersOf(project, currentAssembly)
                    .FirstOrDefault(m => m.Name == segments[i] && !m.IsEvent);
                typeText = assemblyMember?.TypeFullName;
            }

            if (typeText is null)
            {
                // The first segment itself didn't resolve -> nothing to fall back to. A deeper
                // segment failing falls back to whatever the first segment already resolved to.
                return i == 0 ? null : firstTarget;
            }

            var thisTarget = sourceMember is not null ? new NavTarget(sourceMember.FilePath, sourceMember.Offset) : null;

            if (i == 0)
            {
                // rootType is always a SourceTypeInfo, so segment 0 always goes through the
                // currentSource branch above and thisTarget is never null here.
                firstTarget = thisTarget;
            }

            if (i == segments.Length - 1)
            {
                return thisTarget ?? firstTarget;
            }

            (currentSource, currentAssembly) = ResolveBindType(project, typeText);
            if (currentSource is null && currentAssembly is null)
            {
                return firstTarget;
            }
        }

        return firstTarget;
    }

    /// <summary>Mirrors <c>CompletionEngine.ResolveBindType</c>'s three-step lookup exactly: a
    /// first-match search over <c>VisibleSources</c> (own project first) as-is,
    /// then rootNamespace-prefixed (own project's own RootNamespace first, then each referenced
    /// project's own RootNamespace against ITS OWN sources),
    /// then <c>Assemblies.GetType</c> (own project only), with a trailing '?' stripped
    /// first (a source member's TypeText is the verbatim C# syntax text, and a nullable reference
    /// type's annotation is no part of either index's key).</summary>
    private static (SourceTypeInfo? Source, XamlTypeInfo? Assembly) ResolveBindType(ProjectContext project, string typeText)
    {
        string trimmed = typeText.TrimEnd('?');

        if (FindVisibleSourceType(project, trimmed) is { } direct)
        {
            return (direct, null);
        }

        if (project.Sources.GetType(project.RootNamespace + "." + trimmed) is { } withOwnRootNamespace)
        {
            return (withOwnRootNamespace, null);
        }

        foreach (var reference in project.ReferencedProjects)
        {
            if (reference.Sources.GetType(reference.RootNamespace + "." + trimmed) is { } withReferencedRootNamespace)
            {
                return (withReferencedRootNamespace, null);
            }
        }

        if (project.Assemblies?.GetType(trimmed) is { } assemblyType)
        {
            return (null, assemblyType);
        }

        return (null, null);
    }

    // First visible index (own project, then the ProjectReference closure, own-first order per
    // ProjectContext.VisibleSources) that declares `fullName` wins. Local mirror of
    // ProjectContext's own private FindVisibleSourceType and of CompletionEngine.MarkupExtensions'
    // own copy - that one is private to ProjectContext, so each consumer gets its own copy rather
    // than a shared internal surface.
    private static SourceTypeInfo? FindVisibleSourceType(ProjectContext project, string fullName)
    {
        foreach (var index in project.VisibleSources)
        {
            if (index.GetType(fullName) is { } type)
            {
                return type;
            }
        }

        return null;
    }

    private static IEnumerable<XamlMemberInfo> AssemblyMembersOf(ProjectContext project, XamlTypeInfo type) =>
        project.Assemblies is { } catalog ? catalog.AllMembers(type) : type.Members;

    // ==== Dispatch for an attribute value (rules 1 and 3) =======================================

    private static NavTarget? ResolveInAttributeValue(XamlDocument doc, XmlAttributeSyntax attribute, int caret, ProjectContext project)
    {
        var node = ParseMarkupExtensionAt(attribute, caret);
        if (node is null)
        {
            return null;
        }

        if (MarkupExtensionNames.IsResourceLookup(node.Name))
        {
            return ResolveResourceKeyTarget(node, project);
        }

        if (node.Name == XBindExtensionName)
        {
            return ResolveBindTarget(doc, node, project);
        }

        return null;
    }

    /// <summary>Parses <paramref name="attribute"/>'s value as a markup extension and returns the
    /// innermost node containing <paramref name="caret"/> - null when the value isn't a markup
    /// extension at all, or <paramref name="caret"/> falls outside it.</summary>
    private static MarkupExtensionNode? ParseMarkupExtensionAt(XmlAttributeSyntax attribute, int caret)
    {
        string value = attribute.Value ?? string.Empty;
        if (!MarkupExtensionParser.IsMarkupExtension(value) || attribute.ValueNode is not { } valueNode)
        {
            return null;
        }

        int contentStart = valueNode.StartQuoteToken?.Span.End ?? valueNode.Span.Start;
        return MarkupExtensionParser.Parse(value, contentStart)?.InnermostAt(caret);
    }

    // ==== ReferencesAt: locating the trigger =====================================================

    /// <summary>The value of an <c>x:Key</c>/<c>x:Name</c> (per <paramref name="directiveLocalName"/>)
    /// attribute on <paramref name="element"/> whose VALUE span contains <paramref name="caret"/>,
    /// where "is an x: directive" is <see cref="XamlDirectives"/>' shared rule: the attribute's
    /// prefix must resolve to the XAML namespace, except in a document that declares no xmlns at
    /// all, where the literal prefix "x" is accepted.</summary>
    private static string? FindDirectiveValueAt(XamlDocument doc, IXmlElementSyntax element, int caret, string directiveLocalName)
    {
        var namespaces = doc.GetNamespaces(element);

        foreach (var attribute in element.Attributes)
        {
            if (XamlDirectives.DirectiveLocalName(namespaces, attribute) != directiveLocalName)
            {
                continue;
            }

            if (attribute.ValueNode is { } valueNode && Contains(valueNode.Span, caret))
            {
                return attribute.Value;
            }
        }

        return null;
    }

    /// <summary>References on a resource key also fire from inside a
    /// <c>{StaticResource K}</c>/<c>{ThemeResource K}</c> usage, not only from the declaration.
    /// <see cref="ParseMarkupExtensionAt"/> already narrows to the innermost extension node under
    /// the caret (possibly nested inside another extension), so this only ever fires when the
    /// caret genuinely sits inside such a usage.</summary>
    private static string? FindResourceKeyInMarkupExtension(XmlAttributeSyntax attribute, int caret)
    {
        var node = ParseMarkupExtensionAt(attribute, caret);
        return node is not null && MarkupExtensionNames.IsResourceLookup(node.Name) ? FirstPositionalValue(node) : null;
    }

    // ==== ReferencesAt: workspace-wide scan =====================================================

    /// <summary>
    /// Every <c>x:Key="K"</c> declaration and every <c>{StaticResource K}</c>/
    /// <c>{ThemeResource K}</c> usage, across this project's own .xaml files and those of the
    /// projects it references.
    ///
    /// <para>One pass over one candidate file set produces both halves, and every offset in the
    /// result is derived from the SAME text that pass parsed - see
    /// <see cref="ReferencesAt(XamlDocument,int,ProjectContext,Func{string,string?})"/> for why
    /// that single-text-source property is the whole point. Declarations used to come from
    /// <see cref="ProjectContext.VisibleXaml"/>'s pre-scanned offsets instead; that mixed two
    /// text sources in one result list (an index built from disk at scan time, plus a live
    /// re-parse for usages) and is what let a rename write into the wrong place in a file with
    /// unsaved edits.</para>
    ///
    /// <para><c>includeReferences: true</c> - a resource key's usages are not namescope-local
    /// the way an x:Name is (see <see cref="NameReferences"/> below), so the walk itself must
    /// also cross into referenced projects' own directories for the App-side usage of a
    /// Lib-declared key (and for a Lib's own declaration) to be found.</para>
    /// </summary>
    private static IReadOnlyList<NavTarget> ResourceKeyReferences(
        string key, ProjectContext project, Func<string, string?>? textProvider)
    {
        var results = new List<NavTarget>();

        foreach (var filePath in ProjectXamlFiles(project, includeReferences: true))
        {
            var xamlDoc = TryParse(filePath, textProvider);
            if (xamlDoc is null)
            {
                continue;
            }

            foreach (var element in xamlDoc.Descendants())
            {
                var namespaces = xamlDoc.GetNamespaces(element);

                foreach (var attribute in element.Attributes)
                {
                    if (XamlDirectives.DirectiveLocalName(namespaces, attribute) == "Key")
                    {
                        if (attribute.Value == key)
                        {
                            results.Add(new NavTarget(filePath, ValueContentOffset(attribute)));
                        }

                        continue;
                    }

                    var node = ParseMarkupExtensionRoot(attribute);
                    if (node is not null)
                    {
                        CollectResourceKeyUsages(node, key, filePath, results);
                    }
                }
            }
        }

        return results;
    }

    private static void CollectResourceKeyUsages(MarkupExtensionNode node, string key, string filePath, List<NavTarget> results)
    {
        if (MarkupExtensionNames.IsResourceLookup(node.Name) && FirstPositionalValue(node) == key)
        {
            var positional = node.Members.First(m => m.Name is null);
            results.Add(new NavTarget(filePath, positional.ValueSpan.Start));
        }

        foreach (var member in node.Members)
        {
            if (member.NestedValue is { } nested)
            {
                CollectResourceKeyUsages(nested, key, filePath, results);
            }
        }
    }

    /// <summary><c>ElementName=K</c> members inside a <c>Binding</c>/<c>x:Bind</c> extension,
    /// plus a <c>Storyboard.TargetName="K"</c> attribute value, workspace-wide.
    ///
    /// Matching ANY bare <c>Target="K"</c> attribute would
    /// false-positive on arbitrary properties literally named "Target" that
    /// have nothing to do with an x:Name reference (e.g. a hypothetical <c>Target</c> property on
    /// some unrelated control), so this matches only the one idiomatic
    /// WinUI/Uno spelling that actually names an element by x:Name this way: the attached property
    /// <c>Storyboard.TargetName</c>. The full (undotted-by-the-parser) local name is compared
    /// literally - "Storyboard.TargetName" carries no ':' prefix, so
    /// <see cref="Microsoft.Language.Xml.XmlNameSyntax.LocalName"/> already reports it whole (the
    /// same convention <c>CompletionEngine.ResolveAttributeMember</c> relies on for "Grid.Row").</summary>
    private static IReadOnlyList<NavTarget> NameReferences(
        string name, ProjectContext project, Func<string, string?>? textProvider)
    {
        var results = new List<NavTarget>();

        // includeReferences: false, deliberately:
        // x:Name is namescope-local to its own document/project, so a library's
        // x:Name is not addressable from the App's XAML and crossing into the reference closure
        // would produce false find-references hits on an unrelated same-named element declared in
        // a referenced project. Own project only.
        //
        // Declarations and usages both come out of this one walk (see ResourceKeyReferences'
        // doc comment for why the pre-scanned XamlIndex offsets are no longer used here).
        foreach (var filePath in ProjectXamlFiles(project, includeReferences: false))
        {
            var xamlDoc = TryParse(filePath, textProvider);
            if (xamlDoc is null)
            {
                continue;
            }

            foreach (var element in xamlDoc.Descendants())
            {
                var namespaces = xamlDoc.GetNamespaces(element);

                foreach (var attribute in element.Attributes)
                {
                    if (XamlDirectives.DirectiveLocalName(namespaces, attribute) == "Name")
                    {
                        if (attribute.Value == name)
                        {
                            results.Add(new NavTarget(filePath, ValueContentOffset(attribute)));
                        }

                        continue;
                    }

                    string localName = attribute.NameNode?.LocalName ?? string.Empty;

                    if (localName == "Storyboard.TargetName" && attribute.Value == name)
                    {
                        results.Add(new NavTarget(filePath, ValueContentOffset(attribute)));
                        continue;
                    }

                    var node = ParseMarkupExtensionRoot(attribute);
                    if (node is not null)
                    {
                        CollectElementNameUsages(node, name, filePath, results);
                    }
                }
            }
        }

        return results;
    }

    private static void CollectElementNameUsages(MarkupExtensionNode node, string name, string filePath, List<NavTarget> results)
    {
        foreach (var member in node.Members)
        {
            if (member.Name == "ElementName" && member.StringValue == name)
            {
                results.Add(new NavTarget(filePath, member.ValueSpan.Start));
            }

            if (member.NestedValue is { } nested)
            {
                CollectElementNameUsages(nested, name, filePath, results);
            }
        }
    }

    // ==== Shared helpers ==========================================================================

    private static MarkupExtensionNode? ParseMarkupExtensionRoot(XmlAttributeSyntax attribute)
    {
        string value = attribute.Value ?? string.Empty;
        if (!MarkupExtensionParser.IsMarkupExtension(value) || attribute.ValueNode is not { } valueNode)
        {
            return null;
        }

        int contentStart = valueNode.StartQuoteToken?.Span.End ?? valueNode.Span.Start;
        return MarkupExtensionParser.Parse(value, contentStart);
    }

    private static int ValueContentOffset(XmlAttributeSyntax attribute)
    {
        var valueNode = attribute.ValueNode;
        if (valueNode is null)
        {
            return attribute.NameNode?.Span.Start ?? 0;
        }

        return valueNode.StartQuoteToken?.Span.End ?? valueNode.Span.Start;
    }

    /// <summary><paramref name="filePath"/>'s current text - <paramref name="textProvider"/>'s
    /// answer when it has one (the editor's unsaved buffer), else the file on disk - parsed, or
    /// null when neither is readable.</summary>
    private static XamlDocument? TryParse(string filePath, Func<string, string?>? textProvider)
    {
        try
        {
            return XamlDocument.Parse(textProvider?.Invoke(filePath) ?? File.ReadAllText(filePath));
        }
        catch
        {
            // Missing/unreadable file - contribute nothing for it, same convention as
            // SourceIndex/XamlIndex's own per-file scan.
            return null;
        }
    }

    /// <summary>
    /// The .xaml files a reference scan may look at: this project's own, and - when
    /// <paramref name="includeReferences"/> is true - those of every project in its
    /// <see cref="ProjectContext.ReferencedProjects"/> closure, own project's first (that is
    /// exactly <see cref="ProjectContext.VisibleXaml"/>'s own-first order), deduplicated by
    /// normalized full path.
    ///
    /// <para><paramref name="includeReferences"/> is true for the resource-key call site (a key
    /// declared in a library is legitimately used from - and renameable from - the referencing
    /// project) and false for the x:Name one (an x:Name is namescope-local to its own project;
    /// see <see cref="NameReferences"/>).</para>
    ///
    /// <para>This is the INDEXER's file set (<see cref="XamlIndex.Files"/>),
    /// not a directory walk. The walk it replaces did not stop at a nested .csproj boundary the
    /// way <c>WorkspaceIndexer.EnumerateProjectFiles</c> does, so "this project's files" quietly
    /// included files belonging to a project nested inside it. That was survivable while this only
    /// fed read-only find-references; once rename came to derive its DECLARATIONS from the same
    /// walk and write edits at them, it became a correctness bug with two proven shapes: an
    /// x:Name rename in App/MainPage.xaml rewriting a same-named x:Name in a nested referenced
    /// project's file, and an x:Key rename rewriting a same-named key in a nested UNREFERENCED
    /// project - both violating the scopes the README states. One owner for "which files are this
    /// project's" - the indexer - removes the whole class of disagreement.</para>
    ///
    /// <para>Known limitation, deliberately kept simple: a .xaml file the workspace scan has never
    /// seen (created moments ago, or open in the editor and never yet on disk) is not in the index
    /// and so is not scanned. It becomes visible as soon as the file is indexed - the watcher's
    /// <c>**/*.xaml</c> glob rescans on create/change, and a new .csproj triggers a full re-index.</para>
    /// </summary>
    private static IEnumerable<string> ProjectXamlFiles(ProjectContext project, bool includeReferences)
    {
        var indexes = includeReferences
            ? (IEnumerable<XamlIndex>)project.VisibleXaml
            : new[] { project.Xaml };

        var files = new List<string>();
        var seen = new HashSet<string>(PathComparer);

        foreach (var index in indexes)
        {
            foreach (var file in index.Files)
            {
                // Two projects in one closure can legitimately name the same file (a linked/shared
                // .xaml compiled into both), and the closure itself can list a project twice by
                // different spellings - one edit per occurrence is the invariant that matters.
                if (seen.Add(NormalizeFile(file)))
                {
                    files.Add(file);
                }
            }
        }

        return files;
    }

    private static string NormalizeFile(string path)
    {
        try
        {
            return Path.GetFullPath(path);
        }
        catch
        {
            return path;
        }
    }

    private static bool Contains(TextSpan span, int offset) => offset >= span.Start && offset <= span.End;
}
