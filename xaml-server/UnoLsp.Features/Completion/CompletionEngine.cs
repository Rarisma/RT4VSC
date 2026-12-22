using System.Globalization;
using Microsoft.Language.Xml;
using UnoLsp.Metadata;
using UnoLsp.Parsing;

namespace UnoLsp.Features.Completion;

/// <summary>
/// One completion candidate, in protocol-agnostic form. <see cref="Label"/> is what the user
/// reads; <see cref="InsertText"/> is what lands in the document; <see cref="FilterText"/> is what
/// the client matches the typed word against (defaulting to the label when null).
///
/// <see cref="FilterText"/> is needed because of the client's
/// word range: language-configuration.json's wordPattern includes ':' and '.', so at
/// <c>&lt;controls:Ba|</c> VS Code's current word is "controls:Ba", not "Ba". A candidate labelled
/// and inserted as the bare "Badge" is filtered out (the word doesn't prefix-match it) and, had it
/// survived, would replace the whole word and clobber the prefix the user typed. Prefixed
/// ElementName candidates therefore filter and insert as the full "controls:Badge". Appended as an
/// optional trailing parameter, so every existing positional construction is unaffected.
///
/// <see cref="SortText"/> is what the client ORDERS by, defaulting
/// to the label when null. The engine sets it only where a kind-grouped or declaration order beats
/// the client's alphabetical default: attribute names (own members, inherited members, attached
/// properties, directives, xmlns:), element names (types before property elements, with
/// types assignable to the parent's [ContentProperty] first, and that property's own
/// element heading the property-element group) and enum values (declaration order - WinUI's is
/// meaningful). Everything else leaves it null.
/// </summary>
public sealed record CompletionItemModel(
    string Label,
    CompletionItemModelKind Kind,
    string? InsertText = null,
    string? Detail = null,
    string? Documentation = null,
    string? FilterText = null,
    string? SortText = null);

public enum CompletionItemModelKind
{
    Element,
    Property,
    Event,
    AttachedProperty,
    EnumValue,
    ResourceKey,
    MarkupExtension,
    Namespace,
    BindPath,

    /// <summary>
    /// A value that refers to another element in this document by its x:Name
    /// (currently only <c>{Binding ElementName=</c>). It has its own kind
    /// because the closest other one (ResourceKey) names a different concept (a dictionary
    /// key, not an element reference), so this is a small, additive new kind rather than a
    /// misleading reuse of an existing one.
    /// </summary>
    ElementReference,
}

/// <summary>
/// Turns a caret position in a XAML document into completion candidates, using the project's
/// merged assembly + source metadata (<see cref="ProjectContext"/>).
///
/// Two rules govern everything here:
///
/// 1. <b>Silence over noise.</b> Anything that can't be resolved - an undeclared xmlns prefix, a
///    prefix bound to a URI this tool doesn't know (see <see cref="UnoNamespaces.IsKnownXamlNamespaceUri"/>),
///    an unknown element type, a property whose type isn't in the catalog - yields an empty list,
///    not a guess. A null project (no workspace context yet) yields only the XML-level directives that
///    are true regardless of metadata. This is the same principle the diagnostics side follows:
///    a missing completion entry is a nuisance, a wrong one is a lie.
/// 2. <b>The client filters.</b> The full candidate set for the context is returned even when a
///    partial word has been typed - VS Code narrows the list itself, and re-filtering here would
///    fight it (and break as soon as the client's fuzzy matcher disagrees with ours).
///
/// <see cref="GetCompletions"/> never throws.
/// </summary>
public sealed partial class CompletionEngine
{
    private static readonly IReadOnlyList<CompletionItemModel> None = Array.Empty<CompletionItemModel>();

    private const string BooleanTypeFullName = "System.Boolean";
    private const string FallbackXamlPrefix = "x";

    // SortText rank prefixes. The client sorts by SortText when one is set and by label
    // otherwise, so a rank in front of the label groups candidates by kind while each group stays
    // alphabetical. Attribute-name position ranks the element's own members above inherited ones,
    // then attached properties, then the x: directives, then xmlns:. Element-name position ranks
    // concrete types above property elements. Enum values use a zero-padded index instead (see
    // AttributeValues). Every other candidate leaves SortText null.
    private const string SortOwnMember = "0_";
    private const string SortInheritedMember = "1_";
    private const string SortAttached = "2_";
    private const string SortDirective = "3_";
    private const string SortXmlns = "4_";
    private const string SortElementType = "0_";
    private const string SortPropertyElement = "1_";

    // Inside a parent whose [ContentProperty] is typed as something the catalog knows,
    // the concrete types a user can actually put there keep SortElementType and everything else
    // drops to this rank - still ahead of the property elements ('z' sorts after '_', before '1'),
    // still offered, just later. The content property's own property element takes the rank
    // below, so it heads the property-element group. Ranking only; nothing is ever filtered out.
    private const string SortElementTypeNotContentAssignable = "0z_";
    private const string SortContentPropertyElement = "1_0_";
    private const string ContentPropertyDetailSuffix = " (content property)";

    private const string NamedColorDetail = "Named color";

    // Member types that complete the named colors. A member typed as the brush base, as
    // any catalog type deriving from it (SolidColorBrush), or as Color takes a color name as its
    // literal value. Both the WinUI and legacy UWP spellings, because ProjectContext's default set
    // falls back to the Windows.UI.Xaml prefix for a legacy catalog, and the brush base follows it.
    private static readonly string[] BrushBaseTypeFullNames =
    {
        "Microsoft.UI.Xaml.Media.Brush", "Windows.UI.Xaml.Media.Brush",
        // Avalonia types brush properties as the IBrush interface; Brush is the class base.
        "Avalonia.Media.IBrush", "Avalonia.Media.Brush",
    };

