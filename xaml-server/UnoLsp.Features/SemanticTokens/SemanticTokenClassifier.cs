using Microsoft.Language.Xml;
using UnoLsp.Metadata;
using UnoLsp.Parsing;

namespace UnoLsp.Features.SemanticTokens;

/// <summary>The semantic categories this server can prove for a stretch of XAML text. Deliberately
/// a small set: each one maps onto a standard LSP semantic token type, so no client-side legend or
/// theme contribution is needed for a color to appear.</summary>
public enum XamlTokenType
{
    Class,
    Property,
    Event,
    EnumMember,
    Variable,
    Macro,

    /// <summary>Reserved for a xmlns prefix. Nothing emits it today (rule 4 leaves prefixes to the
    /// grammar); it stays in the legend so adding it later needs no protocol change.</summary>
    Namespace,
}

[Flags]
public enum XamlTokenModifier
{
    None = 0,

    /// <summary>The type came from a restored NuGet assembly rather than this project's own
    /// source - the one distinction that makes a custom control visibly different from a
    /// framework one.</summary>
    DefaultLibrary = 1,

    /// <summary>This occurrence DECLARES the name (an <c>x:Name</c>/<c>x:Key</c> value) rather
    /// than referencing one.</summary>
    Declaration = 2,
}

/// <summary>One classified stretch of document text. <see cref="Span"/> is document-absolute,
/// exactly like <c>XamlDiagnostic.Span</c>.</summary>
public sealed record XamlSemanticToken(Span Span, XamlTokenType Type, XamlTokenModifier Modifiers);

/// <summary>
/// Classifies a XAML document into semantic tokens that LAYER OVER the TextMate grammar.
///
/// The governing rule is narrower than "color everything": a semantic token OVERRIDES the
/// grammar's color for the range it covers, so emitting one where the server is guessing is
/// strictly worse than emitting nothing - the grammar's answer was already reasonable. Tokens are
/// therefore produced only where the server knows something the grammar cannot:
///
/// <list type="number">
/// <item>An element's LOCAL name that resolves to a real type -&gt; <see cref="XamlTokenType.Class"/>,
/// carrying <see cref="XamlTokenModifier.DefaultLibrary"/> when that type came from the assembly
/// catalog and no modifier when it came from this project's own source (a custom control). A
/// property element (<c>&lt;Grid.RowDefinitions&gt;</c>) splits into a Class on the owner half and
/// a Property on the member half, and only when BOTH halves resolve.</item>
/// <item>An attribute name that resolves to a member of the element's type -&gt;
/// <see cref="XamlTokenType.Property"/> or <see cref="XamlTokenType.Event"/>; an attached
/// <c>Owner.Name</c> splits like a property element. <c>x:</c>, <c>mc:</c> and <c>xmlns</c>
/// attributes are directives, not members, and are never classified.</item>
/// <item>Attribute VALUES: an enum literal that is genuinely a member of the property's enum type
/// -&gt; <see cref="XamlTokenType.EnumMember"/>; an <c>x:Name</c>/<c>x:Key</c> value -&gt;
/// <see cref="XamlTokenType.Variable"/> + <see cref="XamlTokenModifier.Declaration"/>; a markup
/// extension's name -&gt; <see cref="XamlTokenType.Macro"/>; and a
/// <c>{StaticResource}</c>/<c>{ThemeResource}</c> first positional that matches a key the
/// workspace actually declares -&gt; <see cref="XamlTokenType.Variable"/>. A <c>Path=</c>/<c>Mode=</c>
/// member name inside an extension is left alone - the grammar already colors it, and the server
/// knows nothing extra about it.</item>
/// <item>xmlns prefixes, comments and CDATA are never classified.</item>
/// <item>With a null project only the two PURE-SYNTAX answers survive: markup-extension names and
/// <c>x:Name</c>/<c>x:Key</c> declarations. Nothing type-derived is guessed at.</item>
/// </list>
///
/// The result is ordered by <see cref="Span.Start"/> and non-overlapping (the LSP wire format is a
/// delta encoding that cannot express either violation), and <see cref="Classify"/> never throws -
/// an unanticipated tree shape yields whatever was classified before it.
/// </summary>
public static class SemanticTokenClassifier
{
    private const string XmlnsName = "xmlns";

