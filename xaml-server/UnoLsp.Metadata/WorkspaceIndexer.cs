using System.Xml.Linq;

namespace UnoLsp.Metadata;

/// <summary>
/// Owns the whole workspace's <see cref="ProjectContext"/>s: finds every .csproj under the given
/// workspace roots, builds a <see cref="SourceIndex"/>/<see cref="XamlIndex"/> for each, and -
/// when a restore has already produced obj/project.assets.json - a <see cref="MetadataCatalog"/>
/// too (left null otherwise; see <see cref="ProjectContext.MetadataLoaded"/>).
///
/// It also reads each .csproj's <c>&lt;ProjectReference&gt;</c> items and links the
/// resulting graph, publishing each project's transitive closure as
/// <see cref="ProjectContext.ReferencedProjects"/>. That is what makes the standard Uno layout
/// (an App project plus a shared class library) work: the App's XAML sees the library's controls,
/// attached DPs and <c>x:Key</c> resources.
///
/// Never throws: a missing/unreadable workspace root, a malformed .csproj, or a malformed
/// project.assets.json degrades that one piece (an empty file list, a filename-derived
/// RootNamespace, a null Assemblies) rather than failing the whole initialize.
/// </summary>
public sealed class WorkspaceIndexer
{
    private static readonly string[] ExcludedDirSegments = { "bin", "obj", "node_modules", ".git" };

    private readonly List<string> _workspaceRoots;
    private readonly object _lock = new();

    // Windows and macOS default to case-insensitive filesystems, so a document path that arrives
    // spelled differently from the on-disk project directory (VS Code's lowercase drive letter
    // on Windows - "c:\Users\..." against a "C:\Users\..." scan - is the everyday instance)
    // must still land in the project that owns it. Linux filesystems are case-sensitive: there
    // the two spellings genuinely are different directories, and a case-insensitive match could
    // attach a document to the wrong project.
    private static readonly bool PathsAreCaseInsensitive = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS();
    private static readonly StringComparison PathComparison =
        PathsAreCaseInsensitive ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
    private static readonly StringComparer PathComparer =
        PathsAreCaseInsensitive ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    // Keyed by the project's directory, normalized (Path.GetFullPath + trailing separator) so
    // ContextFor's longest-prefix match is a simple StartsWith over these keys. The trailing
    // separator is load-bearing: it is what stops "/a/foo/" from claiming "/a/foobar/x.xaml".
    private Dictionary<string, ProjectContext> _byCsprojDir = new(PathComparer);

    // The full re-index a .csproj change kicks off (see OnFileChanged). Fire-and-forget in
    // production; exposed so a caller - in practice a test - can await the one it just triggered
    // instead of polling.
    private Task _pendingReindex = Task.CompletedTask;

    // Which build is allowed to publish its result. Two rebuilds can overlap - a .csproj change
    // arriving while the initial scan is still running, or two saves in quick succession - and
    // they finish in whatever order the thread pool and the filesystem decide, NOT the order they
    // started in. Without this, a slow older build could land after a newer one and publish a
    // snapshot of the workspace as it was before the edit that triggered the newer build, leaving
    // the index stale until something else happened to touch a project file. Each build takes a
    // generation number at its start and only publishes if it is still the newest at its end.
    private int _reindexGeneration;

    public WorkspaceIndexer(IEnumerable<string> workspaceRoots)
    {
        _workspaceRoots = workspaceRoots.ToList();
    }

    /// <summary>The most recent full re-index triggered by a .csproj change, or a completed task
    /// when none has been triggered yet. Never faults - see <see cref="ReindexSafelyAsync"/>.</summary>
    public Task PendingReindex
    {
        get { lock (_lock) return _pendingReindex; }
    }

    /// <summary>
    /// Scans every workspace root, builds a <see cref="ProjectContext"/> per .csproj, links the
    /// <c>&lt;ProjectReference&gt;</c> graph, and publishes the result atomically.
    ///
    /// <para>Safe to call again at any time, including while a previous call is still running -
    /// see <see cref="_reindexGeneration"/> for what happens when two overlap. A superseded build
    /// completes and is then discarded; it never half-publishes, and it never overwrites a newer
    /// snapshot.</para>
    /// </summary>
    public async Task InitializeAsync()
    {
        int generation;
        lock (_lock)
        {
            generation = ++_reindexGeneration;
        }

        var built = await Task.Run(() => BuildAllContexts(_workspaceRoots)).ConfigureAwait(false);

        lock (_lock)
        {
            if (generation != _reindexGeneration)
            {
                // A newer rebuild started after this one did; its view of the workspace is at
                // least as fresh, so this result is dropped rather than published over it.
                return;
            }

            _byCsprojDir = built;
        }
    }

