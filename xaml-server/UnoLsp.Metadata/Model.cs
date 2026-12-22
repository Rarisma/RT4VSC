namespace UnoLsp.Metadata;

public sealed class XamlTypeInfo
{
    public required string Name { get; init; }
    public required string ClrNamespace { get; init; }
    public string FullName => ClrNamespace.Length == 0 ? Name : ClrNamespace + "." + Name;
    public string? BaseTypeFullName { get; init; }
    public bool IsAbstract { get; init; }
    public bool IsEnum { get; init; }
    public string? ContentProperty { get; set; }
    public List<XamlMemberInfo> Members { get; } = new();   // declared members only
    public List<string> EnumValues { get; } = new();
    public string? DocSummary { get; set; }
}

public sealed class XamlMemberInfo
{
    public required string Name { get; init; }
    public required string TypeFullName { get; init; }
    public bool IsEvent { get; init; }
    public bool IsAttached { get; init; }

    /// <summary>An INSTANCE property whose owner also exposes it as an attached property (static
    /// GetX/SetX next to the instance X): WinUI's ScrollViewer.VerticalScrollBarVisibility, Avalonia's
    /// TextElement.FontSize. The member table keeps one entry per name, so the instance one stands
    /// for both and this flag says "Owner.X" is valid too.</summary>
    public bool IsAlsoAttached { get; init; }

    public string? DocSummary { get; set; }
}

/// <summary>One assembly-level <c>[XmlnsDefinition(uri, clrNamespace)]</c>: the XAML namespace
/// <paramref name="Uri"/> makes the types of CLR namespace <paramref name="ClrNamespace"/>
/// visible.</summary>
public sealed record XmlnsDefinition(string Uri, string ClrNamespace);
