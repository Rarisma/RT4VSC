namespace UnoLsp.Parsing;

/// <summary>
/// The xmlns prefix -&gt; URI table in effect at some point in a XAML document, plus any
/// mc:Ignorable prefixes declared on the path from that point up to the document root.
/// </summary>
public sealed class XamlNamespaces
{
    public IReadOnlyDictionary<string, string> PrefixToUri { get; }

    public IReadOnlyList<string> IgnorablePrefixes { get; }

    public XamlNamespaces(IReadOnlyDictionary<string, string> prefixToUri, IReadOnlyList<string> ignorablePrefixes)
    {
        PrefixToUri = prefixToUri;
        IgnorablePrefixes = ignorablePrefixes;
    }

    public string? UriFor(string prefix) =>
        PrefixToUri.TryGetValue(prefix, out var uri) ? uri : null;
}
