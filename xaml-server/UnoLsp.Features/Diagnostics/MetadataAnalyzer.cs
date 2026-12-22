using Microsoft.Language.Xml;
using UnoLsp.Metadata;
using UnoLsp.Parsing;

namespace UnoLsp.Features.Diagnostics;

/// <summary>
/// Diagnostics that need the project's resolved type metadata: unknown elements and properties,
/// invalid enum literals, and duplicate <c>x:Name</c>/<c>x:Key</c> declarations.
///
/// <list type="bullet">
/// <item><c>UNO0101</c> (Warning) unknown element, on the element-name token.</item>
/// <item><c>UNO0102</c> (Warning) unknown property or attached property, on the attribute name.</item>
/// <item><c>UNO0103</c> (Error) a literal that is not a member of the property's enum type, on the
/// attribute value.</item>
/// <item><c>UNO0104</c> (Error) duplicate <c>x:Name</c> within one NAMESCOPE and one conditional
/// platform, on the SECOND occurrence's value.</item>
/// <item><c>UNO0105</c> (Error) duplicate <c>x:Key</c> among the direct children of one element
/// (one dictionary), on the second occurrence's value.</item>
/// </list>
///
/// <b>Silence over noise</b> is the governing rule, exactly as in <c>CompletionEngine</c>: a
/// missing diagnostic is a nuisance, a wrong one trains the user to ignore the squiggles. Every
/// gate below exists to keep a false positive from ever reaching the editor:
///
/// <list type="number">
/// <item>The metadata-driven codes (UNO0101-UNO0103) are reported only when
/// <see cref="ProjectContext.MetadataLoaded"/> - before a restore has produced assemblies there is
/// no ground truth to judge against. UNO0104/UNO0105 are not among them: a duplicate
/// <c>x:Name</c>/<c>x:Key</c> is a pure-syntax question answered entirely from the document's own
/// text, so it is judged with no project at all. With no catalog the walk runs
/// in DIRECTIVES-ONLY mode - see <c>Walk.DirectivesOnly</c>.</item>
/// <item>An element whose xmlns prefix is undeclared, whose URI is not one this analyzer is
/// entitled to judge (see <c>Walk.IsJudgeableNamespace</c> - designer and third-party
/// <c>http://</c> vocabularies are not), or whose URI resolves to no types at all (a not-yet-
/// restored namespace), skips THE WHOLE SUBTREE beneath it - a custom control's content is full
/// of properties this analyzer cannot see.</item>
/// <item>A source-only type (a custom control from this project's own .cs, resolved
/// syntactically by <see cref="SourceIndex"/>) IS validated, against
/// <see cref="ProjectContext.EffectiveMembersOf"/> - its own declared members plus everything its
/// base chain inherits once that chain (walked through further source types) reaches a type the
/// catalog knows. When that chain cannot reach the catalog at all (an unresolvable base name, or
/// no restore yet) <c>EffectiveMembersOf</c> returns null and this analyzer stays silent, exactly
/// as before - the picture is incomplete, and a miss there is not evidence of a mistake.</item>
/// <item><c>x:*</c>, <c>xmlns*</c> and <c>mc:*</c> attributes are never reported: they are
/// directives, not members of anything. A conditional-platform-prefixed attribute
/// (<c>android:Visibility</c>, <c>win:Grid.Row</c>) IS a member reference and is judged - but only
/// when its prefix's URI names the WinUI default set (the presentation URI, or a bare
/// <c>http://uno.ui/&lt;platform&gt;</c>); see <c>Walk.ConditionalPrefixReading</c>.</item>
/// <item>Property elements (<c>&lt;Grid.RowDefinitions&gt;</c>) are skipped entirely in v1 - the
/// element name there is a member reference whose owner is the parent, a resolution path this
/// analyzer deliberately does not attempt yet. Their children are still walked.</item>
/// </list>
///
/// Pure and static, and never throws: an unanticipated tree shape returns whatever was found
/// before it, never an exception.
/// </summary>
public static class MetadataAnalyzer
{
    private const string XmlnsPrefix = "xmlns";