    private static readonly HashSet<string> ColorTypeFullNames = new(StringComparer.Ordinal)
    {
        "Windows.UI.Color", "Microsoft.UI.Color", "Avalonia.Media.Color",
    };

    // Directives that are valid on any element. x:Class is root-only and handled separately.
    private static readonly string[] UniversalDirectives = { "Name", "Key", "Uid", "Load" };

    // Avalonia's x: directives: no x:Uid/x:Load, but x:DataType (the compiled-binding scope) and
    // x:CompileBindings are on nearly every view.
    private static readonly string[] AvaloniaDirectives = { "Name", "Key", "DataType", "CompileBindings", "FieldModifier" };

    // Property types that would never be written as a property ELEMENT (<Grid.Width>42</Grid.Width>
    // is legal XAML but nobody writes it, and offering one candidate per primitive property would
    // bury the handful that matter). Enum-typed properties are excluded by the same reasoning,
    // via a catalog lookup rather than this list.
    private static readonly HashSet<string> PrimitiveTypeFullNames = new(StringComparer.Ordinal)
    {
        "System.String", "System.Boolean", "System.Char", "System.Byte", "System.SByte",
        "System.Int16", "System.UInt16", "System.Int32", "System.UInt32", "System.Int64",
        "System.UInt64", "System.Single", "System.Double", "System.Decimal", "System.Object",
    };

    private readonly ProjectContext? _project;

    /// <param name="project">The document's project context, or null when the workspace hasn't
    /// been indexed (or the document lives outside every known .csproj). A null project limits
    /// results to the XML-level directives.</param>
    public CompletionEngine(ProjectContext? project)
    {
        _project = project;
    }

    public IReadOnlyList<CompletionItemModel> GetCompletions(XamlDocument doc, int offset)
    {
        try
        {
            if (doc is null)
            {
                return None;
            }

            var context = XamlContextResolver.Resolve(doc, offset);
            int caret = Math.Clamp(offset, 0, (doc.Text ?? string.Empty).Length);

            return context.Kind switch
            {
                XamlContextKind.ElementName => ElementNames(doc, context),
                XamlContextKind.AttributeName => AttributeNames(doc, context, caret),
                XamlContextKind.AttributeValue => AttributeValues(doc, context, caret),
                XamlContextKind.ClosingTagName => ClosingTagName(doc, context, caret),
                XamlContextKind.XmlnsValue => XmlnsValues(doc),
                _ => None,
            };
        }
        catch
        {
            // A completion request is the single most frequent request an editor makes; an
            // unanticipated shape of markup must degrade to "no suggestions", never to a failed
            // request (which VS Code surfaces as an error toast) or a downed server.
            return None;
        }
    }

    // Non-abstract, non-enum types from the xmlns set of the typed prefix (the default
    // xmlns when no prefix was typed), plus property-element candidates for the parent element.
    private IReadOnlyList<CompletionItemModel> ElementNames(XamlDocument doc, XamlContext context)
    {
        if (_project is null)
        {
            return None;
        }

        // The element being typed is the best scope for the xmlns lookup (its own declarations
        // count); when recovery couldn't produce it, its parent - and failing that, the document
        // root - carries the same declarations for every case that matters.
        var scope = context.Element ?? context.Parent ?? doc.RootElement;
        if (scope is null)
        {
            return None;
        }

        string typedPrefix = context.ElementPrefix ?? string.Empty;
        string? uri = doc.GetNamespaces(scope).UriFor(typedPrefix);
        if (uri is null)
        {
            return None;
        }

        // A prefix bound to a URI this tool doesn't know - a designer vocabulary, a
        // third-party schema - must not go through ProjectContext, which would map it onto the
        // WinUI default set and offer the whole control library behind "d:". Diagnostics already
        // skip such a namespace; completion answers it the same way.
        if (!UnoNamespaces.IsKnownXamlNamespaceUri(uri))
        {
            return None;
        }

        // Neither of these URIs names a set of object elements, but ProjectContext resolves BOTH to
        // the WinUI default type set - they name no explicit CLR namespace, so they take the same
        // branch as the presentation URI. Left alone, "<x:" and "<mc:" would each offer the entire
        // control library, every entry of it unusable behind that prefix. Ruled: markup-compat
        // offers nothing, and the XAML namespace offers its actual object elements - the primitives.
        if (uri == UnoNamespaces.MarkupCompat)
        {
            return None;
        }

        if (uri == UnoNamespaces.Xaml)
        {
            return XamlPrimitiveElements(typedPrefix);
        }

        var items = new List<CompletionItemModel>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        var candidates = new List<XamlTypeInfo>();
        foreach (var type in _project.ResolveXmlNamespace(uri))
        {
            // Enum types are excluded alongside abstract ones. XAML does technically allow an enum
            // as an object element, but nobody writes one, and the real WinUI namespace set carries
            // several hundred of them - offering all of those buries the types a user is actually
            // reaching for. Silence over noise (their VALUES still complete in attribute-value
            // position, which is where an enum is ever typed). This is deliberately narrower
            // than "non-abstract types".
            if (type.IsAbstract || type.IsEnum || !seen.Add(type.Name))
            {
                continue;
            }

            candidates.Add(type);
        }

        // The parent's [ContentProperty] is the one piece of metadata that says what a
        // child element is likely to BE. Resolved once here and shared with the property-element
        // pass below, which needs the same parent type.
        var parentType = context.Parent is { } parent ? ResolveElementType(doc, parent) : null;
        string? contentProperty = parentType is not null && _project.Assemblies is { } catalog
            ? catalog.ContentPropertyOf(parentType)
            : null;
        var contentAssignable = ContentAssignableCandidates(parentType, contentProperty, candidates);

        foreach (var type in candidates)
        {
            // The label stays bare - the prefix is already on screen and repeating it in every row
            // is noise - but the inserted and filtered text carry it. See CompletionItemModel's
            // note on FilterText for why the bare spelling alone is not enough.
            string spelling = Qualify(typedPrefix, type.Name);
            string rank = contentAssignable is null || contentAssignable.Contains(type)
                ? SortElementType
                : SortElementTypeNotContentAssignable;
            items.Add(new CompletionItemModel(
                type.Name, CompletionItemModelKind.Element, spelling, type.FullName, type.DocSummary,
                typedPrefix.Length > 0 ? spelling : null,
                rank + type.Name));
        }

        AddPropertyElements(context, typedPrefix, parentType, contentProperty, items, seen);

        return items;
    }

