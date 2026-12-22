using Microsoft.Language.Xml;
using UnoLsp.Metadata;
using UnoLsp.Parsing;

namespace UnoLsp.Features.Completion;

/// <summary>
/// Completion inside markup-extension attribute values (<c>{Binding ...}</c>,
/// <c>{StaticResource ...}</c>, <c>{x:Bind ...}</c>, ...) and inside <c>xmlns</c>/<c>xmlns:</c>
/// values. Split into its own partial-class file to keep the main one readable -
/// this is purely additive to <see cref="CompletionEngine"/>, sharing its <c>_project</c> field
/// and the <c>MembersOf</c>/<c>None</c> helpers declared in the main file.
///
/// Its five behaviors, plus ElementName= completion,
/// are all reached from <see cref="MarkupExtensionCompletions"/>, which classifies the caret
/// position WITHIN the innermost <see cref="MarkupExtensionNode"/> (already narrowed to the
/// innermost nested extension by <see cref="MarkupExtensionNode.InnermostAt"/> in the resolver)
/// into one of: the extension's own name, an existing member's name, or a member's value - and
/// for a value position, which of Mode/ElementName/first-positional/unhandled it is.
/// </summary>
public sealed partial class CompletionEngine
{
    // Right after '{' offers this literal, static list - not whatever prefix THIS
    // document happens to bind "x" to. Aliasing x to something else is vanishingly rare in real
    // XAML, and resolving it properly would mean threading the document's own xmlns table all
    // the way through the parser's plain-string MarkupExtensionNode, for a case nobody hits.
    private static readonly string[] ExtensionNames =
    {
        "Binding", "x:Bind", "StaticResource", "ThemeResource", "TemplateBinding", "x:Null", "CustomResource",
    };

    private static readonly string[] BindingMemberNames =
    {
        "Path", "Mode", "Converter", "ConverterParameter", "ElementName", "Source", "FallbackValue", "TargetNullValue",
    };

    private static readonly string[] XBindMemberNames =
    {
        "Mode", "Converter", "ConverterParameter", "FallbackValue", "TargetNullValue", "BindBack",
    };

    private static readonly string[] BindingModeValues = { "OneTime", "OneWay", "TwoWay" };

    // ---- Avalonia ------------------------------------------------------------------------------
    // The extensions Avalonia's XAML compiler understands out of the box. "x:Static"/"x:Type" are
    // genuinely common there ({x:Static local:App.Settings}); ThemeResource/x:Bind do not exist.
    private static readonly string[] AvaloniaExtensionNames =
    {
        "Binding", "CompiledBinding", "ReflectionBinding", "StaticResource", "DynamicResource",
        "TemplateBinding", "RelativeSource", "x:Static", "x:Type", "x:Null", "x:True", "x:False",
        "OnPlatform", "OnFormFactor",
    };

    private static readonly string[] AvaloniaBindingMemberNames =
    {
        "Path", "Mode", "Converter", "ConverterParameter", "ConverterCulture", "ElementName", "RelativeSource",
        "Source", "StringFormat", "FallbackValue", "TargetNullValue", "Priority", "UpdateSourceTrigger", "Delay",
    };

    private static readonly string[] AvaloniaCompiledBindingMemberNames =
        AvaloniaBindingMemberNames.Append("DataType").ToArray();

    private static readonly string[] AvaloniaTemplateBindingMemberNames = { "Property", "Converter", "ConverterParameter", "Mode" };

    private static readonly string[] AvaloniaRelativeSourceMemberNames = { "Mode", "AncestorType", "AncestorLevel", "Tree" };

    private static readonly string[] AvaloniaOnPlatformMemberNames = { "Default", "Windows", "macOS", "Linux", "Android", "iOS", "Browser" };

    private static readonly string[] AvaloniaOnFormFactorMemberNames = { "Default", "Desktop", "Mobile", "TV" };

    private static readonly string[] AvaloniaBindingModeValues = { "Default", "OneWay", "TwoWay", "OneTime", "OneWayToSource" };

    private static readonly string[] AvaloniaRelativeSourceModeValues = { "DataContext", "TemplatedParent", "Self", "FindAncestor" };

    private const string XBindExtensionName = "x:Bind";
    private const string BindingExtensionName = "Binding";

