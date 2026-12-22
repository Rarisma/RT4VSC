using Microsoft.Language.Xml;
using UnoLsp.Metadata;
using UnoLsp.Parsing;

namespace UnoLsp.Features.Navigation;

/// <summary>One rename kind: a resource key (<c>x:Key</c>, <c>{StaticResource}</c>/
/// <c>{ThemeResource}</c>) or an element name (<c>x:Name</c>, <c>ElementName=</c>,
/// <c>Storyboard.TargetName</c>).</summary>
public enum RenameKind
{
    ResourceKey,
    ElementName,
}

/// <summary>What sits under the cursor, ready to be renamed: the identifier's current text, the
/// document-absolute span of that text (so a client can select it / seed a placeholder), and
/// which of the two rename kinds it is.</summary>
public sealed record RenameTarget(string OldName, Span Span, RenameKind Kind);

/// <summary>One text replacement in one file: replace the text at <see cref="Span"/> - which is
/// always exactly <c>OldName.Length</c> long, covering nothing but the old identifier text -
/// with <see cref="NewText"/>.</summary>
public sealed record FileEdit(string FilePath, Span Span, string NewText);

/// <summary>
/// The pure half of <c>textDocument/prepareRename</c> and <c>textDocument/rename</c>: renaming a
/// resource key (<c>x:Key</c>) or an element name (<c>x:Name</c>) across every .xaml file in the
/// project.
///
/// Deliberately builds on <see cref="DefinitionResolver.ReferencesAt"/> rather than re-deriving
/// its own workspace scan: that method already knows, correctly, what counts as a reference to a
/// resource key (every <c>x:Key="K"</c> declaration sharing the key - there can be more than one,
/// e.g. a light/dark theme dictionary pair - plus every <c>{StaticResource K}</c>/
/// <c>{ThemeResource K}</c> usage, nested extensions included) or an element name (every
/// <c>x:Name="K"</c> declaration sharing the name, plus every <c>ElementName=K</c> member and
/// <c>Storyboard.TargetName="K"</c> attribute). Renaming is exactly "replace every one of those
/// occurrences' text with the new name", so the workspace scan is reused verbatim; only the
/// cursor-side question ("what identifier, if any, is under the caret, and which kind is it") is
/// answered locally, because <c>ReferencesAt</c>'s own trigger rule only covers three of the five
/// cursor positions a rename should recognize - see <see cref="Locate"/>.
///
/// <b>x:Bind is deliberately NOT touched.</b> <c>{x:Bind Foo.Bar}</c>'s first segment names a
/// C# member on the code-behind class, not an <c>x:Name</c>'d XAML element - renaming an element
/// name must never rewrite it (that would silently break the binding, since the member is a
/// wholly different thing than the element). C# member/field renames belong to a C# tooling
/// extension (e.g. the C# Dev Kit), not this XAML-only server - see the README's Rename row.
///
/// Silence over noise, exactly like every other feature here: anything that cannot be safely
/// resolved yields null/empty rather than a guess, and this never throws.
/// </summary>
public static class RenameResolver
{
    /// <summary>
    /// What's under the cursor: an <c>x:Key</c> value, an <c>x:Name</c> value, a
    /// <c>{StaticResource K}</c>/<c>{ThemeResource K}</c> usage, an <c>ElementName=K</c> member,
    /// or a <c>Storyboard.TargetName="K"</c> value - the identifier's text, span, and kind - or
    /// null when the cursor sits on none of those (an element tag name, plain text, an unrelated
    /// attribute, ...).
    /// </summary>
    public static RenameTarget? Prepare(XamlDocument doc, int offset, ProjectContext project)
    {
        try
        {
            if (doc is null || project is null)
            {
                return null;
            }

            int caret = Math.Clamp(offset, 0, (doc.Text ?? string.Empty).Length);

            if (Locate(doc, caret) is not { } located || string.IsNullOrEmpty(located.OldName))
            {
                return null;
            }

            return new RenameTarget(located.OldName, located.Span, located.Kind);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Every edit needed to rename whatever is under the cursor to <paramref name="newName"/>,
    /// across every .xaml file in the project - empty when <see cref="Prepare"/> would return
    /// null, when <paramref name="newName"/> fails <see cref="IsValidName"/> (or, for an element
    /// name specifically, contains a '.' - see <see cref="IsValidNewName"/>), or when nothing
    /// safe to rename can be found.
    ///
    /// Each target's file is re-read and the OLD name's text is verified still sitting at the
    /// recorded span before an edit is produced for it - a target whose file no longer matches
    /// (edited or deleted since the workspace was last scanned) is silently dropped rather than
    /// risk writing an edit into the wrong place.
    /// </summary>
    public static IReadOnlyList<FileEdit> Rename(XamlDocument doc, int offset, string newName, ProjectContext project) =>
        Rename(doc, offset, newName, project, textProvider: null);

    /// <summary>
    /// <see cref="Rename(XamlDocument,int,string,ProjectContext)"/>, with every file's text read
    /// through <paramref name="textProvider"/> (the editor's unsaved buffer for an open document;
    /// null from the provider, or a null provider, means disk).
    ///
    /// <para>This is what an LSP <c>textDocument/rename</c> must call. The
    /// spans returned here are offsets into SOME text, and the client applies the resulting edits
    /// to the buffers it currently has open - so every offset must be derived from, and validated
    /// against, exactly those buffers. One provider is threaded through all three places that
    /// read a file: the workspace scan that finds the occurrences
    /// (<see cref="DefinitionResolver.ReferencesAt(XamlDocument,int,ProjectContext,Func{string,string?})"/>),
    /// the x:Name declaration re-location in <see cref="ResolveWorkspaceTargets"/>, and the
    /// old-name verification below. Passing a DocumentStore-backed provider (see
    /// <c>RenameHandler.TextProviderFor</c>) and then measuring LSP ranges with that same
    /// provider is what makes the offsets and the ranges agree; mixing disk-derived offsets with
    /// buffer-measured ranges is what used to corrupt a file with unsaved edits above the
    /// rename target.</para>
    /// </summary>
    public static IReadOnlyList<FileEdit> Rename(
        XamlDocument doc, int offset, string newName, ProjectContext project, Func<string, string?>? textProvider)
    {
        try
        {
            if (doc is null || project is null || string.IsNullOrEmpty(newName))
            {
                return Array.Empty<FileEdit>();
            }

            int caret = Math.Clamp(offset, 0, (doc.Text ?? string.Empty).Length);

            if (Locate(doc, caret) is not { } located || string.IsNullOrEmpty(located.OldName))
            {
                return Array.Empty<FileEdit>();
            }

            if (!IsValidNewName(located.Kind, newName))
            {
                return Array.Empty<FileEdit>();
            }

            var targets = ResolveWorkspaceTargets(doc, caret, located, project, textProvider);
            if (targets.Count == 0)
            {
                return Array.Empty<FileEdit>();
            }

            var edits = new List<FileEdit>();
            string oldName = located.OldName;

            foreach (var target in targets)
            {
                if (TextOf(target.FilePath, textProvider) is not { } text)
                {
                    continue;
                }

                if (target.Offset < 0 || target.Offset + oldName.Length > text.Length)
                {
                    continue;
                }

                if (string.CompareOrdinal(text.Substring(target.Offset, oldName.Length), oldName) != 0)
                {
                    // Stale (index/scan lagging the file's real, current content) - skip rather
                    // than corrupt unrelated text at this offset.
                    continue;
                }

                edits.Add(new FileEdit(target.FilePath, new Span(target.Offset, oldName.Length), newName));
            }

            return edits;
        }
        catch
        {
            return Array.Empty<FileEdit>();
        }
    }

    /// <summary>
    /// <c>^[A-Za-z_][A-Za-z0-9_.]*$</c> - the permissive, resource-key-shaped pattern (dots
    /// allowed, since dotted resource-key naming - "Theme.Accent" - is a common convention). An
    /// element name (<c>x:Name</c>) is additionally required to contain no '.' at all - see
    /// <see cref="IsValidNewName"/>, which every actual rename request goes through - so this one
    /// public predicate covers both of the design's two documented patterns: the superset here,
    /// narrowed by kind at the one call site that knows which kind it's validating.
    /// </summary>
    public static bool IsValidName(string name)
    {
        if (string.IsNullOrEmpty(name))
        {
            return false;
        }

        if (!IsNameStartChar(name[0]))
        {
            return false;
        }

        for (int i = 1; i < name.Length; i++)
        {
            if (!IsNameChar(name[i]))
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsNameStartChar(char c) => char.IsAsciiLetter(c) || c == '_';

    private static bool IsNameChar(char c) => char.IsAsciiLetterOrDigit(c) || c == '_' || c == '.';

    /// <summary>Kind-narrowed validity: an element name must be a bare identifier - no '.' - on
    /// top of <see cref="IsValidName"/>'s general check, since <c>x:Name</c> is a single simple
    /// name (unlike a resource key, dots have no meaning there and would silently break every
    /// <c>ElementName=</c>/<c>Storyboard.TargetName</c> usage of it).</summary>
    private static bool IsValidNewName(RenameKind kind, string name) =>
        IsValidName(name) && (kind != RenameKind.ElementName || !name.Contains('.'));

    // ==== Cursor-side classification (Prepare) ===================================================

    private sealed record LocatedIdentifier(string OldName, Span Span, RenameKind Kind);

    /// <summary>
    /// The identifier under <paramref name="caret"/>, if any, covering all five cursor positions
    /// the design calls out: an <c>x:Key</c>/<c>x:Name</c> declaration VALUE, a
    /// <c>{StaticResource K}</c>/<c>{ThemeResource K}</c> usage, an <c>ElementName=K</c> member,
    /// or a <c>Storyboard.TargetName="K"</c> value. Deliberately does not call into
    /// <see cref="DefinitionResolver"/> (its members are private) - this only needs to identify
    /// the span of text under the cursor and classify it, a small amount of code built the exact
    /// same way <see cref="DefinitionResolver"/>'s own private helpers are (via the shared,
    /// public <see cref="XamlDirectives"/>/<see cref="MarkupExtensionParser"/> parsing
    /// primitives) - the actual workspace-wide reference scan, where all the real complexity and
    /// correctness risk lives, is still reused wholesale via
    /// <see cref="DefinitionResolver.ReferencesAt"/> in <see cref="ResolveWorkspaceTargets"/>.
    /// </summary>
    private static LocatedIdentifier? Locate(XamlDocument doc, int caret)
    {
        if (doc.FindElementAt(caret) is not { } element)
        {
            return null;
        }

        if (DirectiveValueSpanAt(doc, element, caret, "Key") is { } keySpan)
        {
            return new LocatedIdentifier(SpanText(doc, keySpan), keySpan, RenameKind.ResourceKey);
        }

        if (DirectiveValueSpanAt(doc, element, caret, "Name") is { } nameSpan)
        {
            return new LocatedIdentifier(SpanText(doc, nameSpan), nameSpan, RenameKind.ElementName);
        }

        foreach (var attribute in element.Attributes)
        {
            if (ResourceKeyUsageSpanAt(attribute, caret) is { } usageSpan)
            {
                return new LocatedIdentifier(SpanText(doc, usageSpan), usageSpan, RenameKind.ResourceKey);
            }

            if (ElementNameUsageSpanAt(attribute, caret) is { } elementNameSpan)
            {
                return new LocatedIdentifier(SpanText(doc, elementNameSpan), elementNameSpan, RenameKind.ElementName);
            }

            if (StoryboardTargetNameSpanAt(attribute, caret) is { } targetNameSpan)
            {
                return new LocatedIdentifier(SpanText(doc, targetNameSpan), targetNameSpan, RenameKind.ElementName);
            }
        }

        return null;
    }

    private static string SpanText(XamlDocument doc, Span span)
    {
        string text = doc.Text ?? string.Empty;
        if (span.Start < 0 || span.Length < 0 || span.Start + span.Length > text.Length)
        {
            return string.Empty;
        }

        return text.Substring(span.Start, span.Length);
    }

    /// <summary>Mirrors <c>DefinitionResolver.FindDirectiveValueAt</c> exactly, but returns the
    /// VALUE's content span (quotes excluded, the "WellFormednessAnalyzer convention" every
    /// other span-producing feature in this codebase shares) instead of the value string.</summary>
    private static Span? DirectiveValueSpanAt(XamlDocument doc, IXmlElementSyntax element, int caret, string directiveLocalName)
    {
        var namespaces = doc.GetNamespaces(element);

        foreach (var attribute in element.Attributes)
        {
            if (XamlDirectives.DirectiveLocalName(namespaces, attribute) != directiveLocalName)
            {
                continue;
            }

            if (attribute.ValueNode is not { } valueNode || !Contains(valueNode.Span, caret))
            {
                continue;
            }

            return ContentSpan(valueNode);
        }

        return null;
    }

    /// <summary>Mirrors <c>DefinitionResolver.FindResourceKeyInMarkupExtension</c>: the innermost
    /// markup extension under the caret, when it's a <c>StaticResource</c>/<c>ThemeResource</c>
    /// usage, yields its positional argument's span.</summary>
    private static Span? ResourceKeyUsageSpanAt(XmlAttributeSyntax attribute, int caret)
    {
        var node = ParseMarkupExtensionAt(attribute, caret);
        if (node is null || !MarkupExtensionNames.IsResourceLookup(node.Name))
        {
            return null;
        }

        var positional = node.Members.FirstOrDefault(m => m.Name is null);
        return positional?.ValueSpan;
    }

    /// <summary>An <c>ElementName=K</c> member's value, when the caret sits inside K - searched
    /// from the attribute's OUTERMOST markup extension (not just the innermost-at-caret node,
    /// unlike <see cref="ResourceKeyUsageSpanAt"/>) since the member the caret is on need not be
    /// the same node <c>InnermostAt</c> would land on for a differently-shaped extension; walking
    /// every member (recursing into nested extensions) finds it regardless of nesting depth,
    /// mirroring <c>DefinitionResolver.CollectElementNameUsages</c>'s own recursive walk.</summary>
    private static Span? ElementNameUsageSpanAt(XmlAttributeSyntax attribute, int caret)
    {
        var root = ParseMarkupExtensionRoot(attribute);
        return root is null ? null : FindElementNameMemberSpan(root, caret);
    }

    private static Span? FindElementNameMemberSpan(MarkupExtensionNode node, int caret)
    {
        foreach (var member in node.Members)
        {
            if (member.Name == "ElementName" && member.StringValue is not null && member.ValueSpan.Contains(caret))
            {
                return member.ValueSpan;
            }

            if (member.NestedValue is { } nested && FindElementNameMemberSpan(nested, caret) is { } found)
            {
                return found;
            }
        }

        return null;
    }

    /// <summary>Mirrors <c>DefinitionResolver.NameReferences</c>'s <c>Storyboard.TargetName</c>
    /// rule exactly: the one idiomatic WinUI/Uno attached property that names an element by
    /// <c>x:Name</c> this way (see that method's doc comment for why a bare <c>Target=</c>
    /// attribute is deliberately NOT matched).</summary>
    private static Span? StoryboardTargetNameSpanAt(XmlAttributeSyntax attribute, int caret)
    {
        string localName = attribute.NameNode?.LocalName ?? string.Empty;
        if (localName != "Storyboard.TargetName")
        {
            return null;
        }

        if (attribute.ValueNode is not { } valueNode || !Contains(valueNode.Span, caret))
        {
            return null;
        }

        return ContentSpan(valueNode);
    }

    private static Span ContentSpan(XmlStringSyntax valueNode)
    {
        int contentStart = valueNode.StartQuoteToken?.Span.End ?? valueNode.Span.Start;
        int contentEnd = valueNode.EndQuoteToken?.Span.Start ?? valueNode.Span.End;
        return new Span(contentStart, Math.Max(0, contentEnd - contentStart));
    }

    private static MarkupExtensionNode? ParseMarkupExtensionAt(XmlAttributeSyntax attribute, int caret) =>
        ParseMarkupExtensionRoot(attribute)?.InnermostAt(caret);

    private static MarkupExtensionNode? ParseMarkupExtensionRoot(XmlAttributeSyntax attribute)
    {
        string value = attribute.Value ?? string.Empty;
        if (!MarkupExtensionParser.IsMarkupExtension(value) || attribute.ValueNode is not { } valueNode)
        {
            return null;
        }

        int contentStart = valueNode.StartQuoteToken?.Span.End ?? valueNode.Span.Start;
        return MarkupExtensionParser.Parse(value, contentStart);
    }

    private static bool Contains(TextSpan span, int offset) => offset >= span.Start && offset <= span.End;

    // ==== Workspace-wide scan (Rename) - delegates to DefinitionResolver.ReferencesAt ===========

    /// <summary>
    /// Every occurrence to rewrite, reusing <see cref="DefinitionResolver.ReferencesAt"/>
    /// wholesale. For a resource key, <paramref name="caret"/> already triggers it directly -
    /// <c>ReferencesAt</c>'s own rule fires from BOTH the <c>x:Key</c> declaration
    /// and a <c>{StaticResource}</c>/<c>{ThemeResource}</c> usage, the same two cases
    /// <see cref="Locate"/> recognizes for a resource key. An element name is only half-covered
    /// that way: <c>ReferencesAt</c>'s own rule fires from the <c>x:Name</c> declaration only,
    /// not from an <c>ElementName=</c>/<c>Storyboard.TargetName</c> usage (see its doc comment) -
    /// two of <see cref="Locate"/>'s five recognized cursor positions. Calling it directly at
    /// <paramref name="caret"/> in THAT situation returns empty (never partial - the declaration
    /// is always included in a real hit, so an empty result unambiguously means "not a
    /// declaration-triggered call"), so this falls back to re-locating the <c>x:Name</c>
    /// declaration itself (via <see cref="ProjectContext.Xaml"/>'s name index) and calling
    /// <c>ReferencesAt</c> AT that declaration's own offset instead - which does trigger, and (per
    /// its own rule) returns the complete declaration+usages set regardless of where in that
    /// set the original request actually started.
    /// </summary>
    private static IReadOnlyList<NavTarget> ResolveWorkspaceTargets(
        XamlDocument doc, int caret, LocatedIdentifier located, ProjectContext project, Func<string, string?>? textProvider)
    {
        var direct = DefinitionResolver.ReferencesAt(doc, caret, project, textProvider);
        if (direct.Count > 0 || located.Kind != RenameKind.ElementName)
        {
            return direct;
        }

        // The declaration FILE comes from the name index (that much is only a file path, and a
        // path does not go stale the way an offset does); the declaration's own OFFSET is then
        // re-found in that file's CURRENT text, since the index's offset was computed from disk
        // at scan time and the file may have unsaved edits above it - the same reason
        // DefinitionResolver.ReferencesAt no longer trusts index offsets when given a provider.
        var declaration = project.Xaml.Names.FirstOrDefault(n => n.Name == located.OldName);
        if (declaration is null || TextOf(declaration.FilePath, textProvider) is not { } declarationText)
        {
            return Array.Empty<NavTarget>();
        }

        var declarationDoc = XamlDocument.Parse(declarationText);
        if (FindNameDeclarationOffset(declarationDoc, located.OldName) is not { } declarationOffset)
        {
            return Array.Empty<NavTarget>();
        }

        return DefinitionResolver.ReferencesAt(declarationDoc, declarationOffset, project, textProvider);
    }

    /// <summary>The content offset of the first <c>x:Name="name"</c> declaration in
    /// <paramref name="doc"/>, or null when that text no longer declares it - the same
    /// <see cref="XamlDirectives"/> rule and the same "span strictly between the quotes"
    /// convention <c>XamlIndex.ValueOffset</c> uses, so this and the index agree on any file
    /// whose text has not changed since the scan.</summary>
    private static int? FindNameDeclarationOffset(XamlDocument doc, string name)
    {
        foreach (var element in doc.Descendants())
        {
            var namespaces = doc.GetNamespaces(element);

            foreach (var attribute in element.Attributes)
            {
                if (XamlDirectives.DirectiveLocalName(namespaces, attribute) != "Name" || attribute.Value != name)
                {
                    continue;
                }

                if (attribute.ValueNode is { } valueNode)
                {
                    return valueNode.StartQuoteToken?.Span.End ?? valueNode.Span.Start;
                }
            }
        }

        return null;
    }

    /// <summary><paramref name="filePath"/>'s current text: <paramref name="textProvider"/>'s
    /// answer when it has one (the editor's unsaved buffer), else the file on disk, else null for
    /// a missing/unreadable file - the same degradation convention as
    /// <c>DefinitionResolver.TryParse</c>.</summary>
    private static string? TextOf(string filePath, Func<string, string?>? textProvider)
    {
        try
        {
            return textProvider?.Invoke(filePath) ?? File.ReadAllText(filePath);
        }
        catch
        {
            return null;
        }
    }
}
