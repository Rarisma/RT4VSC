using UnoLsp.Parsing;

namespace UnoLsp.Features.CodeActions;

/// <summary>
/// One edit to one document: replace the text under <paramref name="Span"/> with
/// <paramref name="NewText"/>. A zero-length span is an INSERTION at that offset, and an empty
/// <paramref name="NewText"/> is a deletion — the two degenerate cases most of the fixes below
/// are made of.
///
/// Spans are document-absolute, in the same coordinate space as the <c>string</c> the owning
/// <see cref="XamlDocument"/> was parsed from, exactly like
/// <see cref="UnoLsp.Features.Diagnostics.XamlDiagnostic.Span"/>. The changes within one
/// <see cref="QuickFix"/> are always DISJOINT, so a caller may apply them in any order as long as
/// it accounts for the offset shift (applying back-to-front is the easy way, and what
/// <c>QuickFixProviderTests</c> does).
/// </summary>
public sealed record TextChange(Span Span, string NewText);

/// <summary>
/// One offered repair for one diagnostic. <see cref="DiagnosticCode"/> is the code
/// (<c>UNO0201</c>, <c>UNO0103</c>, ...) this fix claims to silence — the handler uses it to link
/// the resulting LSP <c>CodeAction</c> back to the diagnostic the client already has on screen, and
/// the test suite uses it to assert exactly that: applying <see cref="Changes"/> and re-running the
/// analyzers must no longer report this code.
///
/// <see cref="IsPreferred"/> marks the one obvious repair, which VS Code binds to its "Auto Fix"
/// command. It is set only where there genuinely is one right answer (the conditional-namespace
/// fixes) or a clearly best-ranked one (the closest enum/member suggestion).
/// </summary>
public sealed record QuickFix(
    string Title,
    string DiagnosticCode,
    IReadOnlyList<TextChange> Changes,
    bool IsPreferred = false);