    /// <summary>
    /// Classifies the caret position within one markup-extension node and dispatches to the
    /// matching sub-context. Every branch that can't resolve returns <c>None</c> rather than a
    /// guess, per the engine's "silence over noise" rule; <see cref="GetCompletions"/>'s
    /// try/catch is still the final backstop.
    /// </summary>
    private IReadOnlyList<CompletionItemModel> MarkupExtensionCompletions(XamlDocument doc, MarkupExtensionNode node, int caret)
    {
        // Caret in the extension's own name (or right after '{' with nothing typed yet:
        // IsMarkupExtension("{") is true and yields a node with Name == "").
        var dialect = XamlDialects.Of(doc);

        if (node.NameSpan.Contains(caret))
        {
            return ExtensionNameCandidates(dialect);
        }

        // Find the member (if any) whose name or value span the caret sits in.
        MarkupMember? member = null;
        int memberIndex = -1;
        bool inMemberName = false;

        for (int i = 0; i < node.Members.Count; i++)
        {
            var candidate = node.Members[i];

            if (candidate.Name is not null && candidate.NameSpan is { } nameSpan && nameSpan.Contains(caret))
            {
                member = candidate;
                memberIndex = i;
                inMemberName = true;
                break;
            }

            if (candidate.ValueSpan.Contains(caret))
            {
                member = candidate;
                memberIndex = i;
                break;
            }
        }

        // A "fresh slot": the caret sits where the NEXT member would start, whether that's
        // right after the extension's name (nothing typed yet) or after a trailing ", " past
        // members already parsed (e.g. "{x:Bind Featured.Label, |" - the comma is consumed by
        // the parser, but no member exists yet for the empty text after it).
        bool freshSlot = member is null;
        bool isFirstPositionalValue = member is not null && memberIndex == 0 && member.Name is null;

        // "First positional" specifically means nothing else precedes it - a fresh slot only
        // counts when it's also the very first thing in the extension.
        bool atFirstPositionalSlot = (freshSlot && node.Members.Count == 0) || isFirstPositionalValue;

        // {StaticResource |} / {ThemeResource |} first positional -> workspace resource keys.
        if (atFirstPositionalSlot && MarkupExtensionNames.IsResourceLookup(node.Name))
        {
            return ResourceKeyCandidates();
        }

        // {x:Bind |} first positional -> the x:Class type's members, walked by '.' segment.
        if (atFirstPositionalSlot && node.Name == XBindExtensionName)
        {
            return BindPathCandidates(doc, member, caret);
        }

        if (dialect == XamlDialect.Avalonia)
        {
            if (AvaloniaMarkupCompletions(doc, node, member, inMemberName, atFirstPositionalSlot, caret) is { } avalonia)
            {
                return avalonia;
            }
        }

        // Caret is inside an already-typed member's NAME text (e.g. "{Binding Mo|de=...}"):
        // still offer the full member-name list for a known extension.
        if (inMemberName)
        {
            return MemberNameCandidates(node.Name);
        }

        // A named member with a value-completion rule of its own.
        if (member is { Name: "Mode" })
        {
            return ModeValueCandidates();
        }

        if (node.Name == BindingExtensionName && member is { Name: "ElementName" })
        {
            return ElementNameValueCandidates(doc);
        }

        // A positional member outside any extension's special first-slot handling: the parser
        // can't tell "a partial member name with no '=' yet" apart from "a bare positional
        // value" from the text alone, so both read as "offer the member-name list".
        if (member is { Name: null })
        {
            return MemberNameCandidates(node.Name);
        }

        // Any other fresh slot - first or later - that wasn't already claimed above by
        // StaticResource/ThemeResource/x:Bind's first-positional handling.
        if (freshSlot)
        {
            return MemberNameCandidates(node.Name);
        }

        // A named member this v1 has no value-completion rule for (Converter,
        // ConverterParameter, FallbackValue, TargetNullValue, BindBack, Path, Source, ...) - or
        // an unrecognized extension name entirely. Silence over noise.
        return None;
    }

    private static IReadOnlyList<CompletionItemModel> ExtensionNameCandidates(XamlDialect dialect) =>
        (dialect == XamlDialect.Avalonia ? AvaloniaExtensionNames : ExtensionNames)
            .Select(name => new CompletionItemModel(name, CompletionItemModelKind.MarkupExtension, name))
            .ToList();

    private static IReadOnlyList<CompletionItemModel> Names(IEnumerable<string> names, CompletionItemModelKind kind) =>
        names.Select(name => new CompletionItemModel(name, kind, name)).ToList();

