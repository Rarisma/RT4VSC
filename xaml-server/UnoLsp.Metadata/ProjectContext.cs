using UnoLsp.Parsing;

namespace UnoLsp.Metadata;

/// <summary>
/// Everything known about one .csproj: its C# and XAML indexes (always present, syntax-only),
/// and its resolved assembly metadata catalog (present only once a NuGet restore has produced
/// obj/project.assets.json - see <see cref="MetadataLoaded"/> and the degradation ladder it
/// documents).
/// </summary>
public sealed class ProjectContext
{
    // Namespaces this whole system treats as "the" WinUI/UWP type namespaces - named explicitly
    // for ResolveXmlNamespace's default (presentation) branch, and
    // reused here as the bounded search space for resolving a bare (unqualified) source
    // base-type name against the catalog (see FindCatalogTypeByName): MetadataCatalog exposes
    // no "all types" or "types by simple name" query, only by-namespace and by-full-name ones,
    // so a by-simple-name search has to be bounded to *some* set of namespaces, and these two
    // are the only ones that branch names.
    private const string WinUiPrefix = "Microsoft.UI.Xaml";
    private const string UwpPrefix = "Windows.UI.Xaml";

    // Avalonia's root namespace - the third bounded by-simple-name search space (see
    // FindCatalogTypeByName), so a source control deriving from "UserControl" or "TemplatedControl"
    // resolves its base in an Avalonia project.
    private const string AvaloniaPrefix = "Avalonia";

    // The control-candidate rule must not depend on DependencyObject being
    // a CLASS. Real Uno.UI.dll declares Microsoft.UI.Xaml.DependencyObject as an INTERFACE that
    // UIElement/FrameworkElement *implement* rather than extend (checked against the
    // actual installed uno.winui package), so
    // MetadataCatalog.DerivesFrom (which only walks the BaseTypeFullName class chain)
    // can never reach "DependencyObject" for a real control.
    // So a chain endpoint counts as "control-ish" when it
    // IS one of these anchors, or its class-base-chain reaches one of them - covering both real
    // Uno/WinAppSDK (where DependencyObject is an interface, so FrameworkElement/UIElement are
    // the reachable anchors) and legacy UWP/WinAppSDK builds where DependencyObject genuinely is
    // a base class.
    private static readonly string[] ControlAnchorFullNames =
    {
        "Microsoft.UI.Xaml.FrameworkElement",
        "Microsoft.UI.Xaml.UIElement",
        "Microsoft.UI.Xaml.DependencyObject",
        "Windows.UI.Xaml.FrameworkElement",
        "Windows.UI.Xaml.UIElement",
        "Windows.UI.Xaml.DependencyObject",
        // Avalonia: every XAML-instantiable object with properties derives from AvaloniaObject;
        // StyledElement and Control are listed too so a partial catalog still anchors.
        "Avalonia.AvaloniaObject",
        "Avalonia.StyledElement",
        "Avalonia.Controls.Control",
    };

    // Catalog-less fallback control-candidate suffixes.
    private static readonly string[] WellKnownControlSuffixes =
    {
        "Control", "UserControl", "Page", "Panel", "ContentControl", "FrameworkElement",
        "Window", // Avalonia's top-level root (WinUI has no XAML Window base to derive from)
    };

    // WorkspaceIndexer.OnFileChanged reassigns Assemblies from a
    // file-watcher callback with no lock, while ResolveXmlNamespace (and friends) run from LSP
    // request handlers on other threads - a plain auto-property backing field can be *read* with
    // a stale/half-published value across threads without a memory barrier. Volatile.Read/Write
    // give the required acquire/release semantics so a write from one thread is guaranteed
    // visible to a subsequent read from another. This alone does NOT make multi-read call sites
    // safe though (see the single-capture-per-call comments below) - it only makes each
    // individual read/write of the field itself safe and prompt.
    private MetadataCatalog? _assemblies;

    // The reference closure (direct + transitive <ProjectReference>s, deduped, never
    // this project itself), published exactly once by WorkspaceIndexer after every context in the
    // workspace exists - a project's references can only be linked when the objects they point at
    // have been built, so this cannot be a `required init` property like Sources/Xaml. Same
    // Volatile discipline as _assemblies above and for the same reason: it is written from the
    // indexer's build thread and read from LSP request handlers on others.
    private IReadOnlyList<ProjectContext> _referencedProjects = Array.Empty<ProjectContext>();