    public static IReadOnlyList<XamlDiagnostic> Analyze(XamlDocument doc, ProjectContext? project)
    {
        var diagnostics = new List<XamlDiagnostic>();

        if (doc is null)
        {
            return diagnostics;
        }

        // Single capture, per ProjectContext's documented concurrency contract: a background
        // re-index can swap Assemblies out at any moment, so the whole pass runs against one
        // snapshot rather than re-reading the property (and possibly seeing null) mid-walk.
        // A null catalog (== !MetadataLoaded) no longer ends the pass: it selects directives-only
        // mode, which still answers the two pure-syntax codes. See Walk.DirectivesOnly.
        var catalog = project?.Assemblies;

        if (doc.RootElement is not { } root)
        {
            return diagnostics;
        }

        try
        {
            new Walk(doc, project, catalog, diagnostics).Visit(
                root,
                new HashSet<string>(StringComparer.Ordinal),
                new HashSet<string>(StringComparer.Ordinal));
        }
        catch
        {
            // Same posture as every other analyzer: publish what was found, never throw.
        }

        return diagnostics;
    }

    /// <summary>
    /// One analysis pass. A recursive walk rather than <c>XamlDocument.Descendants()</c>'s flat
    /// sequence, for three reasons the flat form cannot express: skipping a whole SUBTREE under an
    /// unresolvable namespace, scoping <c>x:Key</c> uniqueness to one element's direct children,
    /// and scoping <c>x:Name</c> uniqueness to a NAMESCOPE. All three scopes are threaded down the
    /// recursion as parameters rather than held as pass-wide state.
    /// </summary>
    private sealed class Walk
    {
        private readonly XamlDocument _doc;
        private readonly ProjectContext? _project;
        private readonly MetadataCatalog? _catalog;
        private readonly List<XamlDiagnostic> _diagnostics;

        /// <summary>
        /// No project, or a project whose restore hasn't landed: every catalog-backed check is
        /// unanswerable, but UNO0104/UNO0105 are not catalog-backed at all. In this mode the walk
        /// covers the same tree with the same namescope and platform-bucket scoping and runs
        /// <see cref="CheckDirectives"/> only.
        /// </summary>
        private bool DirectivesOnly => _project is null || _catalog is null;

        // Every member below that dereferences _project or _catalog does so with a null-forgiving
        // '!': all of them are reachable only from Visit's non-DirectivesOnly branches, which by
        // definition ran because both were non-null. The alternative - threading two non-null
        // locals through six methods - would say the same thing at more length.

        // XAML templates each open their own NAMESCOPE: the generated code-behind declares one
        // field per name per namescope, so the same x:Name may legally be reused in a sibling
        // DataTemplate. Matched by local name (a document may bind the presentation namespace to
        // any prefix, and these three are the only namescope-opening elements in practice).
        private static readonly HashSet<string> NamescopeElements = new(StringComparer.Ordinal)
        {
            "DataTemplate", "ControlTemplate", "ItemsPanelTemplate",
            "TreeDataTemplate", // Avalonia
        };

        // Two per-pass caches, both pure memoization of an expensive pure function.
        //
        // ResolveXmlNamespace filters the WHOLE catalog (every type from every restored assembly -
        // thousands, for a real Uno project) and re-runs the source-index conversion each time it
        // is called. Uncached, this pass would do that once per element PLUS once per dotted
        // attribute, on every 300 ms debounce tick. A page with 200 elements turns a linear scan
        // into a quadratic one for no gain: within one pass the answer cannot change.
        private readonly Dictionary<string, Dictionary<string, XamlTypeInfo>> _typesByUri = new(StringComparer.Ordinal);
        private readonly Dictionary<string, Dictionary<string, XamlMemberInfo>> _membersByType = new(StringComparer.Ordinal);

