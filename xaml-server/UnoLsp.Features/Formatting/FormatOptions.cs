namespace UnoLsp.Features.Formatting;

/// <summary>
/// Tunables for <see cref="XamlFormatter"/>. The defaults mirror the client's declared
/// <c>rt4vsc.xaml.format.*</c> configuration defaults (see <c>package.json</c>) and conventional
/// 4-space XAML style, so a caller that never read configuration (e.g. a unit test) still gets
/// sensible output.
/// </summary>
public sealed record FormatOptions(
    int IndentSize = 4,
    bool UseSpaces = true,
    int AttributesPerLineThreshold = 3,
    bool OrderAttributes = true);