    /// <summary>
    /// Avalonia's markup-extension internals, or null to fall through to the shared handling
    /// (resource keys, which the caller already answered, and plain silence). Binding paths resolve
    /// against the nearest <c>x:DataType</c> - Avalonia's compiled-binding scope - rather than
    /// x:Bind's x:Class.
    /// </summary>
    private IReadOnlyList<CompletionItemModel>? AvaloniaMarkupCompletions(
        XamlDocument doc, MarkupExtensionNode node, MarkupMember? member, bool inMemberName, bool atFirstPositionalSlot, int caret)
    {
        string[]? memberNames = node.Name switch
        {
            "Binding" or "ReflectionBinding" => AvaloniaBindingMemberNames,
            "CompiledBinding" => AvaloniaCompiledBindingMemberNames,
            "TemplateBinding" => AvaloniaTemplateBindingMemberNames,
            "RelativeSource" => AvaloniaRelativeSourceMemberNames,
            "OnPlatform" => AvaloniaOnPlatformMemberNames,
            "OnFormFactor" => AvaloniaOnFormFactorMemberNames,
            _ => null,
        };

        bool isBinding = MarkupExtensionNames.IsAvaloniaBinding(node.Name);

        if (isBinding && !inMemberName && (atFirstPositionalSlot || member is { Name: "Path" }))
        {
            var paths = DataTypePathCandidates(doc, member, caret);
            if (atFirstPositionalSlot && member is null && memberNames is not null)
            {
                // Nothing typed yet: either a path or a member name may come next.
                return paths.Concat(Names(memberNames, CompletionItemModelKind.Property)).ToList();
            }

            return paths;
        }

        if (inMemberName || (member is { Name: null }) || (member is null && memberNames is not null))
        {
            return memberNames is null ? None : Names(memberNames, CompletionItemModelKind.Property);
        }

        if (member is { Name: "Mode" })
        {
            return node.Name == "RelativeSource"
                ? Names(AvaloniaRelativeSourceModeValues, CompletionItemModelKind.EnumValue)
                : Names(AvaloniaBindingModeValues, CompletionItemModelKind.EnumValue);
        }

        if (isBinding && member is { Name: "ElementName" })
        {
            return ElementNameValueCandidates(doc);
        }

        return memberNames is null ? null : None;
    }

    /// <summary>
    /// Avalonia binding-path candidates: the members of the type named by the nearest
    /// <c>x:DataType</c> at or above the caret's element (<c>x:DataType="vm:MainViewModel"</c>,
    /// resolved through the document's own prefix), walked by '.' segment exactly like x:Bind
    /// paths. Silence when no x:DataType is in scope or it names nothing the project knows.
    /// </summary>
    private IReadOnlyList<CompletionItemModel> DataTypePathCandidates(XamlDocument doc, MarkupMember? member, int caret)
    {
        var element = doc.FindElementAt(caret);
        if (element is null || ResolveDataType(doc, element) is not { } rootFullName)
        {
            return None;
        }

        var (source, assembly) = ResolveBindType(rootFullName);
        if (source is null && assembly is null)
        {
            return None;
        }

        return PathCandidatesFrom(doc, source, assembly, member, caret);
    }

    /// <summary>The full CLR name of the nearest <c>x:DataType</c> in scope, or null. Only the plain
    /// <c>prefix:Type</c> form is understood (a <c>{x:Type ...}</c> value is left alone).</summary>
    private static string? ResolveDataType(XamlDocument doc, IXmlElementSyntax element)
    {
        for (IXmlElementSyntax? current = element; current is not null; current = current.Parent)
        {
            var namespaces = doc.GetNamespaces(current);
            foreach (var attribute in current.Attributes)
            {
                if (XamlDirectives.DirectiveLocalName(namespaces, attribute) != "DataType")
                {
                    continue;
                }

                string value = (attribute.Value ?? string.Empty).Trim();
                if (value.Length == 0 || value.StartsWith('{'))
                {
                    return null;
                }

                int colon = value.IndexOf(':');
                string prefix = colon >= 0 ? value[..colon] : string.Empty;
                string name = colon >= 0 ? value[(colon + 1)..] : value;
                if (namespaces.UriFor(prefix) is not { } uri)
                {
                    return null;
                }

                var clrNamespaces = UnoNamespaces.ClrNamespacesFrom(uri);
                return clrNamespaces.Count > 0 ? clrNamespaces[0] + "." + name : null;
            }
        }

        return null;
    }