    /// <summary>
    /// The subset of <paramref name="candidates"/> that can be assigned to the parent's
    /// content property - the property's type itself, or any candidate whose class chain reaches
    /// it (<see cref="MetadataCatalog.DerivesFrom"/>) - or null when the ranking should not apply
    /// at all, which the caller reads as "every candidate keeps the plain type rank".
    ///
    /// Null comes back when there is no parent, no resolvable parent type, no content property,
    /// no catalog, or a content property whose type the catalog cannot resolve (a source member's
    /// verbatim type text, a generic or external collection, System.Object - ContentControl's
    /// "Content" says nothing about what goes inside it). It ALSO comes back null when no
    /// candidate strictly derives from the content type. That last clause is deliberate: the
    /// most common XAML parent of all, a Panel, has a content property typed as
    /// UIElementCollection, and the only candidate "assignable" to that is UIElementCollection
    /// itself - which nobody writes as a child. Promoting it above every real control would be a
    /// worse ordering than no ordering. A type nothing derives from tells the ranking nothing
    /// useful about children, so the ranking stays neutral; the equality case is honoured only
    /// once at least one real subtype is in the list (Border's UIElement, with UIElement concrete).
    /// </summary>
    private HashSet<XamlTypeInfo>? ContentAssignableCandidates(
        XamlTypeInfo? parentType,
        string? contentProperty,
        List<XamlTypeInfo> candidates)
    {
        if (parentType is null || contentProperty is null || _project?.Assemblies is not { } catalog)
        {
            return null;
        }

        var member = MembersOf(parentType).FirstOrDefault(m => m.Name == contentProperty && !m.IsEvent && !m.IsAttached);
        if (member is null || catalog.GetType(member.TypeFullName) is not { } contentType)
        {
            return null;
        }

        var assignable = new HashSet<XamlTypeInfo>();
        bool anyDerived = false;
        foreach (var candidate in candidates)
        {
            if (catalog.DerivesFrom(candidate, contentType.FullName))
            {
                anyDerived = true;
                assignable.Add(candidate);
            }
            else if (candidate.FullName == contentType.FullName)
            {
                assignable.Add(candidate);
            }
        }

        return anyDerived ? assignable : null;
    }

    /// <summary>
    /// After "&lt;/", exactly one candidate: the tag that closes the innermost element still
    /// waiting for an end tag. Needs no project and no metadata - it is a pure tree question - so
    /// unlike every other arm this one answers even with a null <c>_project</c>.
    ///
    /// The label is the element's qualified name as the document spells it ("Grid",
    /// "controls:Badge"); the inserted text appends the '&gt;', so accepting at "&lt;/|" yields
    /// "&lt;/Grid&gt;" in one keystroke. VS Code replaces its current word with the inserted text,
    /// and '&lt;' and '/' are not word characters, so the replacement covers only the partially
    /// typed name - including a prefixed one, since the client's wordPattern counts ':' as a word
    /// character and the label carries the prefix too.
    /// </summary>
    private static IReadOnlyList<CompletionItemModel> ClosingTagName(XamlDocument doc, XamlContext context, int caret)
    {
        var element = NearestUnclosedElement(context.Element ?? doc.FindElementAt(caret));
        string name = element?.Name ?? string.Empty;
        if (name.Length == 0)
        {
            return None;
        }

        return new[]
        {
            new CompletionItemModel(name, CompletionItemModelKind.Element, name + ">", "Closing tag"),
        };
    }

    /// <summary>
    /// The nearest element at or above <paramref name="start"/> that is still waiting for its end
    /// tag - the one a "&lt;/" is being typed for.
    ///
    /// "Waiting" is the same comparison <c>WellFormednessAnalyzer.CheckEndTag</c> makes: the end
    /// tag's name differs from the start tag's. A width test alone is not enough, because
    /// Microsoft.Language.Xml's recovery does not always hand the bare "&lt;/" to the innermost
    /// element. In "&lt;Grid&gt;&lt;StackPanel&gt;&lt;TextBlock /&gt;&lt;/" it attaches a
    /// two-character, empty-NAMED end tag to StackPanel and gives Grid the zero-width synthetic
    /// one, so a width test walks straight past the element the user is actually closing. The name
    /// comparison catches both shapes, and catches the half-typed "&lt;/Gr" (end name "Gr", start
    /// name "Grid") that a width test also misses.
    ///
    /// Returns null - and so completes nothing - when every ancestor's end tag already matches.
    /// This is deliberately narrower than "fall back to the deepest element containing
    /// the offset": inside an end tag that is already complete and correct ("&lt;/Grid |&gt;")
    /// that fallback would re-offer the name that is already written, which is noise, and silence
    /// over noise is this engine's governing rule.
    /// </summary>
    private static IXmlElementSyntax? NearestUnclosedElement(IXmlElementSyntax? start)
    {
        for (IXmlElementSyntax? current = start; current is not null; current = current.Parent)
        {
            if (current is not XmlElementSyntax paired)
            {
                continue; // self-closing: it has no end tag to complete
            }

            string startName = paired.StartTag?.Name ?? paired.Name ?? string.Empty;
            string endName = paired.EndTag?.Name ?? string.Empty;
            if (!string.Equals(startName, endName, StringComparison.Ordinal))
            {
                return current;
            }
        }

        return null;
    }