    public static IReadOnlyList<XamlSemanticToken> Classify(XamlDocument doc, ProjectContext? project)
    {
        var tokens = new List<XamlSemanticToken>();

        if (doc is null)
        {
            return tokens;
        }

        try
        {
            // Single capture, per ProjectContext's documented concurrency contract: a background
            // re-index can swap Assemblies out at any moment, so one pass sees one snapshot.
            var pass = new Pass(doc, project, project?.Assemblies, tokens);

            foreach (var element in doc.Descendants())
            {
                pass.Visit(element);
            }
        }
        catch
        {
            // Same posture as every other feature here: return what was found, never throw. A
            // failed semantic-tokens request makes VS Code drop highlighting for the whole file.
        }

        return Normalize(tokens);
    }

    /// <summary>
    /// Sorts by start offset and drops anything the wire format cannot carry: empty spans, spans
    /// outside the document, and any token overlapping one already kept. Overlap should not arise
    /// from the rules above (an owner/member pair is split around the '.', never nested), but the
    /// encoding is a per-token delta with no way to express a violation, so it is enforced here
    /// rather than assumed - the shortest token at a given start wins, and everything it collides
    /// with is dropped.
    /// </summary>
    private static IReadOnlyList<XamlSemanticToken> Normalize(List<XamlSemanticToken> tokens)
    {
        tokens.Sort((a, b) => a.Span.Start != b.Span.Start
            ? a.Span.Start.CompareTo(b.Span.Start)
            : a.Span.Length.CompareTo(b.Span.Length));

        var result = new List<XamlSemanticToken>(tokens.Count);
        int keptEnd = 0;

        foreach (var token in tokens)
        {
            if (token.Span.Length <= 0 || token.Span.Start < 0)
            {
                continue;
            }

            if (result.Count > 0 && token.Span.Start < keptEnd)
            {
                continue;
            }

            result.Add(token);
            keptEnd = token.Span.Start + token.Span.Length;
        }

        return result;
    }

    /// <summary>
    /// One classification pass. Unlike <c>MetadataAnalyzer</c>'s recursive walk this is a flat
    /// sweep over <see cref="XamlDocument.Descendants"/>: there is no subtree to skip here.
    /// Skipping exists in the analyzer to stop a false-positive diagnostic escaping from a
    /// namespace it cannot see; a token is only ever emitted on a POSITIVE resolution, so an
    /// unresolvable element simply contributes nothing and its children are judged on their own
    /// namespaces.
    /// </summary>
    private sealed class Pass
    {
        private readonly XamlDocument _doc;

        // Uno's conditional prefixes mean nothing in an Avalonia document.
        private readonly XamlDialect _dialect;
        private readonly ProjectContext? _project;
        private readonly MetadataCatalog? _catalog;
        private readonly List<XamlSemanticToken> _tokens;

        // The same two memoizations MetadataAnalyzer carries, and for the same reason:
        // ResolveXmlNamespace filters the whole catalog on every call, so an uncached lookup per
        // element turns one pass over a 200-element page into a quadratic scan.
        private readonly Dictionary<string, Dictionary<string, XamlTypeInfo>> _typesByUri = new(StringComparer.Ordinal);
        private readonly Dictionary<string, Dictionary<string, XamlMemberInfo>> _membersByType = new(StringComparer.Ordinal);
        private HashSet<string>? _resourceKeys;

        public Pass(XamlDocument doc, ProjectContext? project, MetadataCatalog? catalog, List<XamlSemanticToken> tokens)
        {
            _doc = doc;
            _dialect = XamlDialects.Of(doc);
            _project = project;
            _catalog = catalog;
            _tokens = tokens;
        }

