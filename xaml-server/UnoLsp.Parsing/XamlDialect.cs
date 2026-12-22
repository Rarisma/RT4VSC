namespace UnoLsp.Parsing;

/// <summary>Which XAML vocabulary a document is written in. The two share the XML shape, the
/// <c>x:</c> language namespace and most markup extensions, but differ in the default control
/// namespace, the binding/resource extensions on offer, and a few attribute forms (Avalonia's
/// <c>Classes.name</c>, for one).</summary>
public enum XamlDialect
{
    /// <summary>WinUI / Uno Platform (also legacy UWP).</summary>
    WinUI,

    /// <summary>Avalonia UI (<c>.axaml</c>, <c>xmlns="https://github.com/avaloniaui"</c>).</summary>
    Avalonia,
}

public static class XamlDialects
{
    /// <summary>
    /// The dialect of <paramref name="doc"/>, read from the xmlns declarations on its root element:
    /// a root that binds any prefix (default or not) to <see cref="UnoNamespaces.Avalonia"/> is
    /// Avalonia, everything else is WinUI. The root is where every real document declares its
    /// default namespace, and the file extension is not reliable (older Avalonia projects use
    /// <c>.xaml</c>).
    /// </summary>
    public static XamlDialect Of(XamlDocument? doc)
    {
        if (doc?.RootElement is not { } root)
        {
            return XamlDialect.WinUI;
        }

        foreach (var uri in doc.GetNamespaces(root).PrefixToUri.Values)
        {
            if (uri == UnoNamespaces.Avalonia)
            {
                return XamlDialect.Avalonia;
            }
        }

        return XamlDialect.WinUI;
    }
}