        // The member set used for INSTANCE-member validation (UNO0102/UNO0103 on a
        // plain, undotted attribute name) - catalog-backed via MembersOf, or source-only via
        // ProjectContext.EffectiveMembersOf. Null means "incomplete picture, stay silent", same
        // memoization rationale as the two caches above: EffectiveMembersOf re-walks a base-name
        // chain on every call, and this pass may see the same element type many times.
        private readonly Dictionary<string, Dictionary<string, XamlMemberInfo>?> _instanceMembersByType = new(StringComparer.Ordinal);

        // Memoizes CheckEnumValue's type-text -> catalog-enum resolution (see
        // ResolveEnumType) for the same reason - a source-only member's TypeText is looked up
        // fresh each time otherwise, and the fallback branch scans the whole WinUI/UWP namespace
        // slice of the catalog.
        private readonly Dictionary<string, XamlTypeInfo?> _resolvedEnumTypes = new(StringComparer.Ordinal);

        // Avalonia relaxes two attribute rules (see CheckAttributes / CheckAttachedProperty).
        private readonly XamlDialect _dialect;

        public Walk(XamlDocument doc, ProjectContext? project, MetadataCatalog? catalog, List<XamlDiagnostic> diagnostics)
        {
            _doc = doc;
            _dialect = XamlDialects.Of(doc);
            _project = project;
            _catalog = catalog;
            _diagnostics = diagnostics;
        }

        public void Visit(IXmlElementSyntax element, HashSet<string> siblingKeys, HashSet<string> names)
        {
            var nameNode = element.NameNode;
            string prefix = nameNode?.Prefix ?? string.Empty;
            string localName = nameNode?.LocalName ?? string.Empty;

            if (!localName.Contains('.'))
            {
                var namespaces = _doc.GetNamespaces(element);
                string? uri = namespaces.UriFor(prefix);

                if (DirectivesOnly)
                {
                    // Deliberately AHEAD of the namespace gates below. Those gates exist to stop
                    // the catalog-backed checks from judging types they cannot see; a duplicate
                    // x:Name is a clash whatever namespace its element sits in, and skipping a
                    // subtree here would silently drop the one verdict this mode can give.
                    CheckDirectives(element, namespaces, siblingKeys, names, prefix);
                }
                else if (uri is null)
                {
                    return; // undeclared prefix: nothing under here can be judged
                }
                else if (uri == UnoNamespaces.Xaml || uri == UnoNamespaces.MarkupCompat)
                {
                    // <x:String>, <mc:AlternateContent> - language constructs, not catalog types.
                    // No name/attribute checks, but their directives and children still count.
                    CheckDirectives(element, namespaces, siblingKeys, names, prefix);
                }
                else if (!IsJudgeableNamespace(uri))
                {
                    return; // designer/third-party vocabulary: skip the whole subtree (see below)
                }
                else
                {
                    var types = TypesFor(uri);
                    if (types.Count == 0)
                    {
                        return; // custom/unresolvable namespace: skip the whole subtree
                    }

                    types.TryGetValue(localName, out var type);

                    // A project class that is not a control - a value converter, a view locator,
                    // a template selector - is a perfectly good object element (usually a keyed
                    // resource) even though it is not in the control-candidate type set.
                    if (type is null && nameNode is not null && !IsDeclaredInSource(uri, localName))
                    {
                        _diagnostics.Add(new XamlDiagnostic(
                            ToSpan(nameNode.Span),
                            "UNO0101",
                            $"Unknown element '{element.Name}'. No type named '{localName}' is available in " +
                            $"the '{uri}' namespace.",
                            XamlDiagnosticSeverity.Warning));
                    }

                    CheckDirectives(element, namespaces, siblingKeys, names, prefix);

                    if (type is not null)
                    {
                        CheckAttributes(element, namespaces, type);
                    }
                }
            }

            // Property elements fall through to here with no checks of their own, but their
            // children ARE walked - a resource dictionary usually hangs off one.
            var childKeys = new HashSet<string>(StringComparer.Ordinal);

            // A template element's own x:Name still belongs to the OUTER namescope (checked
            // above); only its CHILDREN get the fresh one.
            var childNames = NamescopeElements.Contains(localName)
                ? new HashSet<string>(StringComparer.Ordinal)
                : names;

            foreach (var child in element.Elements)
            {
                Visit(child, childKeys, childNames);
            }
        }