        public void Visit(IXmlElementSyntax element)
        {
            var nameNode = element.NameNode;
            string prefix = nameNode?.Prefix ?? string.Empty;
            string localName = nameNode?.LocalName ?? string.Empty;

            var namespaces = _doc.GetNamespaces(element);
            string? uri = namespaces.UriFor(prefix);

            var parts = ClassifyElementName(uri, localName, out var elementType);

            EmitNameParts(nameNode, localName, parts);

            // The end tag names the same element, so it earns the same colors - but only when it
            // genuinely spells the same name. A mismatched end tag (an edit in progress) gets
            // nothing rather than the start tag's classification painted over the wrong text.
            if (element is XmlElementSyntax full &&
                full.EndTag?.NameNode is { } endName &&
                (endName.Prefix ?? string.Empty) == prefix &&
                (endName.LocalName ?? string.Empty) == localName)
            {
                EmitNameParts(endName, localName, parts);
            }

            foreach (var attribute in element.Attributes)
            {
                VisitAttribute(namespaces, elementType, attribute);
            }
        }

        // ---- Rule 1: element names -----------------------------------------------------------

        /// <summary>
        /// The tokens to paint over an element's local name, expressed relative to the START of
        /// that local name so the same answer can be applied to both the start and the end tag.
        /// Empty when nothing resolved. <paramref name="elementType"/> is the element's own type
        /// (null for a property element, whose "type" is its owner's member).
        /// </summary>
        private IReadOnlyList<NamePart> ClassifyElementName(string? uri, string localName, out XamlTypeInfo? elementType)
        {
            elementType = null;

            if (_project is null || localName.Length == 0)
            {
                return Array.Empty<NamePart>();
            }

            int dot = localName.LastIndexOf('.');
            if (dot > 0)
            {
                return ClassifyDottedName(uri, localName, dot, attachedOnly: false, out _);
            }

            if (ResolveType(uri, localName) is not { } type)
            {
                return Array.Empty<NamePart>();
            }

            elementType = type;
            return new[] { new NamePart(0, localName.Length, XamlTokenType.Class, ModifiersFor(type)) };
        }

        /// <summary>
        /// The shared shape of a property element (<c>&lt;Grid.RowDefinitions&gt;</c>) and an
        /// attached-property attribute (<c>Grid.Row="0"</c>): an owner type and one of its members,
        /// separated by the last '.'. Both halves must resolve or nothing is emitted - half a pair
        /// reads as a mis-highlight, and the grammar's uniform color is the better answer.
        /// </summary>
        private IReadOnlyList<NamePart> ClassifyDottedName(
            string? uri, string localName, int dot, bool attachedOnly, out XamlMemberInfo? member)
        {
            member = null;

            string ownerName = localName[..dot];
            string memberName = localName[(dot + 1)..];

            if (ownerName.Length == 0 || memberName.Length == 0)
            {
                return Array.Empty<NamePart>();
            }

            if (ResolveType(uri, ownerName) is not { } owner)
            {
                return Array.Empty<NamePart>();
            }

            if (!MembersOf(owner).TryGetValue(memberName, out var found))
            {
                return Array.Empty<NamePart>();
            }

            // An "Owner.Name" ATTRIBUTE is XAML's attached-property form and nothing else, so a
            // plain instance property of that owner is not what was written; a property ELEMENT
            // has the opposite reading and passes attachedOnly: false.
            if (attachedOnly && !found.IsAttached && !found.IsAlsoAttached)
            {
                return Array.Empty<NamePart>();
            }

            member = found;
            return new[]
            {
                new NamePart(0, ownerName.Length, XamlTokenType.Class, ModifiersFor(owner)),
                new NamePart(dot + 1, memberName.Length, MemberTokenType(found), XamlTokenModifier.None),
            };
        }

        // ---- Rule 2: attribute names ---------------------------------------------------------

