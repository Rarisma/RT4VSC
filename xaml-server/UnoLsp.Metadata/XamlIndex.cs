using Microsoft.Language.Xml;
using UnoLsp.Parsing;

namespace UnoLsp.Metadata;

public sealed record XamlResource(string Key, string ElementName, string FilePath, int Offset);
public sealed record XamlName(string Name, string FilePath, int Offset);

/// <summary>
/// A queryable, in-memory index over resource keys (<c>x:Key</c>), named elements
/// (<c>x:Name</c>), and code-behind classes (<c>x:Class</c>, root element only) found across a
/// project's .xaml files, built on top of the tolerant <see cref="XamlDocument"/> parser.
///
/// x:Key/x:Name/x:Class detection is <see cref="XamlDirectives"/>' rule (shared with the
/// outline, navigation, completion, diagnostics and semantic tokens): an attribute only counts
/// when its prefix resolves to <see cref="UnoNamespaces.Xaml"/> via the document's own xmlns
/// declarations in scope at that element - EXCEPT when the document declares no xmlns anywhere
/// in scope at all, in which case the literal prefix "x" is accepted instead (the common case
/// for a bare snippet with no root xmlns block, e.g. in a unit test fixture).
///
/// Like <see cref="SourceIndex"/>, contributions are tracked per file so <see cref="Rescan"/> can
/// atomically replace exactly one file's contributions; a simple lock guards every read/mutation,
/// which is "thread-safe enough" for the sequential request handling an LSP server does (never
/// meant to survive genuinely concurrent scans of the same index).
/// </summary>
public sealed class XamlIndex
{
    private readonly object _lock = new();
    private readonly SortedSet<string> _files = new(StringComparer.Ordinal);
    private readonly Dictionary<string, FileContribution> _byFile = new(StringComparer.Ordinal);

    private List<XamlResource> _resources = new();
    private List<XamlName> _names = new();
    private Dictionary<string, string> _classToFile = new(StringComparer.Ordinal);

    private XamlIndex()
    {
    }

    public static XamlIndex Scan(IEnumerable<string> xamlFiles)
    {
        var index = new XamlIndex();
        foreach (var file in xamlFiles.Distinct(StringComparer.Ordinal).OrderBy(f => f, StringComparer.Ordinal))
        {
            index._files.Add(file);
            index._byFile[file] = ScanFile(file);
        }

        index.Rebuild();
        return index;
    }

    /// <summary>
    /// Every .xaml file this index covers - exactly the set the workspace scan decided belongs to
    /// this project, which (unlike a naive directory walk) already excludes bin/obj and every file
    /// under a NESTED .csproj's own directory. Files that declare no x:Key/x:Name/x:Class at all
    /// are in here too: they contribute nothing to <see cref="Resources"/>/<see cref="Names"/>, but
    /// they are still this project's files, and a usage-only file is exactly where a
    /// <c>{StaticResource}</c> reference lives.
    ///
    /// <para><c>DefinitionResolver.ProjectXamlFiles</c> used
    /// to re-walk the filesystem to find the files to scan for references, which crossed nested
    /// project boundaries the indexer itself respects - harmless while find-references was
    /// read-only, a correctness bug once rename started writing edits into whatever that walk
    /// turned up. Publishing the scanned set makes "this project's .xaml files" one answer, owned
    /// here.</para>
    ///
    /// <para>A snapshot: the returned list never changes underneath a caller that is iterating it
    /// while another thread calls <see cref="Rescan"/>.</para>
    /// </summary>
    public IReadOnlyList<string> Files
    {
        get { lock (_lock) return _files.ToList(); }
    }

    public IReadOnlyList<XamlResource> Resources
    {
        get { lock (_lock) return _resources; }
    }

    public IReadOnlyList<XamlName> Names
    {
        get { lock (_lock) return _names; }
    }

    public IReadOnlyDictionary<string, string> ClassToFile
    {
        get { lock (_lock) return _classToFile; }
    }

    /// <summary>Replaces <paramref name="xamlFile"/>'s contributions atomically: rescans it if it
    /// still exists on disk, or drops its contributions entirely if it doesn't (a delete).</summary>
    public void Rescan(string xamlFile)
    {
        lock (_lock)
        {
            if (File.Exists(xamlFile))
            {
                _files.Add(xamlFile);
                _byFile[xamlFile] = ScanFile(xamlFile);
            }
            else
            {
                _files.Remove(xamlFile);
                _byFile.Remove(xamlFile);
            }

            Rebuild();
        }
    }

    // Rebuilds the flattened, queryable views from the per-file contributions. Files are folded
    // in sorted order purely for determinism (mirrors SourceIndex); resource/name entries don't
    // need to be merged across files (each element only ever contributes once, to its own file),
    // so this is a straightforward concatenation, not a real merge like SourceIndex.Rebuild.
    private void Rebuild()
    {
        var resources = new List<XamlResource>();
        var names = new List<XamlName>();
        var classToFile = new Dictionary<string, string>(StringComparer.Ordinal);

        foreach (var file in _files)
        {
            if (!_byFile.TryGetValue(file, out var contribution))
                continue;

            resources.AddRange(contribution.Resources);
            names.AddRange(contribution.Names);
            if (contribution.ClassFullName is { } cls)
                classToFile[cls] = file;
        }

        _resources = resources;
        _names = names;
        _classToFile = classToFile;
    }

    private static FileContribution ScanFile(string filePath)
    {
        var contribution = new FileContribution();

        try
        {
            var text = File.ReadAllText(filePath);
            var doc = XamlDocument.Parse(text);

            contribution.ClassFullName = XamlDirectives.RootClassName(doc);

            foreach (var element in doc.Descendants())
            {
                var namespaces = doc.GetNamespaces(element);

                foreach (var attribute in element.Attributes)
                {
                    string? directive = XamlDirectives.DirectiveLocalName(namespaces, attribute);
                    if (directive is not ("Key" or "Name"))
                        continue;

                    string value = attribute.Value ?? string.Empty;
                    int offset = ValueOffset(attribute);

                    if (directive == "Key")
                        contribution.Resources.Add(new XamlResource(value, element.Name ?? string.Empty, filePath, offset));
                    else
                        contribution.Names.Add(new XamlName(value, filePath, offset));
                }
            }
        }
        catch
        {
            // Missing/unreadable file, or anything the tolerant XAML parser itself can't
            // recover from - never throw out of a scan; just contribute nothing for this file.
        }

        return contribution;
    }

    // The "identifier" for a resource/name is the literal text of its x:Key/x:Name attribute
    // VALUE (mirroring SourceIndex's "identifier token's span start" for a C# member) - not the
    // owning element's tag name - so a downstream go-to-definition/rename lands exactly on the
    // written key/name text. Mirrors WellFormednessAnalyzer's attribute-value content-span
    // convention: the span strictly between the quotes.
    private static int ValueOffset(XmlAttributeSyntax attribute)
    {
        var valueNode = attribute.ValueNode;
        if (valueNode is null)
            return attribute.NameNode.Span.Start;

        return valueNode.StartQuoteToken?.Span.End ?? valueNode.Span.Start;
    }

    private sealed class FileContribution
    {
        public List<XamlResource> Resources { get; } = new();
        public List<XamlName> Names { get; } = new();
        public string? ClassFullName { get; set; }
    }
}