    public required string CsprojPath { get; init; }
    public required string RootNamespace { get; init; }

    // null until assets.json exists (degradation ladder).
    public MetadataCatalog? Assemblies
    {
        get => Volatile.Read(ref _assemblies);
        set => Volatile.Write(ref _assemblies, value);
    }

    /// <summary>This project's OWN .cs files only. Deliberately not widened: every
    /// existing consumer that reads it keeps the own-project-only contract it was written
    /// against; cross-project visibility is the additive <see cref="VisibleSources"/> /
    /// <see cref="AllVisibleSourceTypes"/> surface instead.</summary>
    public required SourceIndex Sources { get; init; }

    /// <summary>This project's OWN .xaml files only - see <see cref="Sources"/>; the
    /// closure-spanning view is <see cref="VisibleXaml"/>.</summary>
    public required XamlIndex Xaml { get; init; }

    /// <summary>
    /// Every project this one references through <c>&lt;ProjectReference&gt;</c>, directly or
    /// transitively, in breadth-first closure order and deduplicated. Never contains this project
    /// itself, even when the reference graph has a cycle. Empty until (and unless)
    /// <see cref="WorkspaceIndexer"/> links the graph - and empty forever for a project whose
    /// references all point outside the indexed workspace.
    /// </summary>
    public IReadOnlyList<ProjectContext> ReferencedProjects => Volatile.Read(ref _referencedProjects);

    /// <summary>Publishes the reference closure. Internal because only <see cref="WorkspaceIndexer"/>
    /// - which alone knows the whole workspace - may compute it.</summary>
    internal void SetReferencedProjects(IReadOnlyList<ProjectContext> closure) =>
        Volatile.Write(ref _referencedProjects, closure);

    /// <summary>
    /// Every SourceIndex a XAML file in THIS project can see, own project first and the reference
    /// closure after it - the order that makes an own-project declaration win a simple-name
    /// collision against a referenced one.
    ///
    /// A live view, not a snapshot: the SourceIndex instances handed back are the referenced
    /// projects' real ones, so a save inside a referenced project (WorkspaceIndexer.OnFileChanged
    /// rescanning that project's own index) is immediately visible here with no relinking.
    /// </summary>
    public IReadOnlyList<SourceIndex> VisibleSources
    {
        get
        {
            var references = ReferencedProjects;
            if (references.Count == 0)
                return new[] { Sources };

            var all = new List<SourceIndex>(references.Count + 1) { Sources };
            foreach (var reference in references)
                all.Add(reference.Sources);

            return all;
        }
    }

    /// <summary>The <see cref="VisibleSources"/> counterpart for .xaml: own project first, then the
    /// closure. This is what makes a library's <c>x:Key</c> resources (an Uno library's
    /// Themes/Generic.xaml, merged into the App's App.xaml) visible to the App.</summary>
    public IReadOnlyList<XamlIndex> VisibleXaml
    {
        get
        {
            var references = ReferencedProjects;
            if (references.Count == 0)
                return new[] { Xaml };

            var all = new List<XamlIndex>(references.Count + 1) { Xaml };
            foreach (var reference in references)
                all.Add(reference.Xaml);

            return all;
        }
    }

    /// <summary>
    /// Flattened enumeration of every source type visible from this project - own project's first,
    /// then the reference closure's, in <see cref="VisibleSources"/> order. The additive
    /// counterpart to <c>Sources.All()</c> for consumers that need cross-project reach (source
    /// attached DPs, above all).
    /// </summary>
    public IEnumerable<SourceTypeInfo> AllVisibleSourceTypes() => AllSourceTypes(VisibleSources);

    // The enumeration itself, over an ALREADY-CAPTURED list - so the whole walk sees one
    // consistent set of indexes even if another thread relinks references mid-enumeration (the
    // same single-capture discipline the Assemblies snapshot follows).
    private static IEnumerable<SourceTypeInfo> AllSourceTypes(IReadOnlyList<SourceIndex> sources)
    {
        foreach (var index in sources)
        {
            foreach (var type in index.All())
                yield return type;
        }
    }

