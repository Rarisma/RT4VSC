namespace UnoLsp.Metadata;

/// <summary>
/// A queryable, in-memory index over the <see cref="XamlTypeInfo"/>s extracted from one or more
/// assemblies (typically the whole compile-time closure resolved by <see cref="ProjectAssets"/>
/// and read by <see cref="AssemblyExtractor"/>).
/// </summary>
public sealed class MetadataCatalog
{
    /// <summary>Inheritance walks are capped at this many hops as a guard against cyclic
    /// BaseTypeFullName chains (which should never occur for real assemblies, but a corrupt or
    /// adversarial input should not be able to hang the server).</summary>
    private const int MaxWalkHops = 64;

    // The bounded search space for the by-simple-name enum fallback (see ResolveEnumType), and the
    // same two namespaces ProjectContext names as "the" WinUI/UWP type namespaces everywhere else.
    private const string WinUiPrefix = "Microsoft.UI.Xaml";
    private const string UwpPrefix = "Windows.UI.Xaml";

    // Avalonia's own types all live under this root namespace (Avalonia.Controls, Avalonia.Media,
    // Avalonia.Layout, ...). Third in the enum fallback order: a project is either WinUI or
    // Avalonia in practice, so the order only matters for a catalog that somehow holds both.
    private const string AvaloniaPrefix = "Avalonia";

    private const string ExtensionSuffix = "Extension";

    private readonly Dictionary<string, XamlTypeInfo> _byFullName;

    // xmlns URI -> the CLR namespaces mapped onto it by [assembly: XmlnsDefinition], in first-seen
    // order, deduplicated.
    private readonly Dictionary<string, List<string>> _xmlnsDefinitions = new(StringComparer.Ordinal);

    private MetadataCatalog(IEnumerable<XamlTypeInfo> types, IEnumerable<XmlnsDefinition>? xmlnsDefinitions)
    {
        _byFullName = new Dictionary<string, XamlTypeInfo>();
        foreach (var type in types)
        {
            // Last one wins on a duplicate full name (e.g. the same type extracted from two
            // different assembly paths during a combined catalog build).
            _byFullName[type.FullName] = type;
        }

        AddMarkupExtensionAliases();

        if (xmlnsDefinitions is not null)
        {
            foreach (var definition in xmlnsDefinitions)
            {
                if (!_xmlnsDefinitions.TryGetValue(definition.Uri, out var namespaces))
                {
                    namespaces = new List<string>();
                    _xmlnsDefinitions[definition.Uri] = namespaces;
                }

                if (!namespaces.Contains(definition.ClrNamespace, StringComparer.Ordinal))
                {
                    namespaces.Add(definition.ClrNamespace);
                }
            }
        }
    }

    public static MetadataCatalog FromTypes(IEnumerable<XamlTypeInfo> types) => new(types, null);

    public static MetadataCatalog FromTypes(IEnumerable<XamlTypeInfo> types, IEnumerable<XmlnsDefinition>? xmlnsDefinitions) =>
        new(types, xmlnsDefinitions);

    /// <summary>The CLR namespaces the restored assemblies map onto <paramref name="uri"/> with
    /// <c>[XmlnsDefinition]</c> - empty when none does.</summary>
    public IReadOnlyList<string> ClrNamespacesForXmlns(string uri) =>
        _xmlnsDefinitions.TryGetValue(uri, out var namespaces) ? namespaces : Array.Empty<string>();

    /// <summary>
    /// XAML lets a markup extension class be named without its "Extension" suffix, both inside
    /// braces and as an object element - Avalonia's <c>&lt;OnPlatform&gt;</c> is
    /// <c>OnPlatformExtension</c>. Every concrete "FooExtension" in a markup namespace gets a
    /// "Foo" alias (same namespace, same members) unless a real "Foo" already exists there, so
    /// the element resolves everywhere a by-name lookup happens without each feature having to
    /// know the rule.
    /// </summary>
    private void AddMarkupExtensionAliases()
    {
        var aliases = new List<XamlTypeInfo>();
        foreach (var type in _byFullName.Values)
        {
            if (type.IsAbstract || type.IsEnum ||
                type.Name.Length <= ExtensionSuffix.Length ||
                !type.Name.EndsWith(ExtensionSuffix, StringComparison.Ordinal) ||
                !type.ClrNamespace.Contains("Markup", StringComparison.Ordinal))
            {
                continue;
            }

            var alias = new XamlTypeInfo
            {
                Name = type.Name[..^ExtensionSuffix.Length],
                ClrNamespace = type.ClrNamespace,
                BaseTypeFullName = type.BaseTypeFullName,
                ContentProperty = type.ContentProperty,
                DocSummary = type.DocSummary,
            };

            if (_byFullName.ContainsKey(alias.FullName))
            {
                continue;
            }

            alias.Members.AddRange(type.Members);
            aliases.Add(alias);
        }

        foreach (var alias in aliases)
        {
            _byFullName.TryAdd(alias.FullName, alias);
        }
    }

