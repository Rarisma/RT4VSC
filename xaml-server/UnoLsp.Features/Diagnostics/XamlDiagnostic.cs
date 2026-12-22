using UnoLsp.Parsing;

namespace UnoLsp.Features.Diagnostics;

/// <summary>
/// Severity of a <see cref="XamlDiagnostic"/>. Mapped to the LSP <c>DiagnosticSeverity</c> by
/// <c>UnoLsp.Server.DiagnosticsPublisher</c> (the LSP enum additionally has "Information",
/// which nothing in this server ever produces).
/// </summary>
public enum XamlDiagnosticSeverity
{
    Error,
    Warning,
    Hint,
}

/// <summary>
/// One diagnostic found in a XAML document. <see cref="Span"/> is document-absolute — the same
/// coordinate space as the <c>string</c> the owning <c>XamlDocument</c> was parsed from —
/// and is converted to an LSP <c>Range</c> by <c>UnoLsp.Server.DiagnosticsPublisher.ToRange</c>.
/// </summary>
public sealed record XamlDiagnostic(Span Span, string Code, string Message, XamlDiagnosticSeverity Severity);