    // First visible index that declares `fullName` wins - own project first, so an own-project
    // type shadows a referenced project's identically-named one.
    private static SourceTypeInfo? FindVisibleSourceType(string fullName, IReadOnlyList<SourceIndex> sources)
    {
        foreach (var index in sources)
        {
            if (index.GetType(fullName) is { } type)
                return type;
        }

        return null;
    }

    public bool MetadataLoaded => Assemblies is not null;

    /// <summary>
    /// Resolves a xmlns URI to the XAML-visible types it makes available.
    ///
    /// - The bare presentation/xaml/markup-compat URI, or an uno-conditional URI
    ///   ("http://uno.ui/...") with no "#using:" fragment - i.e. any URI
    ///   <see cref="UnoNamespaces.ClrNamespacesFrom"/> resolves to no explicit CLR namespace at
    ///   all - maps to the implicit WinUI default namespace set:
    ///   <c>Assemblies.TypesInClrNamespacePrefix("Microsoft.UI.Xaml")</c>, falling back to the
    ///   "Windows.UI.Xaml" prefix only when the first search comes back empty (a true either/or,
    ///   not a union). Assemblies == null (no restore yet) yields nothing here - there's no
    ///   assembly-derived default set to fall back on.
    /// - "using:"/"clr-namespace:"/an uno-conditional URI's "#using:" fragment each resolve to
    ///   one or more explicit CLR namespaces; for each, this returns every assembly type in that
    ///   exact namespace (Assemblies.TypesInClrNamespace) PLUS every source type in that
    ///   namespace that converts to a XamlTypeInfo under the "control candidate" rule
    ///   (SourceTypeToXamlType) - this branch works even with Assemblies == null, since source
    ///   types can still resolve (degraded, via the well-known-suffix fallback).
    ///
    /// Assemblies is captured into a single local ONCE at the top of
    /// this method and threaded through every private helper as a parameter from here down -
    /// never re-read from the property again inside this call. Without this, a concurrent
    /// WorkspaceIndexer.OnFileChanged reassigning Assemblies mid-call (e.g. between a null check
    /// and the next statement that dereferences it) could turn a "Assemblies is not null" check
    /// into a NullReferenceException a few lines later.
    /// </summary>
    public IEnumerable<XamlTypeInfo> ResolveXmlNamespace(string uri)
    {
        var assemblies = Assemblies; // single snapshot for this whole resolve call
        var sources = VisibleSources; // ...and one for the visible-index set, same discipline
        var clrNamespaces = UnoNamespaces.ClrNamespacesFrom(uri);

        if (clrNamespaces.Count == 0)
        {
            if (assemblies is null)
                return Enumerable.Empty<XamlTypeInfo>();

            // A URI the restored assemblies map with [XmlnsDefinition] - Avalonia's
            // "https://github.com/avaloniaui" above all - resolves to exactly those namespaces.
            // The WinUI presentation and Uno conditional URIs keep the prefix-based default set
            // below: that is what they have always resolved to, mapped or not.
            if (!UnoNamespaces.IsUnoConditionalUri(uri) && uri != UnoNamespaces.Presentation)
            {
                var mapped = assemblies.ClrNamespacesForXmlns(uri);
                if (mapped.Count > 0)
                    return mapped.SelectMany(assemblies.TypesInClrNamespace).ToList();

                if (uri == UnoNamespaces.Avalonia)
                    return Enumerable.Empty<XamlTypeInfo>(); // never borrow WinUI's set
            }

            var primary = assemblies.TypesInClrNamespacePrefix(WinUiPrefix).ToList();
            return primary.Count > 0 ? primary : assemblies.TypesInClrNamespacePrefix(UwpPrefix).ToList();
        }

        var result = new List<XamlTypeInfo>();
        foreach (var ns in clrNamespaces)
        {
            if (assemblies is not null)
                result.AddRange(assemblies.TypesInClrNamespace(ns));

            foreach (var sourceType in AllSourceTypes(sources))
            {
                if (NamespaceOf(sourceType.FullName) != ns)
                    continue;

                if (SourceTypeToXamlType(sourceType, assemblies, sources) is { } converted)
                    result.Add(converted);
            }
        }

        return result;
    }