    public XamlTypeInfo? GetType(string fullName) =>
        _byFullName.TryGetValue(fullName, out var type) ? type : null;

    public IEnumerable<XamlTypeInfo> TypesInClrNamespace(string clrNamespace) =>
        _byFullName.Values.Where(t => t.ClrNamespace == clrNamespace);

    public IEnumerable<XamlTypeInfo> TypesInClrNamespacePrefix(string prefix) =>
        _byFullName.Values.Where(t =>
            t.ClrNamespace == prefix ||
            t.ClrNamespace.StartsWith(prefix + ".", StringComparison.Ordinal));

    /// <summary>
    /// The catalog ENUM a member's type text names, or null when it names none. This is the ONE
    /// enum resolver the whole system shares - diagnostics (UNO0103), semantic tokens
    /// (enumMember literals) and completion (enum value lists) all call it, so all three agree on
    /// what counts as an enum-typed member.
    ///
    /// A catalog-declared member's <see cref="XamlMemberInfo.TypeFullName"/> is already a real CLR
    /// full name (<c>AssemblyExtractor</c>'s output) and hits the exact lookup. A SOURCE-declared
    /// member's is the verbatim syntactic type text instead - "Visibility", "Visibility?",
    /// "Microsoft.UI.Xaml.Visibility", "Probe.Models.Visibility" - so:
    ///
    /// <list type="number">
    /// <item>One trailing <c>?</c> is stripped first: a nullable enum is exactly as identifiable
    /// as a non-nullable one.</item>
    /// <item>An exact full-name hit is authoritative, enum or not - a precisely-named non-enum
    /// type is not a fuzzy-match candidate and stops the search.</item>
    /// <item>The by-simple-name fallback runs ONLY for an UNQUALIFIED text (no '.'). A QUALIFIED
    /// text that the catalog does not know names some other assembly's or this project's own type
    /// (<c>Probe.Models.Visibility</c>) - matching it against a WinUI enum of the same simple name
    /// would be a fabrication, and produced false UNO0103 errors before this rule.</item>
    /// <item>The fallback searches only enums under the WinUI/UWP namespace prefixes (the bounded
    /// space <c>ProjectContext.FindCatalogTypeByName</c> already uses - this catalog exposes no
    /// by-simple-name query), and only accepts a UNIQUE match. Two WinUI enums sharing a simple
    /// name is a genuine ambiguity -&gt; null. The one exception is the Microsoft/Windows twin of
    /// the SAME enum (<c>Microsoft.UI.Xaml.Visibility</c> and <c>Windows.UI.Xaml.Visibility</c>,
    /// both present when a project pulls in a legacy UWP assembly alongside WinUI): the
    /// Microsoft.UI.Xaml one wins, matching the default-namespace preference
    /// <see cref="ProjectContext.ResolveXmlNamespace"/> applies.</item>
    /// </list>
    /// </summary>
    public XamlTypeInfo? ResolveEnumType(string? typeText)
    {
        if (typeText is not { Length: > 0 })
        {
            return null;
        }

        string text = typeText.EndsWith('?') ? typeText[..^1] : typeText;
        if (text.Length == 0)
        {
            return null;
        }

        if (GetType(text) is { } exact)
        {
            return exact.IsEnum ? exact : null; // a precise hit is authoritative, either way
        }

        if (text.Contains('.', StringComparison.Ordinal))
        {
            return null; // qualified, and the catalog doesn't know it: not a WinUI enum
        }

        var winui = UniqueEnumNamed(WinUiPrefix, text);
        if (winui.Ambiguous)
        {
            return null;
        }

        if (winui.Match is not null)
        {
            return winui.Match; // Microsoft.UI.Xaml wins over its Windows.UI.Xaml twin
        }

        var uwp = UniqueEnumNamed(UwpPrefix, text);
        if (uwp.Ambiguous)
        {
            return null;
        }

        if (uwp.Match is not null)
        {
            return uwp.Match;
        }

        var avalonia = UniqueEnumNamed(AvaloniaPrefix, text);
        return avalonia.Ambiguous ? null : avalonia.Match;
    }

