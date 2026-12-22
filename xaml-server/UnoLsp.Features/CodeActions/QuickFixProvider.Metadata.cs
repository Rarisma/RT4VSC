using Microsoft.Language.Xml;
using UnoLsp.Features.Diagnostics;
using UnoLsp.Metadata;
using UnoLsp.Parsing;

namespace UnoLsp.Features.CodeActions;

/// <summary>
/// The half of <see cref="QuickFixProvider"/> that needs the project's resolved metadata: the
/// "did you mean ...?" suggestions for an unknown property (<c>UNO0102</c>) and an invalid enum
/// literal (<c>UNO0103</c>).
///
/// Both re-resolve the SAME member <see cref="MetadataAnalyzer"/> resolved when it raised the
/// diagnostic, rather than trying to read the answer back out of the message text. The resolution
/// here is a narrowed version of the analyzer's: it starts from the one attribute the diagnostic
/// points at instead of walking the whole tree, and it can skip every "is this judgeable at all?"
/// gate the analyzer applies, because the diagnostic having been raised is proof those gates
/// already held for this attribute.
/// </summary>
public static partial class QuickFixProvider
{
    // ---- UNO0103: an invalid enum literal ------------------------------------------------------

    /// <summary>
    /// Offers the closest member(s) of the property's enum type. The edit rewrites only the
    /// OFFENDING literal, not the whole attribute value: WinUI has flags enums
    /// (<c>ManipulationModes="TranslateX,TranslateY"</c>) and the analyzer reports the first part
    /// that isn't a member, so replacing the whole value would silently drop the parts that were
    /// already correct.
    /// </summary>
    private static void AddEnumSuggestions(
        XamlDocument doc, ProjectContext? project, XamlDiagnostic diagnostic, List<QuickFix> fixes)
    {
        if (project?.Assemblies is not { } catalog ||
            FindAttribute(doc, diagnostic.Span) is not { } located ||
            ResolveMember(doc, project, catalog, located.Element, located.Attribute) is not { } member ||
            catalog.ResolveEnumType(member.TypeFullName) is not { } enumType ||
            located.Attribute.ValueNode?.StartQuoteToken is not { } openingQuote)
        {
            return;
        }

        string value = located.Attribute.Value ?? string.Empty;
        int contentStart = openingQuote.Span.End;

        // The same comma walk CheckEnumValue does, tracking each part's offset so the failing one
        // can be replaced in place.
        int partStart = 0;
        foreach (var part in value.Split(','))
        {
            string literal = part.Trim();
            if (literal.Length == 0)
            {
                return;
            }

            if (!enumType.EnumValues.Contains(literal, StringComparer.Ordinal) && !long.TryParse(literal, out _))
            {
                int literalStart = partStart + part.IndexOf(literal, StringComparison.Ordinal);
                foreach (var (name, preferred) in Rank(enumType.EnumValues, literal))
                {
                    Add(
                        fixes,
                        $"Change to '{name}'",
                        "UNO0103",
                        new TextChange(new Span(contentStart + literalStart, literal.Length), name),
                        preferred);
                }

                return; // one diagnostic per attribute, so one set of suggestions
            }

            partStart += part.Length + 1; // + the comma
        }
    }

    // ---- UNO0102: an unknown property ----------------------------------------------------------