    /// <summary>The context for the nearest enclosing .csproj - the tracked project directory
    /// with the longest path that is a prefix of <paramref name="documentPath"/> - or null if no
    /// known project encloses it.</summary>
    public ProjectContext? ContextFor(string documentPath)
    {
        string full;
        try
        {
            full = Path.GetFullPath(documentPath);
        }
        catch
        {
            return null;
        }

        lock (_lock)
        {
            string? bestDir = null;
            foreach (var dir in _byCsprojDir.Keys)
            {
                if (!full.StartsWith(dir, PathComparison))
                    continue;
                if (bestDir is null || dir.Length > bestDir.Length)
                    bestDir = dir;
            }

            return bestDir is not null ? _byCsprojDir[bestDir] : null;
        }
    }

    /// <summary>
    /// A .cs save rescans that file's contributions to its project's SourceIndex; a .xaml save
    /// rescans XamlIndex the same way; a project.assets.json save (the output of a fresh NuGet
    /// restore) reloads that project's whole Assemblies catalog from scratch. Anything else, or
    /// a path outside every known project, is a no-op.
    ///
    /// <para>A .csproj change is the one edit no per-file rescan can absorb:
    /// it can add or remove a <c>&lt;ProjectReference&gt;</c>, change a RootNamespace, or
    /// introduce a whole project that did not exist a moment ago - none of which any single
    /// index owns, since the reference GRAPH is only ever computed by
    /// <see cref="LinkProjectReferences"/> across every context at once. So it re-runs the whole
    /// initialize path: rebuild every context, relink the graph, swap the result in under the
    /// same lock <see cref="InitializeAsync"/> uses. Before this, adding a project reference
    /// meant restarting the editor for the library's types to show up.</para>
    ///
    /// <para>Deliberately not awaited - this is called from a notification handler, and a full
    /// workspace rebuild takes seconds. Requests arriving meanwhile keep answering from the
    /// contexts that are already in place (the swap is atomic; nothing is ever half-rebuilt),
    /// exactly as they do during the initial scan. <see cref="PendingReindex"/> exposes the task
    /// for a caller that needs to wait for it.</para>
    /// </summary>
    public void OnFileChanged(string path)
    {
        string full;
        try
        {
            full = Path.GetFullPath(path);
        }
        catch
        {
            return;
        }

        // Checked BEFORE the ContextFor gate below: a brand-new .csproj has no context yet - it
        // is precisely the file whose arrival creates one.
        if (full.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase))
        {
            var reindex = ReindexSafelyAsync();
            lock (_lock)
            {
                _pendingReindex = reindex;
            }

            return;
        }

        var ctx = ContextFor(full);
        if (ctx is null)
            return;