        private void VisitAttribute(XamlNamespaces namespaces, XamlTypeInfo? elementType, XmlAttributeSyntax attribute)
        {
            if (attribute.NameNode is not { } nameNode)
            {
                return;
            }

            string prefix = nameNode.Prefix ?? string.Empty;
            string localName = nameNode.LocalName ?? string.Empty;

            if (localName.Length == 0)
            {
                return;
            }

            // Rule 4: a xmlns declaration is pure grammar territory, name and value alike.
            if (prefix == XmlnsName || (prefix.Length == 0 && localName == XmlnsName))
            {
                return;
            }

            var member = ClassifyAttributeName(namespaces, elementType, nameNode, prefix, localName);

            var valueSpan = ValueSpan(attribute);
            if (valueSpan.Length <= 0)
            {
                return;
            }

            // Read the value from the document rather than from XmlAttributeSyntax.Value, so every
            // offset computed inside it is document-absolute by construction.
            string value = Slice(valueSpan);

            if (MarkupExtensionParser.IsMarkupExtension(value))
            {
                if (MarkupExtensionParser.Parse(value, valueSpan.Start) is { } extension)
                {
                    ClassifyMarkupExtension(extension);
                }

                return;
            }

            // XamlDirectives' shared rule (an unprefixed Name=/Key= is a member, never a directive).
            if (prefix.Length > 0 && XamlDirectives.DirectiveLocalName(namespaces, attribute) is ("Name" or "Key"))
            {
                Add(valueSpan, XamlTokenType.Variable, XamlTokenModifier.Declaration);
                return;
            }

            if (member is not null)
            {
                ClassifyEnumLiteral(member, value, valueSpan);
            }
        }

        /// <summary>
        /// Emits the attribute name's tokens and returns the member it resolved to (null when it
        /// resolved to nothing, which includes every directive). The prefix rules mirror
        /// <c>MetadataAnalyzer.CheckAttributes</c> exactly, including its conditional-XAML reading:
        /// <c>android:Visibility</c> IS <c>Visibility</c> when the prefix is bound to the WinUI
        /// default set, and is ambiguous - so silent - when it is bound to explicit CLR namespaces.
        /// </summary>
        private XamlMemberInfo? ClassifyAttributeName(
            XamlNamespaces namespaces, XamlTypeInfo? elementType, XmlNameSyntax nameNode, string prefix, string localName)
        {
            if (_project is null)
            {
                return null;
            }

            string? uri = namespaces.UriFor(prefix);
            bool readsAsInstanceMember = prefix.Length == 0;

            if (prefix.Length > 0)
            {
                if (uri is null ||
                    uri == UnoNamespaces.Xaml ||        // x:Name, x:Key, x:Class, ...
                    uri == UnoNamespaces.MarkupCompat)  // mc:Ignorable
                {
                    return null;
                }

                if (_dialect != XamlDialect.Avalonia && IsConditionalPlatformPrefix(prefix))
                {
                    switch (ConditionalPrefixReading(uri))
                    {
                        case ConditionalReading.DefaultSet:
                            readsAsInstanceMember = true;
                            break;
                        case ConditionalReading.AttachedOnly:
                            break; // only the dotted form below is unambiguous
                        default:
                            return null;
                    }
                }
                else if (UnoNamespaces.IsUnoConditionalUri(uri))
                {
                    return null; // an Uno URI behind a non-platform prefix: not the idiom we read
                }
            }

            int dot = localName.LastIndexOf('.');
            if (dot > 0)
            {
                var attached = ClassifyDottedName(uri, localName, dot, attachedOnly: true, out var attachedMember);
                EmitNameParts(nameNode, localName, attached);
                return attachedMember;
            }

            if (!readsAsInstanceMember || elementType is null)
            {
                return null;
            }

            if (!MembersOf(elementType).TryGetValue(localName, out var member))
            {
                return null;
            }

            EmitNameParts(nameNode, localName, new[]
            {
                new NamePart(0, localName.Length, MemberTokenType(member), XamlTokenModifier.None),
            });

            return member;
        }

        // ---- Rule 3: attribute values ---------------------------------------------------------

        private void ClassifyMarkupExtension(MarkupExtensionNode node)
        {
            if (node.Name.Length > 0)
            {
                Add(node.NameSpan, XamlTokenType.Macro, XamlTokenModifier.None);
            }

            ClassifyResourceKey(node);

            foreach (var member in node.Members)
            {
                if (member.NestedValue is { } nested)
                {
                    ClassifyMarkupExtension(nested);
                }
            }
        }