    /// <summary>
    /// Offers the closest name from the union of the element's own members (declared + inherited,
    /// or <see cref="ProjectContext.EffectiveMembersOf"/>'s walk for a source-only control) and
    /// every attached property in the catalog, spelled the way XAML spells one:
    /// <c>Owner.Name</c>. Both forms are in one candidate pool because the mistake being repaired
    /// is a typo, and a typo doesn't know which form it was aiming at.
    ///
    /// Only the LOCAL NAME is rewritten, so <c>android:Grid.Roww</c> keeps its platform prefix.
    /// </summary>
    private static void AddMemberSuggestions(
        XamlDocument doc, ProjectContext? project, XamlDiagnostic diagnostic, List<QuickFix> fixes)
    {
        if (project?.Assemblies is not { } catalog ||
            FindAttribute(doc, diagnostic.Span) is not { } located ||
            located.Attribute.NameNode?.LocalNameNode is not { } localNameNode)
        {
            return;
        }

        var (element, attribute) = located;
        string localName = attribute.NameNode?.LocalName ?? string.Empty;
        if (localName.Length == 0)
        {
            return;
        }

        var candidates = new List<string>();

        var namespaces = doc.GetNamespaces(element);
        string elementPrefix = element.NameNode?.Prefix ?? string.Empty;
        if (namespaces.UriFor(elementPrefix) is { } elementUri &&
            TypeNamed(project, elementUri, element.NameNode?.LocalName ?? string.Empty) is { } type)
        {
            candidates.AddRange(InstanceMembersOf(project, catalog, type).Select(m => m.Name));
        }

        foreach (var (owner, attached) in catalog.AttachedProperties())
        {
            candidates.Add(owner.Name + "." + attached.Name);
        }

        // Renaming onto a name the element already carries would just trade this UNO0102 for a
        // UNO0002 duplicate-attribute error - never a fix worth offering.
        var present = new HashSet<string>(StringComparer.Ordinal);
        foreach (var other in element.Attributes)
        {
            if (other.NameNode?.LocalName is { Length: > 0 } otherName)
            {
                present.Add(otherName);
            }
        }

        foreach (var (name, preferred) in Rank(candidates.Where(c => !present.Contains(c)), localName))
        {
            Add(
                fixes,
                $"Change to '{name}'",
                "UNO0102",
                new TextChange(new Span(localNameNode.Span.Start, localNameNode.Span.Length), name),
                preferred);
        }
    }

    // ---- member resolution ---------------------------------------------------------------------

    /// <summary>
    /// The member an attribute names: the attached property <c>Owner.Prop</c> refers to when the
    /// local name is dotted, otherwise an instance member of the element's own type. Null whenever
    /// anything on that path doesn't resolve — the fix then simply isn't offered.
    /// </summary>
    private static XamlMemberInfo? ResolveMember(
        XamlDocument doc,
        ProjectContext project,
        MetadataCatalog catalog,
        IXmlElementSyntax element,
        XmlAttributeSyntax attribute)
    {
        var namespaces = doc.GetNamespaces(element);
        string attributePrefix = attribute.NameNode?.Prefix ?? string.Empty;
        string localName = attribute.NameNode?.LocalName ?? string.Empty;
        if (localName.Length == 0)
        {
            return null;
        }

        int dot = localName.LastIndexOf('.');
        if (dot > 0)
        {
            // An unprefixed dotted attribute resolves its owner through the DEFAULT namespace,
            // which UriFor("") returns - the same rule CheckAttachedProperty applies.
            if (namespaces.UriFor(attributePrefix) is not { } attributeUri ||
                TypeNamed(project, attributeUri, localName[..dot]) is not { } owner)
            {
                return null;
            }

            string propertyName = localName[(dot + 1)..];
            return catalog.AllMembers(owner).FirstOrDefault(m => (m.IsAttached || m.IsAlsoAttached) && m.Name == propertyName);
        }

        string elementPrefix = element.NameNode?.Prefix ?? string.Empty;
        if (namespaces.UriFor(elementPrefix) is not { } elementUri ||
            TypeNamed(project, elementUri, element.NameNode?.LocalName ?? string.Empty) is not { } type)
        {
            return null;
        }

        return InstanceMembersOf(project, catalog, type).FirstOrDefault(m => m.Name == localName);
    }

    private static XamlTypeInfo? TypeNamed(ProjectContext project, string uri, string name) =>
        name.Length == 0 ? null : project.ResolveXmlNamespace(uri).FirstOrDefault(t => t.Name == name);