        if (full.EndsWith("project.assets.json", StringComparison.OrdinalIgnoreCase))
        {
            ctx.Assemblies = TryLoadAssemblies(full);
        }
        else if (IsXamlFile(full))
        {
            ctx.Xaml.Rescan(full);
        }
        else if (full.EndsWith(".cs", StringComparison.OrdinalIgnoreCase))
        {
            ctx.Sources.Rescan(full);
        }
    }

    // InitializeAsync degrades rather than throwing for every failure this class anticipates;
    // this is the last line of defense so an unanticipated one cannot become an unobserved
    // faulted task on the fire-and-forget path above. A failed rebuild leaves the previous
    // contexts in place, which is the same "stay on the rung you're on" degradation every other
    // failure here follows.
    private async Task ReindexSafelyAsync()
    {
        try
        {
            await InitializeAsync().ConfigureAwait(false);
        }
        catch
        {
            // Intentionally swallowed - see above.
        }
    }

    private static Dictionary<string, ProjectContext> BuildAllContexts(IEnumerable<string> workspaceRoots)
    {
        var csprojFiles = new List<string>();
        foreach (var root in workspaceRoots)
            csprojFiles.AddRange(EnumerateCsprojFiles(root));

        csprojFiles = csprojFiles.Distinct(PathComparer).ToList();
        var csprojDirs = csprojFiles.Select(p => NormalizeDir(Path.GetDirectoryName(p)!)).ToList();

        var result = new Dictionary<string, ProjectContext>(PathComparer);

        // Keyed by the .csproj FILE (normalized), which is what a <ProjectReference Include="..."/>
        // names - `result` above is keyed by directory, for ContextFor's prefix match.
        var byCsprojPath = new Dictionary<string, ProjectContext>(PathComparer);
        var directReferences = new Dictionary<string, List<string>>(PathComparer);

        foreach (var csproj in csprojFiles)
        {
            var ownerDir = NormalizeDir(Path.GetDirectoryName(csproj)!);

            // Files under a NESTED csproj's directory belong to that nested project instead -
            // excluded here regardless of nesting depth (see EnumerateProjectFiles).
            var nestedDirs = csprojDirs
                .Where(d => !string.Equals(d, ownerDir, PathComparison) && d.StartsWith(ownerDir, PathComparison))
                .ToList();

            var csFiles = EnumerateProjectFiles(ownerDir, "*.cs", nestedDirs);
            // .axaml is Avalonia's extension; older Avalonia projects (and every Uno one) use .xaml.
            var xamlFiles = EnumerateProjectFiles(ownerDir, "*.xaml", nestedDirs)
                .Concat(EnumerateProjectFiles(ownerDir, "*.axaml", nestedDirs))
                .ToList();

            var ctx = new ProjectContext
            {
                CsprojPath = csproj,
                RootNamespace = ReadRootNamespace(csproj),
                Sources = SourceIndex.Scan(csFiles),
                Xaml = XamlIndex.Scan(xamlFiles),
            };

            var assetsPath = Path.Combine(ownerDir, "obj", "project.assets.json");
            if (File.Exists(assetsPath))
                ctx.Assemblies = TryLoadAssemblies(assetsPath);

            result[ownerDir] = ctx;

            var csprojKey = NormalizeFile(csproj);
            byCsprojPath[csprojKey] = ctx;
            directReferences[csprojKey] = ReadProjectReferences(csproj);
        }

        // Only now that every context exists can the references between them be resolved.
        LinkProjectReferences(byCsprojPath, directReferences);

        return result;
    }

    /// <summary>
    /// The <c>&lt;ProjectReference Include="..."/&gt;</c> paths a .csproj declares, each resolved
    /// against that .csproj's own directory and normalized to an absolute path. Relative, and
    /// written with either separator: MSBuild itself always writes backslashes (even on Linux),
    /// while a hand-edited or IDE-rewritten project can carry forward slashes, so both are mapped
    /// onto the running platform's separator before resolving.
    ///
    /// Matched by LOCAL name so an old-style, MSBuild-namespaced .csproj
    /// (<c>xmlns="http://schemas.microsoft.com/developer/msbuild/2003"</c>) resolves too; the
    /// <c>Include</c> attribute itself is unprefixed and therefore never namespaced.
    ///
    /// Never throws: a malformed/unreadable .csproj, or one path in it that cannot be combined,
    /// contributes nothing rather than failing the whole workspace scan - the same degradation
    /// rule <see cref="ReadRootNamespace"/> follows.
    /// </summary>
    private static List<string> ReadProjectReferences(string csprojPath)
    {
        var resolved = new List<string>();

        try
        {
            var doc = XDocument.Load(csprojPath);
            var ownerDir = Path.GetDirectoryName(Path.GetFullPath(csprojPath));
            if (string.IsNullOrEmpty(ownerDir))
                return resolved;

            foreach (var element in doc.Descendants().Where(e => e.Name.LocalName == "ProjectReference"))
            {
                var include = element.Attribute("Include")?.Value.Trim();
                if (string.IsNullOrEmpty(include))
                    continue;

                try
                {
                    var relative = include
                        .Replace('\\', Path.DirectorySeparatorChar)
                        .Replace('/', Path.DirectorySeparatorChar);
                    resolved.Add(NormalizeFile(Path.Combine(ownerDir, relative)));
                }
                catch
                {
                    // An Include with characters this platform's path API rejects - skip that one
                    // reference, keep the rest.
                }
            }
        }
        catch
        {
            // Malformed/unreadable csproj xml - no references, never an exception.
        }

        return resolved;
    }

    /// <summary>
    /// Computes and publishes each project's reference CLOSURE: a breadth-first walk from its
    /// direct references outward, deduplicated, in first-reached order.
    ///
    /// Three rules, all load-bearing:
    /// - A reference naming a .csproj this scan never indexed (one outside the workspace roots, or
    ///   a stale path pointing at nothing) is ignored - the workspace is often only part of a
    ///   larger solution, and that is not an error worth degrading anything over.
    /// - The project itself is never in its own closure, even when the graph is cyclic.
    /// - The walk's visited set is keyed on the .csproj path, so a cycle (A -&gt; B -&gt; A, which
    ///   MSBuild rejects but a half-finished edit can produce on disk) terminates instead of
    ///   recursing forever.
    /// </summary>
    private static void LinkProjectReferences(
        Dictionary<string, ProjectContext> byCsprojPath,
        Dictionary<string, List<string>> directReferences)
    {
        foreach (var (csprojPath, ctx) in byCsprojPath)
        {
            var closure = new List<ProjectContext>();
            var visited = new HashSet<string>(PathComparer) { csprojPath };
            var queue = new Queue<string>();

            if (directReferences.TryGetValue(csprojPath, out var direct))
            {
                foreach (var reference in direct)
                    queue.Enqueue(reference);
            }

            while (queue.Count > 0)
            {
                var referencePath = queue.Dequeue();
                if (!visited.Add(referencePath))
                    continue;

                if (!byCsprojPath.TryGetValue(referencePath, out var referenced))
                    continue; // not indexed - ignored, see the doc comment

                if (ReferenceEquals(referenced, ctx))
                    continue; // never itself

                closure.Add(referenced);

                if (directReferences.TryGetValue(referencePath, out var next))
                {
                    foreach (var transitive in next)
                        queue.Enqueue(transitive);
                }
            }

            ctx.SetReferencedProjects(closure);
        }
    }

    // Directory.EnumerateFiles is lazy; forcing full enumeration (.ToList()) inside the try
    // means an I/O failure anywhere in the walk (a permission-denied subdirectory, a root that
    // vanishes mid-scan, ...) is caught here rather than surfacing from a `foreach` far away -
    // at the cost of losing whatever had already been found for that one root, which is an
    // acceptable simplification given "nothing throws" is the hard requirement, not "best
    // partial effort under I/O failure".
    private static List<string> EnumerateCsprojFiles(string root)
    {
        List<string> found;
        try
        {
            var fullRoot = Path.GetFullPath(root);
            found = Directory.EnumerateFiles(fullRoot, "*.csproj", SearchOption.AllDirectories).ToList();
            return found.Where(f => !HasExcludedSegment(fullRoot, f)).ToList();
        }
        catch
        {
            return new List<string>();
        }
    }

    private static List<string> EnumerateProjectFiles(string ownerDir, string pattern, List<string> nestedDirs)
    {
        List<string> found;
        try
        {
            found = Directory.EnumerateFiles(ownerDir, pattern, SearchOption.AllDirectories).ToList();
        }
        catch
        {
            return new List<string>();
        }

        var result = new List<string>();
        foreach (var file in found)
        {
            if (HasExcludedSegment(ownerDir, file))
                continue;
            if (nestedDirs.Any(d => file.StartsWith(d, PathComparison)))
                continue;
            result.Add(file);
        }

        return result;
    }

    // Excluded-segment check is relative to `root`, not absolute - a workspace root (or, in a
    // unit test, a fixtures directory copied into the TEST assembly's own bin/ output folder)
    // can legitimately sit *underneath* a path that itself contains a "bin"/"obj" segment; only
    // segments BETWEEN root and the candidate file should ever cause an exclusion.
    private static bool HasExcludedSegment(string root, string path)
    {
        string relative;
        try
        {
            relative = Path.GetRelativePath(root, path);
        }
        catch
        {
            return false;
        }

        var segments = relative.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        foreach (var segment in segments)
        {
            foreach (var excluded in ExcludedDirSegments)
            {
                if (string.Equals(segment, excluded, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
        }

        return false;
    }

    /// <summary>A XAML markup file: <c>.xaml</c> (WinUI/Uno, older Avalonia) or <c>.axaml</c>
    /// (Avalonia).</summary>
    public static bool IsXamlFile(string path) =>
        path.EndsWith(".xaml", StringComparison.OrdinalIgnoreCase) ||
        path.EndsWith(".axaml", StringComparison.OrdinalIgnoreCase);

    private static string ReadRootNamespace(string csprojPath)
    {
        try
        {
            var doc = XDocument.Load(csprojPath);
            var value = doc.Descendants("RootNamespace").FirstOrDefault()?.Value.Trim();
            if (!string.IsNullOrEmpty(value))
                return value;
        }
        catch
        {
            // Malformed/unreadable csproj xml - fall through to the filename fallback.
        }

        return Path.GetFileNameWithoutExtension(csprojPath);
    }

    private static MetadataCatalog? TryLoadAssemblies(string assetsJsonPath)
    {
        try
        {
            var types = new List<XamlTypeInfo>();
            var xmlnsDefinitions = new List<XmlnsDefinition>();
            foreach (var dll in ProjectAssets.ResolveCompileAssemblies(assetsJsonPath))
                types.AddRange(AssemblyExtractor.Extract(dll, xmlnsDefinitions));

            return MetadataCatalog.FromTypes(types, xmlnsDefinitions);
        }
        catch
        {
            // Malformed/unreadable project.assets.json - stay degraded (null), never throw.
            return null;
        }
    }

    // A file path's canonical form for dictionary keying - the same job NormalizeDir does for a
    // directory, minus the trailing-separator part (a file key is never prefix-matched).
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

    private static string NormalizeDir(string dir)
    {
        var full = Path.GetFullPath(dir);
        return full.EndsWith(Path.DirectorySeparatorChar) ? full : full + Path.DirectorySeparatorChar;
    }
}