    // The XAML namespace's object elements are a small fixed set of primitives, not the
    // control library. A static table, because these are language built-ins - they exist whether or
    // not any assembly was ever resolved.
    private static readonly (string Name, string ClrTypeFullName)[] XamlPrimitives =
    {
        ("String", "System.String"),
        ("Double", "System.Double"),
        ("Boolean", "System.Boolean"),
        ("Int32", "System.Int32"),
        ("Object", "System.Object"),
    };

    private static IReadOnlyList<CompletionItemModel> XamlPrimitiveElements(string typedPrefix)
    {
        var items = new List<CompletionItemModel>(XamlPrimitives.Length);

        foreach (var (name, clrTypeFullName) in XamlPrimitives)
        {
            // Unlike a control type, a XAML primitive IS its prefixed spelling - people call it
            // "x:String", not "String" - so here the prefix stays in the label too.
            string spelling = Qualify(typedPrefix, name);
            items.Add(new CompletionItemModel(
                spelling, CompletionItemModelKind.Element, spelling, clrTypeFullName, null,
                typedPrefix.Length > 0 ? spelling : null));
        }

        return items;
    }

    /// <summary>
    /// "&lt;Grid&gt;&lt;Grid.RowDefinitions&gt;" - a property element names a member of its PARENT's
    /// type, so it is spelled with the parent's own prefix, not with whatever the surrounding
    /// default namespace happens to be. Inside "&lt;controls:Badge&gt;" the candidate is therefore
    /// "controls:Badge.Label"; emitting a bare "Badge.Label" would offer a spelling that this
    /// engine's own resolver rejects, since source types are only reachable behind their "using:"
    /// prefix. Offered only when the prefix the user has typed is compatible with the parent's.
    ///
    /// <paramref name="parentType"/> is the parent element's resolved type (null when
    /// it doesn't resolve) and <paramref name="contentProperty"/> its [ContentProperty] name, both
    /// resolved once by the caller. The content property's own element ("Grid.Children",
    /// "Border.Child") is the one a user reaches for most, so it heads the property-element group
    /// and its detail says why; every other member keeps the usual rank.
    /// </summary>
    private void AddPropertyElements(
        XamlContext context,
        string typedPrefix,
        XamlTypeInfo? parentType,
        string? contentProperty,
        List<CompletionItemModel> items,
        HashSet<string> seen)
    {
        if (context.Parent is not { } parent || parentType is null)
        {
            return;
        }

        string ownerPrefix = parent.NameNode?.Prefix ?? string.Empty;
        if (typedPrefix.Length > 0 && typedPrefix != ownerPrefix)
        {
            return; // the user is asking for a different namespace than the parent's
        }

        foreach (var member in MembersOf(parentType))
        {
            if (member.IsEvent || member.IsAttached || IsPrimitiveOrEnum(member.TypeFullName))
            {
                continue;
            }

            string label = Qualify(ownerPrefix, parentType.Name + "." + member.Name);
            if (!seen.Add(label))
            {
                continue;
            }

            bool isContentProperty = contentProperty is not null && member.Name == contentProperty;
            items.Add(new CompletionItemModel(
                label,
                CompletionItemModelKind.Property,
                label,
                isContentProperty ? member.TypeFullName + ContentPropertyDetailSuffix : member.TypeFullName,
                member.DocSummary,
                typedPrefix.Length > 0 ? label : null,
                (isContentProperty ? SortContentPropertyElement : SortPropertyElement) + label));
        }
    }