        /// <summary>A <c>{StaticResource K}</c>/<c>{ThemeResource K}</c> first positional, but only
        /// when the workspace's XAML index actually declares K. An unresolved key is exactly the
        /// case where the grammar's plain coloring should stand - and where the diagnostics side
        /// stays silent too.</summary>
        private void ClassifyResourceKey(MarkupExtensionNode node)
        {
            if (_project is null || !MarkupExtensionNames.IsResourceLookup(node.Name))
            {
                return;
            }

            var positional = node.Members.FirstOrDefault(m => m.Name is null);
            if (positional?.StringValue is not { Length: > 0 } key)
            {
                return;
            }

            // Widened from _project.Xaml (own project only) to _project.VisibleXaml
            // (own project, then the ProjectReference closure) so a {StaticResource} key declared
            // in a referenced library colors as a known resource here too, matching completion's
            // ResourceKeyCandidates.
            _resourceKeys ??= new HashSet<string>(
                _project.VisibleXaml.SelectMany(x => x.Resources).Select(r => r.Key), StringComparer.Ordinal);

            if (_resourceKeys.Contains(key))
            {
                Add(positional.ValueSpan, XamlTokenType.Variable, XamlTokenModifier.None);
            }
        }

        /// <summary>The whole value, when the member's type is a catalog enum and the value is
        /// verbatim one of its members. A comma-separated flags list is deliberately not split:
        /// the parts are separated by punctuation the grammar already colors, and painting over
        /// the separators would be wrong.</summary>
        private void ClassifyEnumLiteral(XamlMemberInfo member, string value, Span valueSpan)
        {
            // MetadataCatalog.ResolveEnumType, not a bare GetType: a SOURCE-declared member carries
            // its verbatim syntactic type text ("Visibility"), which no exact full-name lookup can
            // hit. The analyzer and the completion engine resolve through the same method, so a
            // literal painted as an enumMember here is exactly one the analyzer would accept and
            // the completion list would have offered.
            if (_catalog?.ResolveEnumType(member.TypeFullName) is not { } enumType)
            {
                return;
            }

            if (enumType.EnumValues.Contains(value, StringComparer.Ordinal))
            {
                Add(valueSpan, XamlTokenType.EnumMember, XamlTokenModifier.None);
            }
        }

        // ---- Resolution helpers ---------------------------------------------------------------

        /// <summary>
        /// The type a (prefix-resolved) URI makes available under <paramref name="name"/>, or null.
        /// The namespace gate is <c>MetadataAnalyzer.IsJudgeableNamespace</c> verbatim: a designer
        /// or third-party <c>http://</c> vocabulary would otherwise be mapped onto the WinUI
        /// default set by <see cref="ProjectContext.ResolveXmlNamespace"/> and every element behind
        /// it painted as a framework class.
        /// </summary>
        private XamlTypeInfo? ResolveType(string? uri, string name)
        {
            if (_project is null || uri is null || name.Length == 0 || !IsResolvableNamespace(uri))
            {
                return null;
            }

            return TypesFor(uri).TryGetValue(name, out var type) ? type : null;
        }

        private static bool IsResolvableNamespace(string uri) =>
            UnoNamespaces.IsDefaultUiNamespace(uri) ||
            UnoNamespaces.IsUnoConditionalUri(uri) ||
            UnoNamespaces.ClrNamespacesFrom(uri).Count > 0;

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

        /// <summary>
        /// The members an attribute name on <paramref name="type"/> can resolve to.
        ///
        /// - Catalog type, catalog loaded: declared + inherited (<see cref="MetadataCatalog.AllMembers"/>).
        /// - SOURCE-ONLY type, catalog loaded: declared + everything its base
        ///   chain inherits once that chain reaches the catalog, via
        ///   <see cref="ProjectContext.EffectiveMembersOf"/> - the same member set
        ///   <c>MetadataAnalyzer.InstanceMembersOf</c> judges against, so an inherited <c>Width</c>
        ///   on a custom control gets a Property token instead of the analyzer accepting it while
        ///   the classifier stays silent. A null from there (an unresolvable base chain) falls back
        ///   to the previous behavior rather than losing the type's own declared members: the
        ///   classifier only ever ADDS a token for a name it found, so an incomplete member set
        ///   costs coloring, never correctness.
        /// - No catalog (before the first restore): declared members only, the same rule
        ///   <c>CompletionEngine.MembersOf</c> applies.
        /// </summary>
        private Dictionary<string, XamlMemberInfo> MembersOf(XamlTypeInfo type)
        {
            if (_membersByType.TryGetValue(type.FullName, out var cached))
            {
                return cached;
            }

            var byName = new Dictionary<string, XamlMemberInfo>(StringComparer.Ordinal);
            foreach (var member in MemberSourceFor(type))
            {
                byName.TryAdd(member.Name, member);
            }

            _membersByType[type.FullName] = byName;
            return byName;
        }

