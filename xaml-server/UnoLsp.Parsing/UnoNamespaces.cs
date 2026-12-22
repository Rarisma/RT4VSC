namespace UnoLsp.Parsing;

/// <summary>
/// Well-known XAML/Uno namespace URIs and the conditional-XAML prefix tables used to
/// decide which platform-specific markup applies on Windows.
/// </summary>
public static class UnoNamespaces
{
    public const string Presentation = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
    public const string Xaml = "http://schemas.microsoft.com/winfx/2006/xaml";
    public const string MarkupCompat = "http://schemas.openxmlformats.org/markup-compatibility/2006";

    /// <summary>Avalonia's default (control-library) namespace. Its types are whatever the restored
    /// assemblies map onto it with <c>[assembly: XmlnsDefinition]</c>; see
    /// <c>ProjectContext.ResolveXmlNamespace</c>.</summary>
    public const string Avalonia = "https://github.com/avaloniaui";

    /// <summary>True for a URI that names a UI framework's default control namespace: the WinUI
    /// presentation URI or Avalonia's. Everywhere the code used to ask "is this the presentation
    /// namespace?" it means this.</summary>
    public static bool IsDefaultUiNamespace(string? uri) =>
        uri is Presentation or Avalonia;

    private const string UnoConditionalPrefix = "http://uno.ui/";

    private static readonly HashSet<string> IncludedOnWindows = new(StringComparer.Ordinal)
    {
        "win", "not_android", "not_ios", "not_wasm", "not_macos", "not_skia", "not_netstdref",
    };

    private static readonly HashSet<string> ExcludedOnWindows = new(StringComparer.Ordinal)
    {
        "android", "ios", "wasm", "macos", "skia", "netstdref", "not_win",
    };

    /// <summary>
    /// The platform token of an Uno conditional xmlns URI - the segment after
    /// "http://uno.ui/", with any "#using:" fragment stripped - or null when
    /// <paramref name="uri"/> is not an Uno conditional URI at all.
    /// "http://uno.ui/android" and "http://uno.ui/android#using:A;B" both yield "android".
    ///
    /// The "http://uno.ui/" literal lives
    /// here, so the diagnostics that judge a platform token must not re-spell it themselves.
    /// </summary>
    public static string? PlatformTokenFrom(string uri)
    {
        if (!IsUnoConditionalUri(uri))
        {
            return null;
        }

        var rest = uri[UnoConditionalPrefix.Length..];
        int hash = rest.IndexOf('#');
        if (hash >= 0)
        {
            rest = rest[..hash];
        }

        return rest.Trim('/');
    }

    /// <summary>True when <paramref name="token"/> names a platform this analyzer knows - one of
    /// the included-on-Windows or excluded-on-Windows conditional prefixes.</summary>
    public static bool IsKnownPlatformToken(string token) =>
        IsIncludedOnWindowsPrefix(token) || IsExcludedOnWindowsPrefix(token);

    public static bool IsUnoConditionalUri(string uri) =>
        uri is not null && uri.StartsWith(UnoConditionalPrefix, StringComparison.Ordinal);

    public static bool IsIncludedOnWindowsPrefix(string prefix) =>
        prefix is not null && IncludedOnWindows.Contains(prefix);

    public static bool IsExcludedOnWindowsPrefix(string prefix) =>
        prefix is not null && ExcludedOnWindows.Contains(prefix);

    /// <summary>
    /// Resolves the CLR namespace(s) referenced by a xmlns URI.
    /// "using:A.B" -&gt; [A.B]
    /// "clr-namespace:A.B" (optionally with ";assembly=Foo") -&gt; [A.B]
    /// "http://uno.ui/android#using:A;B" -&gt; [A, B]
    /// The bare presentation/xaml/markup-compat URIs, or an uno-conditional URI with no
    /// "#using:" fragment, map to the implicit WinUI default set -&gt; [] (empty).
    /// </summary>
    public static IReadOnlyList<string> ClrNamespacesFrom(string uri)
    {
        if (string.IsNullOrEmpty(uri))
        {
            return Array.Empty<string>();
        }

        const string usingPrefix = "using:";
        const string clrNamespacePrefix = "clr-namespace:";
        const string hashUsing = "#using:";

        if (uri.StartsWith(usingPrefix, StringComparison.Ordinal))
        {
            return SplitAssembly(uri[usingPrefix.Length..]) is { Length: > 0 } single
                ? new[] { single }
                : Array.Empty<string>();
        }

        if (uri.StartsWith(clrNamespacePrefix, StringComparison.Ordinal))
        {
            return SplitAssembly(uri[clrNamespacePrefix.Length..]) is { Length: > 0 } single
                ? new[] { single }
                : Array.Empty<string>();
        }

        int hashIndex = uri.IndexOf(hashUsing, StringComparison.Ordinal);
        if (hashIndex >= 0)
        {
            string fragment = uri[(hashIndex + hashUsing.Length)..];
            return fragment
                .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .ToArray();
        }

        // Bare presentation/xaml/markup-compat URI, or an uno-conditional URI without a
        // "#using:" fragment -> the implicit WinUI default namespace set.
        return Array.Empty<string>();
    }

    private static string SplitAssembly(string clrNamespace)
    {
        int semicolon = clrNamespace.IndexOf(';');
        return semicolon >= 0 ? clrNamespace[..semicolon] : clrNamespace;
    }

    /// <summary>
    /// Whether <paramref name="uri"/> is one whose types this tool is
    /// entitled to have an opinion about - the presentation, XAML and markup-compatibility URIs,
    /// any Uno conditional URI ("http://uno.ui/..."), and any URI that names CLR namespaces
    /// outright ("using:", "clr-namespace:", "#using:"). A designer vocabulary
    /// ("http://schemas.microsoft.com/expression/blend/2008") or a third-party schema URI is NOT
    /// known: <c>ProjectContext.ResolveXmlNamespace</c> would map it onto the WinUI default type
    /// set, and both diagnostics and completion must decline to treat it that way. This is the
    /// predicate the metadata analyzer's private <c>IsJudgeableNamespace</c> applies, widened by
    /// the two language URIs (which the analyzer gates separately, before that check).
    /// </summary>
    public static bool IsKnownXamlNamespaceUri(string uri) =>
        uri is not null &&
        (uri == Presentation ||
         uri == Avalonia ||
         uri == Xaml ||
         uri == MarkupCompat ||
         IsUnoConditionalUri(uri) ||
         ClrNamespacesFrom(uri).Count > 0);
}