    // Instance properties and events of the resolved element type, every reachable
    // attached property as "prefix:Owner.Name", and the x: directives + xmlns.
    private IReadOnlyList<CompletionItemModel> AttributeNames(XamlDocument doc, XamlContext context, int caret)
    {
        var element = context.Element;
        var namespaces = element is not null ? doc.GetNamespaces(element) : null;
        string xamlPrefix = XamlDirectivePrefix(namespaces);

        // An element whose own prefix is bound to a URI this tool doesn't know is
        // outside anything the catalog can describe, and completion says nothing about it at all -
        // not even the universal directives - matching the diagnostics side, which skips such a
        // subtree whole. An UNDECLARED prefix is a different case and keeps the unresolvable-type
        // treatment below (directives and attached properties, no members).
        if (element is not null && namespaces is not null && IsBoundToUnknownUri(element, namespaces))
        {
            return None;
        }

        var items = new List<CompletionItemModel>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        void Add(CompletionItemModel item)
        {
            // MetadataCatalog.AllMembers dedupes by name, but a source-derived type's Members list
            // can repeat a name (indexer overloads, partial-class merges), so dedupe here too.
            if (seen.Add(item.Label))
            {
                items.Add(item);
            }
        }

        if (_project is not null && element is not null && ResolveElementType(doc, element) is { } type)
        {
            // Own vs inherited: AllMembers hands back the nearest declaration of each name, so a
            // name that appears in the type's own declared list is by definition the one offered.
            var declaredNames = new HashSet<string>(type.Members.Select(m => m.Name), StringComparer.Ordinal);

            foreach (var member in MembersOf(type))
            {
                if (member.IsAttached)
                {
                    continue; // offered below, in "Owner.Name" form, which is how XAML spells them
                }

                string rank = declaredNames.Contains(member.Name) ? SortOwnMember : SortInheritedMember;
                Add(new CompletionItemModel(
                    member.Name,
                    member.IsEvent ? CompletionItemModelKind.Event : CompletionItemModelKind.Property,
                    member.Name,
                    member.TypeFullName,
                    member.DocSummary,
                    SortText: rank + member.Name));
            }
        }

        // An attached property is only usable if the document binds a prefix that reaches its owner
        // type, and it has to be SPELLED with that prefix. "Grid.Row" works unqualified because the
        // default xmlns reaches Grid; a source-declared "Badge.Pulse" does not - Badge is reachable
        // only behind "using:Mini.App.Controls", so the offered spelling is "controls:Badge.Pulse".
        // Owners no bound prefix reaches are skipped rather than offered in a spelling that would
        // not resolve.
        var prefixIndex = _project is not null && namespaces is not null
            ? XmlnsPrefixIndex.Build(_project, namespaces)
            : null;

        if (prefixIndex is not null && _project?.Assemblies is { } catalog)
        {
            foreach (var (owner, member) in catalog.AttachedProperties())
            {
                if (prefixIndex.PrefixFor(owner.ClrNamespace, owner.FullName) is not { } ownerPrefix)
                {
                    continue;
                }

                string label = Qualify(ownerPrefix, owner.Name + "." + member.Name);
                Add(new CompletionItemModel(
                    label, CompletionItemModelKind.AttachedProperty, label, member.TypeFullName, member.DocSummary,
                    SortText: SortAttached + label));
            }
        }

        // Attached properties declared by the project's OWN source (a DependencyProperty.
        // RegisterAttached call in a .cs file) never reach the catalog - the catalog only ever holds
        // compiled assembly types - so they have to be unioned in from the source index, or a custom
        // control's own attached property would be the one thing completion couldn't offer. Works
        // with no restore too, since SourceIndex needs no assemblies.
        if (prefixIndex is not null && _project is not null)
        {
            foreach (var (ownerFullName, member) in SourceAttachedProperties(_project))
            {
                if (prefixIndex.PrefixFor(NamespaceOf(ownerFullName), ownerFullName) is not { } ownerPrefix)
                {
                    continue;
                }

                string label = Qualify(ownerPrefix, SimpleName(ownerFullName) + "." + member.Name);
                Add(new CompletionItemModel(
                    label, CompletionItemModelKind.AttachedProperty, label, member.TypeText,
                    SortText: SortAttached + label));
            }
        }

        foreach (var directive in XamlDialects.Of(doc) == XamlDialect.Avalonia ? AvaloniaDirectives : UniversalDirectives)
        {
            string label = xamlPrefix + ":" + directive;
            Add(new CompletionItemModel(
                label, CompletionItemModelKind.Property, label, "XAML directive", SortText: SortDirective + label));
        }

        if (element is not null && IsRootElement(doc, element))
        {
            string label = xamlPrefix + ":Class";
            Add(new CompletionItemModel(
                label, CompletionItemModelKind.Property, label, "XAML directive", SortText: SortDirective + label));
        }

        Add(new CompletionItemModel(
            "xmlns:", CompletionItemModelKind.Namespace, "xmlns:", "XML namespace declaration",
            SortText: SortXmlns + "xmlns:"));

        // Labels are now the document's own spelling ("controls:Badge.Pulse"), which is exactly what
        // XmlAttributeSyntax.Name reports, so duplicate suppression compares like with like.
        var alreadyPresent = AttributeNamesAlreadyOnElement(element, caret);
        return alreadyPresent.Count == 0
            ? items
            : items.Where(item => !alreadyPresent.Contains(item.Label)).ToList();
    }

    // Enum-typed attributes complete their members, bool-typed ones True|False.
    // Markup-extension internals - resource keys, extension/member names,
    // Mode values, and x:Bind paths - are a separate pass, dispatched to
    // CompletionEngine.MarkupExtensions.cs via MarkupExtensionCompletions.
    private IReadOnlyList<CompletionItemModel> AttributeValues(XamlDocument doc, XamlContext context, int caret)
    {
        if (_project is null)
        {
            return None;
        }

        if (context.MarkupExtension is { } markupExtension)
        {
            return MarkupExtensionCompletions(doc, markupExtension, caret);
        }

        if (context.AttributeName is not { } attributeName || context.Element is not { } element)
        {
            return None;
        }

        var member = ResolveAttributeMember(doc, element, attributeName);
        if (member is null)
        {
            return None;
        }

        if (member.TypeFullName == BooleanTypeFullName)
        {
            return new[]
            {
                new CompletionItemModel("True", CompletionItemModelKind.EnumValue, "True", BooleanTypeFullName),
                new CompletionItemModel("False", CompletionItemModelKind.EnumValue, "False", BooleanTypeFullName),
            };
        }

        // A Brush- or Color-typed member takes a named color as its literal value. Only
        // for a literal: inside a markup extension the extension's own completions apply (handled
        // above), and past one's closing brace there is nothing to add to "{StaticResource X}".
        if (IsBrushOrColorType(member.TypeFullName))
        {
            return (context.ValueTextBeforeCursor ?? string.Empty).StartsWith('{') ? None : NamedColorItems;
        }

        // MetadataCatalog.ResolveEnumType is the one enum resolver the diagnostics, semantic-token
        // and completion paths share, so a member the analyzer validates as an
        // enum is exactly one this engine offers values for. It also handles the SOURCE-declared
        // member whose TypeFullName is verbatim syntactic text ("Visibility", "Visibility?") -
        // unqualified names resolve against the WinUI/UWP enums, a qualified name the catalog
        // doesn't know ("Probe.Models.Visibility", "Mini.App.Controls.Badge") stays null, and
        // silence is still the correct answer there.
        var memberType = _project.Assemblies?.ResolveEnumType(member.TypeFullName);
        if (memberType is null)
        {
            return None;
        }

        // WinUI enum order is meaningful (Visibility: Visible, Collapsed; Orientation:
        // Vertical, Horizontal), and the extractor preserves it, so the sort text pins DECLARATION
        // order with a zero-padded index - two digits minimum, wider when an enum needs it - rather
        // than letting the client alphabetize.
        var values = memberType.EnumValues;
        int width = Math.Max(2, values.Count.ToString(CultureInfo.InvariantCulture).Length);
        return values
            .Select((value, index) => new CompletionItemModel(
                value, CompletionItemModelKind.EnumValue, value, memberType.FullName,
                SortText: index.ToString(CultureInfo.InvariantCulture).PadLeft(width, '0') + "_" + value))
            .ToList();
    }