        /// <summary>
        /// Whether this analyzer is entitled to have an opinion about the types in a xmlns URI.
        ///
        /// <see cref="ProjectContext.ResolveXmlNamespace"/> maps ANY URI that names no CLR
        /// namespace - including a designer vocabulary like
        /// "http://schemas.microsoft.com/expression/blend/2008" or a third-party
        /// "http://mycompany.com/schemas" - onto the implicit WinUI default type set. That is the
        /// right call for completion (an unrecognised URI in a Uno document is nearly always meant
        /// to be the default set), but for DIAGNOSTICS it is a false-positive generator: every
        /// element behind such a prefix would be measured against WinUI and reported unknown.
        ///
        /// Gated here, in the analyzer, rather than in ResolveXmlNamespace, because the completion
        /// side depends on the existing mapping - this is a diagnostics-only narrowing.
        /// A URI earns a verdict only when it is the presentation namespace, an Uno conditional
        /// namespace, or one that names CLR namespaces outright (using:/clr-namespace:/#using:).
        /// </summary>
        /// <summary>Whether some source type visible to this project is named
        /// <paramref name="localName"/> in one of the CLR namespaces <paramref name="uri"/> names.</summary>
        private bool IsDeclaredInSource(string uri, string localName)
        {
            foreach (var clrNamespace in UnoNamespaces.ClrNamespacesFrom(uri))
            {
                string fullName = clrNamespace + "." + localName;
                foreach (var index in _project!.VisibleSources)
                {
                    if (index.GetType(fullName) is not null)
                    {
                        return true;
                    }
                }
            }

            return false;
        }

        private static bool IsJudgeableNamespace(string uri) =>
            UnoNamespaces.IsDefaultUiNamespace(uri) ||
            UnoNamespaces.IsUnoConditionalUri(uri) ||
            UnoNamespaces.ClrNamespacesFrom(uri).Count > 0;

        // UNO0104 / UNO0105. An attribute counts as x:Name / x:Key by XamlDirectives' shared rule:
        // its prefix resolves to the XAML namespace through this document's own declarations -
        // never the hardcoded literal "x", which a document is free to bind to something else -
        // except in a document that declares no xmlns at all, where the literal "x" is accepted.
        // (With that fallback, a duplicate
        // x:Name in a bare, xmlns-less snippet reports here like everywhere else.)
        //
        // `names` is the enclosing NAMESCOPE's set (a fresh one inside every template), and
        // `elementPrefix` is the element's own xmlns prefix, which buckets the entry by platform:
        // <win:TextBlock x:Name="Title"/> next to <android:TextBlock x:Name="Title"/> is THE Uno
        // conditional idiom - exactly one of the two survives on any given platform, so they are
        // not a clash. Two variants behind the SAME platform prefix still are.
        private void CheckDirectives(
            IXmlElementSyntax element,
            XamlNamespaces namespaces,
            HashSet<string> siblingKeys,
            HashSet<string> names,
            string elementPrefix)
        {
            string platformBucket =
                _dialect != XamlDialect.Avalonia &&
                (UnoNamespaces.IsIncludedOnWindowsPrefix(elementPrefix) ||
                 UnoNamespaces.IsExcludedOnWindowsPrefix(elementPrefix))
                    ? elementPrefix
                    : string.Empty;

            foreach (var attribute in element.Attributes)
            {
                // An unprefixed Name=/Key= is a member of the element, never a directive (kept
                // from before, on top of the shared rule).
                string prefix = attribute.NameNode?.Prefix ?? string.Empty;
                string? directive = XamlDirectives.DirectiveLocalName(namespaces, attribute);

                if (prefix.Length == 0 || directive is not ("Name" or "Key"))
                {
                    continue;
                }

                string value = attribute.Value ?? string.Empty;
                if (value.Length == 0)
                {
                    continue;
                }

                if (directive == "Name")
                {
                    // '\u0000' cannot occur in either half, so the composite key is unambiguous.
                    if (!names.Add(platformBucket + '\u0000' + value))
                    {
                        _diagnostics.Add(new XamlDiagnostic(
                            ValueSpan(attribute),
                            "UNO0104",
                            $"Duplicate x:Name '{value}'. Names must be unique within a namescope.",
                            XamlDiagnosticSeverity.Error));
                    }
                }
                else if (!siblingKeys.Add(value))
                {
                    _diagnostics.Add(new XamlDiagnostic(
                        ValueSpan(attribute),
                        "UNO0105",
                        $"Duplicate x:Key '{value}' in the same dictionary.",
                        XamlDiagnosticSeverity.Error));
                }
            }
        }