    private static IReadOnlyList<CompletionItemModel> MemberNameCandidates(string extensionName) => extensionName switch
    {
        BindingExtensionName => BindingMemberNames
            .Select(name => new CompletionItemModel(name, CompletionItemModelKind.Property, name))
            .ToList(),
        XBindExtensionName => XBindMemberNames
            .Select(name => new CompletionItemModel(name, CompletionItemModelKind.Property, name))
            .ToList(),
        _ => None,
    };

    private static IReadOnlyList<CompletionItemModel> ModeValueCandidates() =>
        BindingModeValues
            .Select(value => new CompletionItemModel(value, CompletionItemModelKind.EnumValue, value))
            .ToList();

    // "ElementName — filename" (basename only), from every resource the workspace knows
    // about, regardless of which .xaml file declared it. Widened from _project.Xaml
    // (own project only) to _project.VisibleXaml (own project, then the ProjectReference closure)
    // so a referenced library's x:Key (e.g. LibBrush from a Themes/Generic.xaml merged upstream)
    // completes from the referencing project's XAML too.
    private IReadOnlyList<CompletionItemModel> ResourceKeyCandidates()
    {
        var items = new List<CompletionItemModel>();

        foreach (var resource in _project!.VisibleXaml.SelectMany(x => x.Resources))
        {
            string detail = resource.ElementName + " — " + Path.GetFileName(resource.FilePath);
            items.Add(new CompletionItemModel(resource.Key, CompletionItemModelKind.ResourceKey, resource.Key, detail));
        }

        return items;
    }

    // ElementName= inside {Binding completes x:Name values from THIS document -
    // cheap (one Descendants() walk) and clearly useful, so it's offered alongside
    // the five behaviors above.
    private static IReadOnlyList<CompletionItemModel> ElementNameValueCandidates(XamlDocument doc)
    {
        var items = new List<CompletionItemModel>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        bool avalonia = XamlDialects.Of(doc) == XamlDialect.Avalonia;

        foreach (var element in doc.Descendants())
        {
            var namespaces = doc.GetNamespaces(element);

            foreach (var attribute in element.Attributes)
            {
                // XamlDirectives' shared rule: the prefix must resolve to the XAML namespace,
                // except in a document that declares no xmlns at all, where the literal "x" counts.
                // Avalonia also names elements with the plain Name property (StyledElement.Name).
                bool isName = XamlDirectives.DirectiveLocalName(namespaces, attribute) == "Name" ||
                              (avalonia && attribute.NameNode is { Prefix: null or "", LocalName: "Name" });
                if (!isName)
                {
                    continue;
                }

                string value = attribute.Value ?? string.Empty;
                if (value.Length > 0 && seen.Add(value))
                {
                    items.Add(new CompletionItemModel(value, CompletionItemModelKind.ElementReference, value));
                }
            }
        }

        return items;
    }

    /// <summary>
    /// Contract item 4: {x:Bind first segment -> the x:Class type's own members; after each '.',
    /// resolve the previous segment's member TypeText and complete ITS members; unresolvable at
    /// any hop -> empty. <paramref name="member"/> is the (possibly null, when nothing has been
    /// typed yet) positional member whose text is the path typed so far.
    /// </summary>
    private IReadOnlyList<CompletionItemModel> BindPathCandidates(XamlDocument doc, MarkupMember? member, int caret)
    {
        string? xClassFullName = XamlDirectives.RootClassName(doc);
        if (xClassFullName is null)
        {
            return None;
        }

        // Widened from _project.Sources (own project only) to a first-match search
        // over _project.VisibleSources - the x:Class root type itself is always in the own
        // project in practice, but a partial class split across a ProjectReference is not
        // impossible, and the search costs nothing extra when it isn't.
        var rootType = FindVisibleSourceType(_project!, xClassFullName);
        if (rootType is null)
        {
            return None;
        }

        return PathCandidatesFrom(doc, rootType, null, member, caret);
    }