    // The brush base itself, a catalog type whose class chain reaches it, or Color.
    private bool IsBrushOrColorType(string typeFullName)
    {
        if (ColorTypeFullNames.Contains(typeFullName) || BrushBaseTypeFullNames.Contains(typeFullName))
        {
            return true;
        }

        if (_project?.Assemblies is not { } catalog || catalog.GetType(typeFullName) is not { } type)
        {
            return false;
        }

        return BrushBaseTypeFullNames.Any(brush => catalog.DerivesFrom(type, brush));
    }

    /// <summary>
    /// The member an attribute name refers to: an attached property when the name has a dot
    /// ("Grid.Row" - resolved through the owner type named before the dot), otherwise an instance
    /// member of the element's own type. Prefixed names only resolve in the attached form; a bare
    /// "x:Name" or "mc:Ignorable" is a directive, not a member, and returns null.
    /// </summary>
    private XamlMemberInfo? ResolveAttributeMember(XamlDocument doc, IXmlElementSyntax element, string attributeName)
    {
        string prefix = string.Empty;
        string localName = attributeName;

        int colon = attributeName.IndexOf(':');
        if (colon >= 0)
        {
            prefix = attributeName[..colon];
            localName = attributeName[(colon + 1)..];
        }

        if (_project is null)
        {
            return null;
        }

        var namespaces = doc.GetNamespaces(element);
        string? uri = namespaces.UriFor(prefix);
        if (uri is null || uri == UnoNamespaces.Xaml || uri == UnoNamespaces.MarkupCompat ||
            !UnoNamespaces.IsKnownXamlNamespaceUri(uri))
        {
            // The last clause: "tk:Grid.Row" behind an unknown URI must not resolve
            // through the WinUI default set any more than "<tk:Grid>" does.
            return null;
        }

        int dot = localName.LastIndexOf('.');
        if (dot > 0)
        {
            string ownerName = localName[..dot];
            string propertyName = localName[(dot + 1)..];

            var owner = _project.ResolveXmlNamespace(uri).FirstOrDefault(t => t.Name == ownerName);
            return owner is null
                ? null
                : MembersOf(owner).FirstOrDefault(m => m.Name == propertyName && (m.IsAttached || m.IsAlsoAttached));
        }

        if (prefix.Length > 0)
        {
            return null;
        }

        var type = ResolveElementType(doc, element);
        return type is null
            ? null
            : MembersOf(type).FirstOrDefault(m => m.Name == localName && !m.IsEvent);
    }

    /// <summary>
    /// The element's prefix -&gt; xmlns URI (from the document's own declarations) -&gt;
    /// <see cref="ProjectContext.ResolveXmlNamespace"/>, which applies
    /// <see cref="UnoNamespaces.ClrNamespacesFrom"/> and falls back to the WinUI default set for a
    /// URI that names no CLR namespace. That fallback is what makes an Uno conditional prefix
    /// (<c>xmlns:android="http://uno.ui/android"</c>) resolve to exactly the same types as the
    /// unprefixed default namespace. An unknown prefix or unknown type resolves to null, and every
    /// caller turns that into an empty list.
    /// </summary>
    private XamlTypeInfo? ResolveElementType(XamlDocument doc, IXmlElementSyntax element)
    {
        if (_project is null)
        {
            return null;
        }

        var nameNode = element.NameNode;
        string prefix = nameNode?.Prefix ?? string.Empty;
        string localName = nameNode?.LocalName ?? string.Empty;

        // A property element ("Grid.RowDefinitions") names a member, not a type.
        if (localName.Length == 0 || localName.Contains('.'))
        {
            return null;
        }

        string? uri = doc.GetNamespaces(element).UriFor(prefix);
        if (uri is null || !UnoNamespaces.IsKnownXamlNamespaceUri(uri))
        {
            // An unknown URI is never resolved through ProjectContext's
            // default-set fallback, so "<tk:TextBlock>" stops borrowing WinUI's TextBlock.
            return null;
        }

        return _project.ResolveXmlNamespace(uri).FirstOrDefault(t => t.Name == localName);
    }

    /// <summary>True when the element's own prefix is bound, in scope, to a URI this tool doesn't
    /// know (<see cref="UnoNamespaces.IsKnownXamlNamespaceUri"/>). An undeclared prefix is NOT
    /// this case - it has no URI at all.</summary>
    private static bool IsBoundToUnknownUri(IXmlElementSyntax element, XamlNamespaces namespaces) =>
        namespaces.UriFor(element.NameNode?.Prefix ?? string.Empty) is { } uri &&
        !UnoNamespaces.IsKnownXamlNamespaceUri(uri);