        // UNO0102 / UNO0103.
        private void CheckAttributes(IXmlElementSyntax element, XamlNamespaces namespaces, XamlTypeInfo type)
        {
            // Gate 3 (see the class doc): the instance-member set is catalog-backed
            // (MembersOf) when `type` itself is a catalog type, or - for a source-only custom
            // control - ProjectContext.EffectiveMembersOf's walk out to the catalog. Null means the
            // picture is incomplete (an unresolvable base chain, or no restore yet): stay silent,
            // exactly as v1 did for every source-only type unconditionally.
            var instanceMembers = InstanceMembersOf(type);
            if (instanceMembers is null)
            {
                return;
            }

            foreach (var attribute in element.Attributes)
            {
                if (attribute.NameNode is not { } attributeName)
                {
                    continue;
                }

                string prefix = attributeName.Prefix ?? string.Empty;
                string localName = attributeName.LocalName ?? string.Empty;

                if (localName.Length == 0 || prefix == XmlnsPrefix || (prefix.Length == 0 && localName == XmlnsPrefix))
                {
                    continue; // xmlns / xmlns:p
                }

                string? attributeUri = namespaces.UriFor(prefix);

                // Whether an undotted local name is to be read as an INSTANCE member of this
                // element. True for the unprefixed form, and for a conditional platform prefix
                // that names the default set (`android:Visibility` IS `Visibility`); false for
                // every other prefix, where the only member form XAML allows is "prefix:Owner.Name".
                bool readsAsInstanceMember = prefix.Length == 0;

                if (prefix.Length > 0)
                {
                    if (attributeUri is null ||
                        attributeUri == UnoNamespaces.Xaml ||          // x:Name, x:Key, x:Class, ...
                        attributeUri == UnoNamespaces.MarkupCompat)    // mc:Ignorable
                    {
                        continue;
                    }

                    if (_dialect != XamlDialect.Avalonia && IsConditionalPlatformPrefix(prefix))
                    {
                        switch (ConditionalPrefixReading(attributeUri))
                        {
                            case ConditionalReading.DefaultSet:
                                readsAsInstanceMember = true;
                                break;
                            case ConditionalReading.AttachedOnly:
                                break; // the dotted check below still runs; a plain name stays silent
                            default: // ConditionalReading.Silent
                                continue; // bound to something else entirely: no opinion, as before
                        }
                    }
                    else if (UnoNamespaces.IsUnoConditionalUri(attributeUri))
                    {
                        // An Uno URI behind a non-platform prefix ("xmlns:droid=http://uno.ui/android")
                        // is not the conditional idiom this analyzer understands: unchanged, silent.
                        continue;
                    }
                }

                int dot = localName.LastIndexOf('.');

                // Avalonia's style-class toggles: Classes.selected="{Binding IsSelected}". "Classes"
                // is a real type, but what follows the dot is a class NAME the author invents, not
                // a member - so there is nothing to judge.
                if (dot > 0 && _dialect == XamlDialect.Avalonia && prefix.Length == 0 &&
                    localName.StartsWith("Classes.", StringComparison.Ordinal))
                {
                    continue;
                }

                if (dot > 0)
                {
                    CheckAttachedProperty(
                        attribute, attributeName.Span, localName[..dot], localName[(dot + 1)..], attributeUri);
                    continue;
                }

                if (!readsAsInstanceMember)
                {
                    continue;
                }

                instanceMembers.TryGetValue(localName, out var member);
                if (member is null)
                {
                    _diagnostics.Add(new XamlDiagnostic(
                        ToSpan(attributeName.Span),
                        "UNO0102",
                        $"'{type.Name}' has no property or event named '{localName}'.",
                        XamlDiagnosticSeverity.Warning));
                    continue;
                }

                CheckEnumValue(attribute, member);
            }
        }