    /// <summary>The '.'-segment path walk shared by x:Bind (rooted at x:Class) and Avalonia bindings
    /// (rooted at x:DataType): candidates for the segment being typed, from the type reached by the
    /// segments already typed.</summary>
    private IReadOnlyList<CompletionItemModel> PathCandidatesFrom(
        XamlDocument doc, SourceTypeInfo? rootSource, XamlTypeInfo? rootAssembly, MarkupMember? member, int caret)
    {
        string pathSoFar = string.Empty;
        if (member is not null)
        {
            string text = doc.Text ?? string.Empty;
            int start = Math.Clamp(member.ValueSpan.Start, 0, text.Length);
            int end = Math.Clamp(caret, start, text.Length);
            pathSoFar = text[start..end];
        }

        // The last segment is the one currently being typed (irrelevant here - the client
        // filters); everything before it is the chain of already-typed segments to walk.
        string[] segments = pathSoFar.Split('.');
        string[] chainSegments = segments.Length > 1 ? segments[..^1] : Array.Empty<string>();

        SourceTypeInfo? currentSource = rootSource;
        XamlTypeInfo? currentAssembly = rootAssembly;

        foreach (var segment in chainSegments)
        {
            string? typeText = FindBindMemberTypeText(currentSource, currentAssembly, segment);
            if (typeText is null)
            {
                return None;
            }

            // A member's syntactic type text is usually unqualified, and most often names a type
            // declared alongside the one being walked - so its namespace is tried as a scope too.
            string? scope = currentSource is not null ? NamespaceOf(currentSource.FullName) : null;
            (currentSource, currentAssembly) = ResolveBindType(typeText, scope);
            if (currentSource is null && currentAssembly is null)
            {
                return None;
            }
        }

        // The same word-range problem the prefixed-element candidates hit (see
        // CompletionItemModel's note on FilterText): language-configuration.json's wordPattern
        // includes '.', so at "{x:Bind Featured.|" VS Code's current word is "Featured.", not "".
        // A candidate labelled and inserted as the bare "Label" is filtered straight out (the word
        // doesn't prefix-match it) and, had it survived, would REPLACE that whole word - clobbering
        // the path already typed down to "Label". So from the second segment on, filter and insert
        // text carry the full path so far; the label stays bare, because the leading segments are
        // already on screen. A first-segment candidate has no path in front of it and stays bare
        // in all three fields.
        string pathPrefix = chainSegments.Length > 0
            ? string.Join(".", chainSegments) + "."
            : string.Empty;

        return BindMembersOf(currentSource, currentAssembly)
            .Select(m => new CompletionItemModel(
                m.Name,
                CompletionItemModelKind.BindPath,
                pathPrefix + m.Name,
                m.TypeText,
                null,
                pathPrefix.Length > 0 ? pathPrefix + m.Name : null))
            .ToList();
    }

    private string? FindBindMemberTypeText(SourceTypeInfo? source, XamlTypeInfo? assembly, string name)
    {
        if (source is not null)
        {
            return source.Members.FirstOrDefault(m => m.Name == name)?.TypeText;
        }

        if (assembly is not null)
        {
            return MembersOf(assembly).FirstOrDefault(m => m.Name == name && !m.IsEvent)?.TypeFullName;
        }

        return null;
    }

    /// <summary>
    /// One hop of the three-step lookup: a first-match search across
    /// <see cref="ProjectContext.VisibleSources"/> as-is (own project first),
    /// then <see cref="ProjectContext.RootNamespace"/>-prefixed (own project's own RootNamespace
    /// first, then each referenced project's own RootNamespace against ITS OWN sources - a
    /// referenced project's RootNamespace-prefixed hop is only meaningful against its own
    /// declarations), then
    /// <c>Assemblies.GetType</c> (own project only - Assemblies is deliberately
    /// per-project).
    /// A trailing '?' is stripped first - a source member's TypeText is the verbatim C# syntax
    /// text, and for a nullable reference type property (e.g. "Mini.App.Controls.Badge?" on
    /// MainPage.Featured in the miniproject fixture) that annotation is no part of either
    /// index's key. Without stripping it, a path like "Featured -> Badge.Label"
    /// could never resolve. A bare C# keyword/primitive ("string", "int") matches none of the
    /// three lookups and correctly falls through to unresolved.
    /// </summary>
    private (SourceTypeInfo? Source, XamlTypeInfo? Assembly) ResolveBindType(string typeText, string? scopeNamespace = null)
    {
        string trimmed = typeText.TrimEnd('?');

        if (FindVisibleSourceType(_project!, trimmed) is { } direct)
        {
            return (direct, null);
        }

        if (scopeNamespace is { Length: > 0 } &&
            FindVisibleSourceType(_project!, scopeNamespace + "." + trimmed) is { } sibling)
        {
            return (sibling, null);
        }

        if (_project!.Sources.GetType(_project.RootNamespace + "." + trimmed) is { } withOwnRootNamespace)
        {
            return (withOwnRootNamespace, null);
        }

        foreach (var reference in _project.ReferencedProjects)
        {
            if (reference.Sources.GetType(reference.RootNamespace + "." + trimmed) is { } withReferencedRootNamespace)
            {
                return (withReferencedRootNamespace, null);
            }
        }

        if (_project.Assemblies?.GetType(trimmed) is { } assemblyType)
        {
            return (null, assemblyType);
        }

        return (null, null);
    }