    /// <summary>Every attached property declared by a source type visible to this project - own
    /// project first, then its <c>&lt;ProjectReference&gt;</c> closure - paired with its
    /// declaring type's full name (the caller needs both halves: the namespace to find a bound
    /// prefix, the simple name to spell the property). Widened from <c>project.Sources.All()</c> so
    /// a referenced library's attached DP (e.g. <c>lib:Gauge.Pulse</c>) is offered from the
    /// referencing project's XAML too.</summary>
    private static IEnumerable<(string OwnerFullName, SourceMemberInfo Member)> SourceAttachedProperties(
        ProjectContext project)
    {
        foreach (var sourceType in project.AllVisibleSourceTypes())
        {
            foreach (var attached in sourceType.AttachedDps)
            {
                yield return (sourceType.FullName, attached);
            }
        }
    }

    private static string Qualify(string prefix, string name) =>
        prefix.Length > 0 ? prefix + ":" + name : name;

    private static string SimpleName(string fullName)
    {
        int lastDot = fullName.LastIndexOf('.');
        return lastDot < 0 ? fullName : fullName[(lastDot + 1)..];
    }

    private static string NamespaceOf(string fullName)
    {
        int lastDot = fullName.LastIndexOf('.');
        return lastDot < 0 ? string.Empty : fullName[..lastDot];
    }

    /// <summary>
    /// Reverse map from a type back to the xmlns prefix THIS document binds it under - the prefix an
    /// attached property has to be spelled with for it to resolve. Built once per request.
    ///
    /// Two lookups, because xmlns URIs come in two shapes. A "using:"/"clr-namespace:"/"#using:" URI
    /// names its CLR namespaces outright, so a namespace-keyed map covers it. The bare presentation
    /// (and Uno-conditional) URIs name no namespace at all and resolve to the WinUI default type
    /// SET, so the only way to know whether a type belongs to one is to ask ProjectContext for the
    /// set and index it by full name. The XAML and markup-compatibility URIs are excluded from that
    /// second pass: ProjectContext resolves them to that same default set, but binding "Grid.Row" to
    /// "x:" or "mc:" would be nonsense. So is any URI this tool doesn't know: a
    /// designer "d:" must never become the prefix "Grid.Row" is spelled with.
    ///
    /// Prefixes fold in ordinal order, first one wins - deterministic, and it prefers the default
    /// (empty) prefix, which sorts first, so "Grid.Row" stays unqualified.
    /// </summary>
    private sealed class XmlnsPrefixIndex
    {
        private readonly Dictionary<string, string> _byClrNamespace;
        private readonly Dictionary<string, string> _byTypeFullName;

        private XmlnsPrefixIndex(Dictionary<string, string> byClrNamespace, Dictionary<string, string> byTypeFullName)
        {
            _byClrNamespace = byClrNamespace;
            _byTypeFullName = byTypeFullName;
        }

        public static XmlnsPrefixIndex Build(ProjectContext project, XamlNamespaces namespaces)
        {
            var byClrNamespace = new Dictionary<string, string>(StringComparer.Ordinal);
            var byTypeFullName = new Dictionary<string, string>(StringComparer.Ordinal);

            foreach (var pair in namespaces.PrefixToUri.OrderBy(p => p.Key, StringComparer.Ordinal))
            {
                var clrNamespaces = UnoNamespaces.ClrNamespacesFrom(pair.Value);
                if (clrNamespaces.Count > 0)
                {
                    foreach (var clrNamespace in clrNamespaces)
                    {
                        byClrNamespace.TryAdd(clrNamespace, pair.Key);
                    }
                }
                else if (pair.Value != UnoNamespaces.Xaml && pair.Value != UnoNamespaces.MarkupCompat &&
                         UnoNamespaces.IsKnownXamlNamespaceUri(pair.Value))
                {
                    foreach (var type in project.ResolveXmlNamespace(pair.Value))
                    {
                        byTypeFullName.TryAdd(type.FullName, pair.Key);
                    }
                }
            }

            return new XmlnsPrefixIndex(byClrNamespace, byTypeFullName);
        }

        /// <summary>The prefix this owner must be spelled with ("" for the default namespace), or
        /// null when no bound prefix reaches it - in which case the attached property is not usable
        /// in this document and must not be offered at all.</summary>
        public string? PrefixFor(string clrNamespace, string typeFullName)
        {
            if (_byClrNamespace.TryGetValue(clrNamespace, out var byNamespace))
            {
                return byNamespace;
            }

            return _byTypeFullName.TryGetValue(typeFullName, out var byType) ? byType : null;
        }
    }

    /// <summary>Declared + inherited members when a catalog is loaded; declared members only when
    /// it isn't (a source-derived type has no catalog base chain to walk anyway, so this keeps
    /// custom-control completion working before the first restore).</summary>
    private IEnumerable<XamlMemberInfo> MembersOf(XamlTypeInfo type) =>
        _project?.Assemblies is { } catalog ? catalog.AllMembers(type) : type.Members;

    // Same shared resolver as AttributeValues, for the same reason: a member this engine completes
    // enum VALUES for must not also be offered as a property ELEMENT.
    private bool IsPrimitiveOrEnum(string typeFullName) =>
        PrimitiveTypeFullNames.Contains(typeFullName) ||
        _project?.Assemblies?.ResolveEnumType(typeFullName) is not null;