        private static bool IsConditionalPlatformPrefix(string prefix) =>
            UnoNamespaces.IsIncludedOnWindowsPrefix(prefix) || UnoNamespaces.IsExcludedOnWindowsPrefix(prefix);

        /// <summary>How the local name behind a conditional platform prefix is to be read.</summary>
        private enum ConditionalReading
        {
            /// <summary>Bound to neither the presentation nor an Uno URI: no opinion (v1 behavior).</summary>
            Silent,

            /// <summary>Bound to the WinUI default set - the presentation URI (<c>win</c>'s
            /// convention) or a bare <c>http://uno.ui/&lt;platform&gt;</c>. The local name reads
            /// exactly as if the attribute were unprefixed: an instance member of the element, or
            /// <c>Owner.Prop</c> with the owner in that same default set.</summary>
            DefaultSet,

            /// <summary>An Uno URI carrying a <c>#using:</c> fragment - explicit CLR namespaces. A
            /// plain <c>prefix:Name</c> is ambiguous there (this element's member, or something from
            /// those namespaces?) and stays silent; only <c>prefix:Owner.Prop</c>, whose owner is
            /// looked up in those namespaces, is judged.</summary>
            AttachedOnly,
        }

        /// <summary>
        /// Uno's conditional XAML binds a platform prefix to a URI that stands in for the
        /// presentation namespace on that platform, so <c>android:Visibility="Collapsed"</c> is
        /// the ordinary <c>Visibility</c> member, compiled only for Android. The prefix alone says
        /// nothing about which type set it names, though - that is decided by the URI it is bound
        /// to, read through the document's own declarations (never assumed from the prefix's
        /// conventional meaning).
        /// </summary>
        private static ConditionalReading ConditionalPrefixReading(string uri)
        {
            if (uri == UnoNamespaces.Presentation)
            {
                return ConditionalReading.DefaultSet;
            }

            if (!UnoNamespaces.IsUnoConditionalUri(uri))
            {
                return ConditionalReading.Silent;
            }

            return UnoNamespaces.ClrNamespacesFrom(uri).Count == 0
                ? ConditionalReading.DefaultSet
                : ConditionalReading.AttachedOnly;
        }