    // First visible index (own project, then the ProjectReference closure, own-first order per
    // ProjectContext.VisibleSources) that declares `fullName` wins. Local mirror of
    // ProjectContext's own private FindVisibleSourceType - that one is private to ProjectContext,
    // so completion's call sites (BindPathCandidates' x:Class root-type lookup, and
    // ResolveBindType's step 1) get their own copy rather than a shared internal surface neither
    // call site needs.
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

    // "+ nothing else in v1 - no methods/events": SourceTypeInfo.Members already holds only
    // properties, and the assembly branch explicitly filters events back out.
    private IEnumerable<(string Name, string TypeText)> BindMembersOf(SourceTypeInfo? source, XamlTypeInfo? assembly)
    {
        if (source is not null)
        {
            return source.Members.Select(m => (m.Name, m.TypeText));
        }

        if (assembly is not null)
        {
            return MembersOf(assembly).Where(m => !m.IsEvent).Select(m => (m.Name, m.TypeFullName));
        }

        return Enumerable.Empty<(string, string)>();
    }

    // Contract item 5: xmlns/xmlns: attribute values. Static well-known URIs need no project at
    // all; only the trailing "using:<RootNamespace>" entry does, and is skipped when there is
    // none (GetCompletions' own null-project gate in AttributeValues already keeps this whole
    // branch from running without a project, so _project is never null here in practice - but
    // the null-conditional keeps this method safe to call standalone too).
    private IReadOnlyList<CompletionItemModel> XmlnsValues(XamlDocument doc)
    {
        if (XamlDialects.Of(doc) == XamlDialect.Avalonia)
        {
            var avaloniaItems = new List<CompletionItemModel>
            {
                new(UnoNamespaces.Avalonia, CompletionItemModelKind.Namespace, UnoNamespaces.Avalonia),
                new(UnoNamespaces.Xaml, CompletionItemModelKind.Namespace, UnoNamespaces.Xaml),
                new(DesignerNamespace, CompletionItemModelKind.Namespace, DesignerNamespace),
                new(UnoNamespaces.MarkupCompat, CompletionItemModelKind.Namespace, UnoNamespaces.MarkupCompat),
            };

            if (_project is not null)
            {
                string usingRoot = "using:" + _project.RootNamespace;
                avaloniaItems.Add(new CompletionItemModel(usingRoot, CompletionItemModelKind.Namespace, usingRoot));
            }

            return avaloniaItems;
        }

        var items = new List<CompletionItemModel>
        {
            new(UnoNamespaces.Presentation, CompletionItemModelKind.Namespace, UnoNamespaces.Presentation),
            new(UnoNamespaces.Xaml, CompletionItemModelKind.Namespace, UnoNamespaces.Xaml),
            new(UnoNamespaces.MarkupCompat, CompletionItemModelKind.Namespace, UnoNamespaces.MarkupCompat),
        };

        foreach (var platform in UnoConditionalPlatforms)
        {
            string bare = "http://uno.ui/" + platform;
            items.Add(new CompletionItemModel(bare, CompletionItemModelKind.Namespace, bare));

            // The "#using:" variant: not a real LSP snippet (CompletionItemModel carries no
            // InsertTextFormat), just a second candidate whose inserted text already ends where
            // the user would type the CLR namespace next.
            string withUsing = bare + "#using:";
            items.Add(new CompletionItemModel(withUsing, CompletionItemModelKind.Namespace, withUsing));
        }

        if (_project is not null)
        {
            string usingRoot = "using:" + _project.RootNamespace;
            items.Add(new CompletionItemModel(usingRoot, CompletionItemModelKind.Namespace, usingRoot));
        }

        return items;
    }

    private const string DesignerNamespace = "http://schemas.microsoft.com/expression/blend/2008";

    private static readonly string[] UnoConditionalPlatforms = { "android", "ios", "wasm", "macos", "skia", "netstdref" };
}