    /// <summary>
    /// Converts a source type to a <see cref="XamlTypeInfo"/> when (and only when) it's a
    /// "control candidate" (see ControlAnchorFullNames): its syntactic base-name chain - walked through other source
    /// types - reaches a name the catalog knows that IS, or class-derives from, one of
    /// Microsoft.UI.Xaml.{FrameworkElement,UIElement,DependencyObject} or the legacy
    /// Windows.UI.Xaml.* equivalents; or, when Assemblies is null (no restore yet, the
    /// catalog-less degraded path), when any base name in that same chain ends with a
    /// well-known control suffix. Members (both plain properties and attached DPs) become
    /// XamlMemberInfo with TypeFullName = TypeText verbatim - no attempt is made to resolve a
    /// syntactic type name ("string", "Mini.App.Controls.Badge?") to a real full CLR name.
    ///
    /// `assemblies` is the single snapshot captured once by the public entry point
    /// (ResolveXmlNamespace) - never re-read from the Assemblies property here or in any of the
    /// private helpers below, so the whole recursive walk sees one consistent value even if
    /// another thread reassigns Assemblies concurrently.
    /// </summary>
    private static XamlTypeInfo? SourceTypeToXamlType(
        SourceTypeInfo type, MetadataCatalog? assemblies, IReadOnlyList<SourceIndex> sources)
    {
        if (!IsControlCandidate(type, assemblies, sources, new HashSet<string>(StringComparer.Ordinal)))
            return null;

        var xamlType = new XamlTypeInfo
        {
            Name = SimpleName(type.FullName),
            ClrNamespace = NamespaceOf(type.FullName),
        };

        foreach (var member in type.Members)
        {
            xamlType.Members.Add(new XamlMemberInfo
            {
                Name = member.Name,
                TypeFullName = member.TypeText,
                IsEvent = false,
                IsAttached = false,
            });
        }

        foreach (var attached in type.AttachedDps)
        {
            xamlType.Members.Add(new XamlMemberInfo
            {
                Name = attached.Name,
                TypeFullName = attached.TypeText,
                IsEvent = false,
                IsAttached = true,
            });
        }

        foreach (var sourceEvent in type.Events)
        {
            xamlType.Members.Add(new XamlMemberInfo
            {
                Name = sourceEvent.Name,
                TypeFullName = sourceEvent.TypeText,
                IsEvent = true,
            });
        }

        return xamlType;
    }

    private static bool IsControlCandidate(
        SourceTypeInfo type,
        MetadataCatalog? assemblies,
        IReadOnlyList<SourceIndex> sources,
        HashSet<string> visited)
    {
        if (!visited.Add(type.FullName))
            return false; // cycle guard - a base-name loop between source types should never
                           // happen for real code, but must not be able to hang the server.

        foreach (var baseName in type.BaseTypeNames)
        {
            if (IsPositiveTerminal(baseName, assemblies))
                return true;

            if (FindSourceTypeByBaseName(baseName, sources) is { } sourceBase
                && IsControlCandidate(sourceBase, assemblies, sources, visited))
                return true;
        }

        return false;
    }

    // Whether `baseName` alone - without walking any further - already proves a control
    // candidate: a catalog type of that (simple) name that IS one of the control anchors, or
    // whose class-base-chain reaches one of them (see ControlAnchorFullNames), when Assemblies
    // is loaded; or a well-known control-suffix match when it isn't. `assemblies` is the
    // snapshot threaded down from ResolveXmlNamespace - see that method's doc comment.
    private static bool IsPositiveTerminal(string baseName, MetadataCatalog? assemblies)
    {
        if (assemblies is null)
            return WellKnownControlSuffixes.Any(suffix => baseName.EndsWith(suffix, StringComparison.Ordinal));

        var catalogType = FindCatalogTypeByName(baseName, assemblies);
        if (catalogType is null)
            return false; // not a name the catalog knows - keep walking through source types only

        if (ControlAnchorFullNames.Contains(catalogType.FullName, StringComparer.Ordinal))
            return true;

        foreach (var anchor in ControlAnchorFullNames)
        {
            if (assemblies.DerivesFrom(catalogType, anchor))
                return true;
        }

        return false;
    }