        /// <summary>
        /// "Grid.Row" / "controls:Badge.Pulse" / "android:Grid.Row". The owner is resolved through
        /// the attribute's own xmlns URI (the default namespace when the attribute is unprefixed;
        /// the WinUI default set again for a bare conditional URI, or the <c>#using:</c> namespaces
        /// for one that carries them), which is what makes a source-declared attached DP resolve:
        /// <see cref="ProjectContext.ResolveXmlNamespace"/> already merges
        /// <see cref="SourceTypeInfo.AttachedDps"/> into the type it returns.
        ///
        /// Two silences, both deliberate: an owner name that resolves to no type at all says
        /// nothing (the document may be naming a type from a namespace this analyzer cannot see),
        /// and an owner that resolved only from source is not judged for the same reason instance
        /// members of a source type are not - the picture is syntactic and incomplete.
        /// </summary>
        private void CheckAttachedProperty(
            XmlAttributeSyntax attribute, TextSpan nameSpan, string ownerName, string propertyName, string? attributeUri)
        {
            if (attributeUri is null)
            {
                return;
            }

            if (!TypesFor(attributeUri).TryGetValue(ownerName, out var owner))
            {
                return; // unknown owner type: silence
            }

            MembersOf(owner).TryGetValue(propertyName, out var found);
            var member = found is { IsAttached: true } or { IsAlsoAttached: true } ? found : null;
            if (member is not null)
            {
                CheckEnumValue(attribute, member);
                return;
            }

            // Avalonia: any AvaloniaProperty may be written in Owner.Property form, and attached
            // properties re-exposed through AddOwner (TextElement.FontSize, TextBlock.Foreground)
            // carry an instance wrapper of the same name - which is the one the member table keeps.
            // A non-event member of that name is therefore a valid target, not a mistake.
            if (_dialect == XamlDialect.Avalonia && found is { IsEvent: false })
            {
                CheckEnumValue(attribute, found);
                return;
            }

            if (_catalog!.GetType(owner.FullName) is null)
            {
                return; // source-derived owner: an incomplete picture, so no verdict
            }

            _diagnostics.Add(new XamlDiagnostic(
                ToSpan(nameSpan),
                "UNO0102",
                $"'{owner.Name}' has no attached property named '{propertyName}'.",
                XamlDiagnosticSeverity.Warning));
        }

        /// <summary>The types a xmlns URI makes available, indexed by simple name. First one wins
        /// on a name collision - the same rule <c>FirstOrDefault(t =&gt; t.Name == ...)</c> applied,
        /// since <see cref="ProjectContext.ResolveXmlNamespace"/> can return two types of the same
        /// simple name (an assembly type and a source type in different CLR namespaces).</summary>
        private Dictionary<string, XamlTypeInfo> TypesFor(string uri)
        {
            if (_typesByUri.TryGetValue(uri, out var cached))
            {
                return cached;
            }

            var byName = new Dictionary<string, XamlTypeInfo>(StringComparer.Ordinal);
            foreach (var type in _project!.ResolveXmlNamespace(uri))
            {
                byName.TryAdd(type.Name, type);
            }

            _typesByUri[uri] = byName;
            return byName;
        }

        /// <summary>Declared + inherited members, indexed by name. Safe as a name-keyed map because
        /// <see cref="MetadataCatalog.AllMembers"/> already dedupes by name (nearest declaration
        /// wins), so no member is lost by the indexing.</summary>
        private Dictionary<string, XamlMemberInfo> MembersOf(XamlTypeInfo type)
        {
            if (_membersByType.TryGetValue(type.FullName, out var cached))
            {
                return cached;
            }

            var byName = new Dictionary<string, XamlMemberInfo>(StringComparer.Ordinal);
            foreach (var member in _catalog!.AllMembers(type))
            {
                byName.TryAdd(member.Name, member);
            }

            _membersByType[type.FullName] = byName;
            return byName;
        }

        /// <summary>
        /// The member set <see cref="CheckAttributes"/> judges a plain, undotted
        /// attribute name against: <see cref="MembersOf"/> (catalog-backed, never null) when
        /// <paramref name="type"/> is itself a catalog type; otherwise
        /// <see cref="ProjectContext.EffectiveMembersOf"/>'s own-plus-inherited walk for a
        /// source-only type. Null propagates EffectiveMembersOf's "incomplete picture" verdict
        /// unchanged - the chain never reached the catalog (unresolvable base, or no restore yet),
        /// so no member of this type can be judged either way.
        /// </summary>
        private Dictionary<string, XamlMemberInfo>? InstanceMembersOf(XamlTypeInfo type)
        {
            if (_instanceMembersByType.TryGetValue(type.FullName, out var cached))
            {
                return cached;
            }

            Dictionary<string, XamlMemberInfo>? byName;
            if (_catalog!.GetType(type.FullName) is not null)
            {
                byName = MembersOf(type);
            }
            else if (_project!.EffectiveMembersOf(type.FullName) is { } effective)
            {
                byName = new Dictionary<string, XamlMemberInfo>(StringComparer.Ordinal);
                foreach (var member in effective)
                {
                    byName.TryAdd(member.Name, member);
                }
            }
            else
            {
                byName = null;
            }

            _instanceMembersByType[type.FullName] = byName;
            return byName;
        }