    /// <summary>The single enum named <paramref name="simpleName"/> under
    /// <paramref name="namespacePrefix"/>, or an Ambiguous verdict when more than one is.</summary>
    private (XamlTypeInfo? Match, bool Ambiguous) UniqueEnumNamed(string namespacePrefix, string simpleName)
    {
        XamlTypeInfo? found = null;
        foreach (var candidate in TypesInClrNamespacePrefix(namespacePrefix))
        {
            if (!candidate.IsEnum || candidate.Name != simpleName)
            {
                continue;
            }

            if (found is not null)
            {
                return (null, true);
            }

            found = candidate;
        }

        return (found, false);
    }

    /// <summary>Declared members of <paramref name="type"/> plus all ancestors reachable via
    /// BaseTypeFullName that are themselves in this catalog. When a member name is declared at
    /// more than one level (override/new/shadow), the nearest (most-derived) declaration wins;
    /// no duplicate names appear in the result.</summary>
    public IEnumerable<XamlMemberInfo> AllMembers(XamlTypeInfo type)
    {
        var byName = new Dictionary<string, XamlMemberInfo>();
        var visited = new HashSet<string>();
        XamlTypeInfo? current = type;
        var hops = 0;

        while (current is not null && hops < MaxWalkHops)
        {
            hops++;
            if (!visited.Add(current.FullName))
                break; // cycle guard

            foreach (var member in current.Members)
            {
                if (!byName.ContainsKey(member.Name))
                    byName[member.Name] = member;
            }

            current = current.BaseTypeFullName is { } baseName ? GetType(baseName) : null;
        }

        return byName.Values;
    }

    /// <summary>Walks the BaseTypeFullName chain starting at <paramref name="type"/>. Returns true
    /// as soon as a link in the chain equals <paramref name="baseFullName"/>. If the chain leaves
    /// the catalog (a base type this catalog doesn't know about - e.g. System.Object, or a type
    /// from an assembly that wasn't extracted) the walk simply ends and this returns false unless
    /// a match was already found.</summary>
    public bool DerivesFrom(XamlTypeInfo type, string baseFullName)
    {
        var visited = new HashSet<string>();
        XamlTypeInfo? current = type;
        var hops = 0;

        while (current is not null && hops < MaxWalkHops)
        {
            hops++;
            if (!visited.Add(current.FullName))
                return false; // cycle guard

            if (current.BaseTypeFullName is not { } baseName)
                return false;

            if (baseName == baseFullName)
                return true;

            current = GetType(baseName);
        }

        return false;
    }

    /// <summary>The XAML content property for <paramref name="type"/>: its own
    /// <see cref="XamlTypeInfo.ContentProperty"/> if declared, otherwise the nearest ancestor's
    /// (walking BaseTypeFullName through this catalog, exactly like <see cref="AllMembers"/>).
    /// [ContentProperty] is declared non-inherited in WinUI/Uno but the XAML compiler still
    /// honours a base type's declaration for derived types (StackPanel gets Panel's "Children"),
    /// so the walk is what callers actually want. Null when nothing in the reachable chain
    /// declares one (or the chain leaves the catalog first).</summary>
    public string? ContentPropertyOf(XamlTypeInfo type)
    {
        var visited = new HashSet<string>();
        XamlTypeInfo? current = type;
        var hops = 0;

        while (current is not null && hops < MaxWalkHops)
        {
            hops++;
            if (!visited.Add(current.FullName))
                break; // cycle guard

            if (current.ContentProperty is { Length: > 0 } contentProperty)
                return contentProperty;

            current = current.BaseTypeFullName is { } baseName ? GetType(baseName) : null;
        }

        return null;
    }

    /// <summary>Every attached property in the catalog, including instance properties that are
    /// also attached (<see cref="XamlMemberInfo.IsAlsoAttached"/>).</summary>
    public IEnumerable<(XamlTypeInfo Owner, XamlMemberInfo Member)> AttachedProperties()
    {
        foreach (var type in _byFullName.Values)
        {
            if (type.Name.Contains('`'))
                continue; // a generic definition, recorded only as a base (see AssemblyExtractor)

            foreach (var member in type.Members)
                if (member.IsAttached || member.IsAlsoAttached)
                    yield return (type, member);
        }
    }
}