    /// <summary>Catalog-backed members for a catalog type, <see cref="ProjectContext.EffectiveMembersOf"/>
    /// for a source-only control — the same split <c>MetadataAnalyzer.InstanceMembersOf</c> makes.
    /// An incomplete picture yields an empty set here rather than null: a suggestion drawn from a
    /// partial member list is still a suggestion, and the ranking below decides whether any of it
    /// is close enough to offer.</summary>
    private static IEnumerable<XamlMemberInfo> InstanceMembersOf(
        ProjectContext project, MetadataCatalog catalog, XamlTypeInfo type) =>
        catalog.GetType(type.FullName) is not null
            ? catalog.AllMembers(type)
            : project.EffectiveMembersOf(type.FullName) ?? Enumerable.Empty<XamlMemberInfo>();

    // ---- ranking -------------------------------------------------------------------------------

    /// <summary>
    /// The suggestions worth offering for <paramref name="written"/>, best first, capped at
    /// <see cref="MaxSuggestions"/>, with the first flagged preferred.
    ///
    /// A CASE-INSENSITIVE EXACT match outranks everything: XAML enum parsing is case-sensitive, so
    /// <c>Visibility="collapsed"</c> is unambiguously a casing slip and not a guess. Everything
    /// else is ordered by ordinal Levenshtein distance, cut off at
    /// <see cref="MaxEditDistance"/> — far enough to catch a transposition or a doubled letter,
    /// near enough that the suggestion is never a different word. Ties break on the candidate's
    /// own order, which for an enum is declaration order.
    /// </summary>
    private static IEnumerable<(string Name, bool IsPreferred)> Rank(IEnumerable<string> candidates, string written)
    {
        var scored = new List<(string Name, int Rank, int Order)>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        int order = 0;

        foreach (var candidate in candidates)
        {
            if (candidate.Length == 0 || !seen.Add(candidate))
            {
                continue;
            }

            int position = order++;

            if (string.Equals(candidate, written, StringComparison.Ordinal))
            {
                continue; // identical: nothing to change
            }

            if (string.Equals(candidate, written, StringComparison.OrdinalIgnoreCase))
            {
                scored.Add((candidate, -1, position));
                continue;
            }

            int distance = Levenshtein(written, candidate, MaxEditDistance);
            if (distance <= MaxEditDistance)
            {
                scored.Add((candidate, distance, position));
            }
        }

        var best = scored
            .OrderBy(s => s.Rank)
            .ThenBy(s => s.Order)
            .Take(MaxSuggestions)
            .ToList();

        for (int i = 0; i < best.Count; i++)
        {
            yield return (best[i].Name, i == 0);
        }
    }

    /// <summary>
    /// Ordinal Levenshtein distance, abandoned as soon as every cell in a row exceeds
    /// <paramref name="max"/> (returning <c>max + 1</c>). The cutoff is what keeps this cheap over
    /// the catalog's whole attached-property list: almost every candidate is rejected on its length
    /// alone, and the rest bail out after two rows.
    /// </summary>
    private static int Levenshtein(string a, string b, int max)
    {
        if (Math.Abs(a.Length - b.Length) > max)
        {
            return max + 1;
        }

        var previous = new int[b.Length + 1];
        var current = new int[b.Length + 1];
        for (int j = 0; j <= b.Length; j++)
        {
            previous[j] = j;
        }

        for (int i = 1; i <= a.Length; i++)
        {
            current[0] = i;
            int rowMinimum = current[0];

            for (int j = 1; j <= b.Length; j++)
            {
                int substitution = previous[j - 1] + (a[i - 1] == b[j - 1] ? 0 : 1);
                current[j] = Math.Min(Math.Min(current[j - 1] + 1, previous[j] + 1), substitution);
                rowMinimum = Math.Min(rowMinimum, current[j]);
            }

            if (rowMinimum > max)
            {
                return max + 1;
            }

            (previous, current) = (current, previous);
        }

        return previous[b.Length];
    }
}