    // The 141 named colors of Microsoft.UI.Colors (the X11/CSS/WPF set plus Transparent),
    // alphabetical. A static table rather than a catalog lookup: Colors is a static class of
    // static properties, which AssemblyExtractor deliberately does not record as members, and the
    // set is fixed by the platform - it exists whether or not an assembly was ever resolved.
    private static readonly string[] NamedColors =
    {
        "AliceBlue", "AntiqueWhite", "Aqua", "Aquamarine", "Azure", "Beige", "Bisque", "Black",
        "BlanchedAlmond", "Blue", "BlueViolet", "Brown", "BurlyWood", "CadetBlue", "Chartreuse",
        "Chocolate", "Coral", "CornflowerBlue", "Cornsilk", "Crimson", "Cyan", "DarkBlue", "DarkCyan",
        "DarkGoldenrod", "DarkGray", "DarkGreen", "DarkKhaki", "DarkMagenta", "DarkOliveGreen",
        "DarkOrange", "DarkOrchid", "DarkRed", "DarkSalmon", "DarkSeaGreen", "DarkSlateBlue",
        "DarkSlateGray", "DarkTurquoise", "DarkViolet", "DeepPink", "DeepSkyBlue", "DimGray",
        "DodgerBlue", "Firebrick", "FloralWhite", "ForestGreen", "Fuchsia", "Gainsboro", "GhostWhite",
        "Gold", "Goldenrod", "Gray", "Green", "GreenYellow", "Honeydew", "HotPink", "IndianRed",
        "Indigo", "Ivory", "Khaki", "Lavender", "LavenderBlush", "LawnGreen", "LemonChiffon",
        "LightBlue", "LightCoral", "LightCyan", "LightGoldenrodYellow", "LightGray", "LightGreen",
        "LightPink", "LightSalmon", "LightSeaGreen", "LightSkyBlue", "LightSlateGray",
        "LightSteelBlue", "LightYellow", "Lime", "LimeGreen", "Linen", "Magenta", "Maroon",
        "MediumAquamarine", "MediumBlue", "MediumOrchid", "MediumPurple", "MediumSeaGreen",
        "MediumSlateBlue", "MediumSpringGreen", "MediumTurquoise", "MediumVioletRed", "MidnightBlue",
        "MintCream", "MistyRose", "Moccasin", "NavajoWhite", "Navy", "OldLace", "Olive", "OliveDrab",
        "Orange", "OrangeRed", "Orchid", "PaleGoldenrod", "PaleGreen", "PaleTurquoise",
        "PaleVioletRed", "PapayaWhip", "PeachPuff", "Peru", "Pink", "Plum", "PowderBlue", "Purple",
        "Red", "RosyBrown", "RoyalBlue", "SaddleBrown", "Salmon", "SandyBrown", "SeaGreen",
        "SeaShell", "Sienna", "Silver", "SkyBlue", "SlateBlue", "SlateGray", "Snow", "SpringGreen",
        "SteelBlue", "Tan", "Teal", "Thistle", "Tomato", "Transparent", "Turquoise", "Violet",
        "Wheat", "White", "WhiteSmoke", "Yellow", "YellowGreen",
    };

    // Built once: the items are immutable records, and the list is the same for every request.
    // Declared AFTER NamedColors - static initializers run in textual order. No SortText: the
    // table is already alphabetical, which is the order anyone scanning for a color expects.
    private static readonly IReadOnlyList<CompletionItemModel> NamedColorItems = NamedColors
        .Select(color => new CompletionItemModel(color, CompletionItemModelKind.EnumValue, color, NamedColorDetail))
        .ToArray();

    /// <summary>
    /// Attribute names already written on this element, so the same one isn't offered twice. The
    /// attribute whose NAME the caret is currently inside is excluded: half-typed "Tex" parses as
    /// an attribute named "Tex", and treating that as "already present" would be harmless, but the
    /// caret sitting at the end of a fully-typed "Text" must not suppress "Text" itself.
    /// </summary>
    private static HashSet<string> AttributeNamesAlreadyOnElement(IXmlElementSyntax? element, int caret)
    {
        var result = new HashSet<string>(StringComparer.Ordinal);
        if (element is null)
        {
            return result;
        }

        foreach (var attribute in element.Attributes)
        {
            var nameNode = attribute.NameNode;
            if (nameNode is not null && nameNode.Span.Start <= caret && caret <= nameNode.Span.End)
            {
                continue; // the one being typed right now
            }

            if (attribute.Name is { Length: > 0 } name)
            {
                result.Add(name);
            }
        }

        return result;
    }

    // The prefix bound to the XAML namespace in scope - conventionally "x", but a document is free
    // to bind it to anything, and the completion must match what THIS document declares. Falls
    // back to "x" when nothing is bound (a bare snippet with no xmlns block).
    private static string XamlDirectivePrefix(XamlNamespaces? namespaces)
    {
        if (namespaces is null)
        {
            return FallbackXamlPrefix;
        }

        if (namespaces.PrefixToUri.TryGetValue(FallbackXamlPrefix, out var conventional) &&
            conventional == UnoNamespaces.Xaml)
        {
            return FallbackXamlPrefix;
        }

        // Ordinal ordering keeps the choice deterministic if a document binds two prefixes to it.
        return namespaces.PrefixToUri
                   .Where(pair => pair.Key.Length > 0 && pair.Value == UnoNamespaces.Xaml)
                   .OrderBy(pair => pair.Key, StringComparer.Ordinal)
                   .Select(pair => pair.Key)
                   .FirstOrDefault()
               ?? FallbackXamlPrefix;
    }

    // Compared by span rather than by reference: RootElement is recomputed from the tree on each
    // access, so reference equality isn't guaranteed to hold across two calls.
    private static bool IsRootElement(XamlDocument doc, IXmlElementSyntax element)
    {
        if (doc.RootElement is not { } root || root.AsNode is not { } rootNode || element.AsNode is not { } node)
        {
            return false;
        }

        return rootNode.Span.Start == node.Span.Start && rootNode.Span.End == node.Span.End;
    }
}