    private static XamlTypeInfo? FindCatalogTypeByName(string simpleName, MetadataCatalog assemblies)
    {
        foreach (var candidate in assemblies.TypesInClrNamespacePrefix(WinUiPrefix)
                     .Concat(assemblies.TypesInClrNamespacePrefix(UwpPrefix))
                     .Concat(assemblies.TypesInClrNamespacePrefix(AvaloniaPrefix)))
        {
            if (candidate.Name == simpleName)
                return candidate;
        }

        return null;
    }

    // The base-name hop of every chain walk. It searches the WHOLE visible set, which is what
    // lets a chain cross a project boundary: an App control deriving from a library base (the
    // common Uno shape) resolves its base through the library's own SourceIndex before ever
    // reaching the catalog.
    private static SourceTypeInfo? FindSourceTypeByBaseName(string simpleName, IReadOnlyList<SourceIndex> sources)
    {
        foreach (var candidate in AllSourceTypes(sources))
        {
            if (SimpleName(candidate.FullName) == simpleName)
                return candidate;
        }

        return null;
    }

    /// <summary>
    /// The full member set a SOURCE type's attributes should be judged against - its
    /// own declared members (merged partials, from <see cref="Sources"/>) plus the members of its
    /// base chain, walked through further source types exactly like <see cref="IsControlCandidate"/>
    /// does, until the first base name resolvable in the catalog (<see cref="FindCatalogTypeByName"/>)
    /// is reached - at that point <see cref="MetadataCatalog.AllMembers"/> supplies everything that
    /// catalog type declares or inherits, and the walk stops (the catalog type's own base chain is
    /// already a "complete" picture there).
    ///
    /// Null means the picture is INCOMPLETE and no verdict can be given: <see cref="Assemblies"/>
    /// hasn't loaded yet, <paramref name="sourceTypeFullName"/> names no known source type, or the
    /// base-name chain runs out (an unresolvable base name, in either the catalog or the source
    /// index) before ever reaching the catalog. A cycle between source types (a base-name loop)
    /// guards the same way <see cref="IsControlCandidate"/> does - it counts as "did not reach the
    /// catalog", not as a hang.
    ///
    /// A name declared at more than one level - the source type itself, an intermediate source
    /// base, or the catalog anchor's own inherited surface - keeps only the NEAREST (most-derived)
    /// declaration, same rule as <see cref="MetadataCatalog.AllMembers"/>.
    ///
    /// This method captures its own single <see cref="Assemblies"/> snapshot at entry (the same
    /// concurrency discipline <see cref="ResolveXmlNamespace"/> documents) rather than accepting
    /// one from a caller - it is a standalone public entry point, not a helper reached only from
    /// that call chain.
    /// </summary>
    public IReadOnlyList<XamlMemberInfo>? EffectiveMembersOf(string sourceTypeFullName)
    {
        var assemblies = Assemblies; // single snapshot for this whole call
        var sources = VisibleSources; // ...and one for the visible-index set, same discipline

        if (FindVisibleSourceType(sourceTypeFullName, sources) is not { } sourceType)
        {
            return null;
        }

        var byName = new Dictionary<string, XamlMemberInfo>(StringComparer.Ordinal);
        bool reachedCatalog = CollectEffectiveMembers(
            sourceType, assemblies, sources, byName, new HashSet<string>(StringComparer.Ordinal));

        return reachedCatalog ? byName.Values.ToList() : null;
    }