        /// <summary>
        /// UNO0103. Fires only when every gate holds: the member's type resolves to a catalog ENUM
        /// (see <see cref="ResolveEnumType"/>), the value is a non-empty literal, and it is neither
        /// a markup extension nor the <c>{}</c> literal-brace escape. Case-sensitive, because XAML
        /// enum parsing is.
        ///
        /// Comma-separated parts are each checked independently (WinUI has flags enums like
        /// <c>ManipulationModes="TranslateX,TranslateY"</c>), and a purely numeric part is accepted -
        /// an integer is a legal XAML spelling of an enum value and rejecting it would be wrong.
        /// </summary>
        private void CheckEnumValue(XmlAttributeSyntax attribute, XamlMemberInfo member)
        {
            var memberType = ResolveEnumType(member.TypeFullName);
            if (memberType is null)
            {
                return;
            }

            string value = attribute.Value ?? string.Empty;
            if (value.Length == 0 ||
                value.StartsWith("{}", StringComparison.Ordinal) ||
                MarkupExtensionParser.IsMarkupExtension(value))
            {
                return;
            }

            foreach (var part in value.Split(','))
            {
                string literal = part.Trim();
                if (literal.Length == 0)
                {
                    return; // a trailing/empty part means this is not a plain enum literal; stay quiet
                }

                if (memberType.EnumValues.Contains(literal, StringComparer.Ordinal) ||
                    long.TryParse(literal, out _))
                {
                    continue;
                }

                _diagnostics.Add(new XamlDiagnostic(
                    ValueSpan(attribute),
                    "UNO0103",
                    $"'{literal}' is not a value of enum '{memberType.FullName}'. Expected one of: " +
                    string.Join(", ", memberType.EnumValues) + ".",
                    XamlDiagnosticSeverity.Error));
                return; // one diagnostic per attribute, over the whole value
            }
        }

        /// <summary>
        /// Resolves a member's verbatim <see cref="XamlMemberInfo.TypeFullName"/> to a catalog
        /// ENUM, or null when it names none - delegated whole to
        /// <see cref="MetadataCatalog.ResolveEnumType"/>, the ONE resolver this analyzer, the
        /// semantic-token classifier and the completion engine all share, so a member is an
        /// "enum-typed member" to all three or to none.
        ///
        /// Unresolvable -&gt; null -&gt; <see cref="CheckEnumValue"/> stays silent, the same
        /// "incomplete picture" posture as everywhere else in this class. Memoized per pass: the
        /// resolver's fallback branch scans the catalog's whole WinUI/UWP namespace slice, and one
        /// pass sees the same member type text over and over.
        /// </summary>
        private XamlTypeInfo? ResolveEnumType(string typeText)
        {
            if (_resolvedEnumTypes.TryGetValue(typeText, out var cached))
            {
                return cached;
            }

            XamlTypeInfo? resolved = _catalog!.ResolveEnumType(typeText);
            _resolvedEnumTypes[typeText] = resolved;
            return resolved;
        }
    }

    /// <summary>The attribute value's text, strictly between its quotes.</summary>
    private static Span ValueSpan(XmlAttributeSyntax attribute)
    {
        var valueNode = attribute.ValueNode;
        if (valueNode is null)
        {
            return ToSpan(attribute.Span);
        }

        int start = valueNode.StartQuoteToken?.Span.End ?? valueNode.Span.Start;
        int end = valueNode.EndQuoteToken?.Span.Start ?? valueNode.Span.End;
        return new Span(start, Math.Max(0, end - start));
    }

    private static Span ToSpan(TextSpan span) => new(span.Start, span.Length);
}