        private IEnumerable<XamlMemberInfo> MemberSourceFor(XamlTypeInfo type)
        {
            if (_catalog is not { } catalog)
            {
                return type.Members;
            }

            if (catalog.GetType(type.FullName) is not null)
            {
                return catalog.AllMembers(type);
            }

            return _project?.EffectiveMembersOf(type.FullName) ?? catalog.AllMembers(type);
        }

        /// <summary>The one distinction the grammar cannot draw: a framework type (from a restored
        /// assembly) versus a control declared in this project's own source.</summary>
        private XamlTokenModifier ModifiersFor(XamlTypeInfo type) =>
            _catalog?.GetType(type.FullName) is not null
                ? XamlTokenModifier.DefaultLibrary
                : XamlTokenModifier.None;

        private static XamlTokenType MemberTokenType(XamlMemberInfo member) =>
            member.IsEvent ? XamlTokenType.Event : XamlTokenType.Property;

        private static bool IsConditionalPlatformPrefix(string prefix) =>
            UnoNamespaces.IsIncludedOnWindowsPrefix(prefix) || UnoNamespaces.IsExcludedOnWindowsPrefix(prefix);

        private enum ConditionalReading
        {
            Silent,
            DefaultSet,
            AttachedOnly,
        }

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

        // ---- Emission helpers -----------------------------------------------------------------

        /// <summary>Paints <paramref name="parts"/> - offsets relative to the start of the local
        /// name - over <paramref name="nameNode"/>'s local-name token. The length guard is what
        /// keeps a recovered/partial name from producing a span that doesn't line up with the text
        /// the parts were computed from.</summary>
        private void EmitNameParts(XmlNameSyntax? nameNode, string localName, IReadOnlyList<NamePart> parts)
        {
            if (parts.Count == 0 || nameNode?.LocalNameNode is not { } localToken)
            {
                return;
            }

            var span = localToken.Span;
            if (span.Length != localName.Length)
            {
                return;
            }

            foreach (var part in parts)
            {
                Add(new Span(span.Start + part.Offset, part.Length), part.Type, part.Modifiers);
            }
        }

        private void Add(Span span, XamlTokenType type, XamlTokenModifier modifiers)
        {
            string text = _doc.Text ?? string.Empty;
            if (span.Length <= 0 || span.Start < 0 || span.Start + span.Length > text.Length)
            {
                return;
            }

            _tokens.Add(new XamlSemanticToken(span, type, modifiers));
        }

        private string Slice(Span span)
        {
            string text = _doc.Text ?? string.Empty;
            if (span.Start < 0 || span.Length <= 0 || span.Start + span.Length > text.Length)
            {
                return string.Empty;
            }

            return text.Substring(span.Start, span.Length);
        }

        /// <summary>The attribute value's text, strictly between its quotes - the same convention
        /// <c>MetadataAnalyzer</c> and <c>XamlIndex</c> use for reporting on a value.</summary>
        private static Span ValueSpan(XmlAttributeSyntax attribute)
        {
            if (attribute.ValueNode is not { } valueNode)
            {
                return new Span(attribute.Span.Start, 0);
            }

            int start = valueNode.StartQuoteToken?.Span.End ?? valueNode.Span.Start;
            int end = valueNode.EndQuoteToken?.Span.Start ?? valueNode.Span.End;
            return new Span(start, Math.Max(0, end - start));
        }

        /// <summary>One token to paint over part of a local name, positioned relative to that
        /// name's start so the same description serves both the start and the end tag.</summary>
        private readonly record struct NamePart(int Offset, int Length, XamlTokenType Type, XamlTokenModifier Modifiers);
    }
}