    /// <summary>
    /// One level of the <see cref="EffectiveMembersOf"/> walk: adds <paramref name="type"/>'s own
    /// members into <paramref name="byName"/> (nearest wins, so this must run before any base
    /// level's members are added) - unconditionally, since a type's own declared members are known
    /// regardless of what happens to its bases - then tries each of its
    /// <see cref="SourceTypeInfo.BaseTypeNames"/> in turn - the first one that resolves in the
    /// catalog contributes <see cref="MetadataCatalog.AllMembers"/> and ends the walk successfully;
    /// the first one that resolves to a further source type continues the walk recursively into it.
    /// Returns whether the walk (from this level down) ever reached the catalog at all.
    ///
    /// A source base's own contribution is collected into a SCRATCH dictionary and merged into
    /// <paramref name="byName"/> only when that base's own walk succeeds (reaches the catalog) -
    /// a type can legally list more than one base name (a class plus interface(s), all captured
    /// alike by <see cref="SourceIndex"/> with no distinction - see <see cref="IsControlCandidate"/>'s
    /// own doc comment on the same shape), and an EARLIER name's failed attempt must not leak its
    /// own declared members into a LATER name's successful one.
    ///
    /// <paramref name="visited"/> is rolled back the same way for the same reason.
    /// It exists to guard the CURRENT path against a base-name cycle, so it must hold exactly the
    /// types on that path - the names a failed sibling branch explored are not on it. Left in, they
    /// would make a later sibling's walk treat an already-seen type as a cycle and give up on a
    /// chain that does reach the catalog. The rollback keeps the guard a path-local one, which is
    /// the only thing it was ever meant to be.
    /// </summary>
    private static bool CollectEffectiveMembers(
        SourceTypeInfo type,
        MetadataCatalog? assemblies,
        IReadOnlyList<SourceIndex> sources,
        Dictionary<string, XamlMemberInfo> byName,
        HashSet<string> visited)
    {
        if (!visited.Add(type.FullName))
        {
            return false; // cycle guard - a base-name loop between source types must not hang.
        }

        AddOwnMembers(type, byName);

        foreach (var baseName in type.BaseTypeNames)
        {
            if (assemblies is not null && FindCatalogTypeByName(baseName, assemblies) is { } catalogType)
            {
                foreach (var member in assemblies.AllMembers(catalogType))
                {
                    byName.TryAdd(member.Name, member);
                }

                return true;
            }

            if (FindSourceTypeByBaseName(baseName, sources) is { } sourceBase)
            {
                var scratch = new Dictionary<string, XamlMemberInfo>(StringComparer.Ordinal);
                var branchVisited = new HashSet<string>(visited, StringComparer.Ordinal);

                if (CollectEffectiveMembers(sourceBase, assemblies, sources, scratch, branchVisited))
                {
                    foreach (var member in scratch)
                    {
                        byName.TryAdd(member.Key, member.Value);
                    }

                    return true;
                }

                // Failed branch: `scratch` and `branchVisited` are both discarded together, so the
                // next base name starts from exactly this level's own path - see the doc comment.
            }
        }

        return false; // no base name in the chain ever reached the catalog - incomplete picture
    }

    // Converts one source type's OWN declared members (both plain properties and attached DPs,
    // verbatim TypeText - see SourceTypeToXamlType's doc comment for why no attempt is made to
    // resolve a syntactic type name to a real CLR one) into XamlMemberInfo and adds them to
    // `byName`, skipping any name already present - the caller adds levels nearest-first, so a
    // name already in the dictionary is a more-derived declaration that must not be overwritten.
    private static void AddOwnMembers(SourceTypeInfo type, Dictionary<string, XamlMemberInfo> byName)
    {
        foreach (var member in type.Members)
        {
            byName.TryAdd(member.Name, new XamlMemberInfo
            {
                Name = member.Name,
                TypeFullName = member.TypeText,
                IsEvent = false,
                IsAttached = false,
            });
        }

        foreach (var attached in type.AttachedDps)
        {
            byName.TryAdd(attached.Name, new XamlMemberInfo
            {
                Name = attached.Name,
                TypeFullName = attached.TypeText,
                IsEvent = false,
                IsAttached = true,
            });
        }

        foreach (var sourceEvent in type.Events)
        {
            byName.TryAdd(sourceEvent.Name, new XamlMemberInfo
            {
                Name = sourceEvent.Name,
                TypeFullName = sourceEvent.TypeText,
                IsEvent = true,
            });
        }
    }

    private static string NamespaceOf(string fullName)
    {
        int lastDot = fullName.LastIndexOf('.');
        return lastDot < 0 ? string.Empty : fullName[..lastDot];
    }

    private static string SimpleName(string fullName)
    {
        int lastDot = fullName.LastIndexOf('.');
        return lastDot < 0 ? fullName : fullName[(lastDot + 1)..];
    }
}
