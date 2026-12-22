using System.Text;
using Microsoft.Language.Xml;
using UnoLsp.Metadata;
using UnoLsp.Parsing;

namespace UnoLsp.Features.Hover;

/// <summary>What to show for a hover, and which span of the document to highlight while showing
/// it. <see cref="Markdown"/> is LSP <c>MarkupKind.Markdown</c>: a fenced signature line followed
/// by an optional prose paragraph.</summary>
public sealed record HoverResult(string Markdown, Span Span);

/// <summary>
/// The pure half of <c>textDocument/hover</c>. Three things in a XAML document are worth
/// explaining, and nothing else gets a popup:
///
/// <list type="bullet">
/// <item>an element name -&gt; the type's full name and its XML-doc summary;</item>
/// <item>an attribute name -&gt; the member's type and summary (instance or attached);</item>
/// <item>a markup-extension name -&gt; a one-line description from a static table.</item>
/// </list>
///
/// Extracted out of the LSP handler so the interesting logic is testable without an LSP harness
/// (the codebase has none) - <c>UnoLsp.Server.HoverHandler</c> is a thin adapter that maps
/// <see cref="HoverResult"/> onto the protocol type and nothing more.
///
/// Silence over noise, exactly like completion and diagnostics: anything that cannot be resolved
/// returns null rather than a guess. Hovering is involuntary - the popup appears just from moving
/// the mouse - so a confidently wrong one is worse here than almost anywhere else.
///
/// Never throws.
/// </summary>
public static class HoverBuilder
{
    /// <summary>
    /// One line each, plain text. Static because these are language/framework constructs that
    /// exist whether or not any assembly was ever resolved - the same reasoning behind
    /// <c>CompletionEngine</c>'s markup-extension name list, which this table mirrors entry for
    /// entry.
    /// </summary>
    private static readonly IReadOnlyDictionary<string, string> MarkupExtensionDescriptions =
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["Binding"] = "Binds this property to a path on the element's DataContext, re-evaluated at runtime as the source changes.",
            ["x:Bind"] = "Compiled binding to a property, field, or method on the page (or its x:DataType), resolved at compile time.",
            ["StaticResource"] = "Looks up a resource by key once, when the XAML is loaded.",
            ["ThemeResource"] = "Looks up a resource by key and re-evaluates it whenever the app's theme changes.",
            ["TemplateBinding"] = "Inside a ControlTemplate, binds this property to a property of the templated parent control.",
            ["x:Null"] = "The null value.",
            ["CustomResource"] = "Looks up a resource through the application's CustomXamlResourceLoader rather than the XAML resource dictionaries.",

            // Avalonia
            ["CompiledBinding"] = "Avalonia compiled binding: the path is checked at build time against the nearest x:DataType.",
            ["ReflectionBinding"] = "Avalonia reflection binding: the path is resolved at runtime by reflection, even where bindings are compiled by default.",
            ["DynamicResource"] = "Looks up a resource by key and keeps tracking it, so the value updates when the resource (or theme variant) changes.",
            ["RelativeSource"] = "Selects the binding source relative to the target: Self, TemplatedParent, DataContext, or an ancestor by type.",
            ["x:Static"] = "The value of a static property, field, or enum member: {x:Static local:Type.Member}.",
            ["x:Type"] = "A System.Type object for the named XAML type.",
            ["x:True"] = "The boolean value true.",
            ["x:False"] = "The boolean value false.",
            ["OnPlatform"] = "Picks a value by operating system (Windows, macOS, Linux, Android, iOS, Browser), with Default as the fallback.",
            ["OnFormFactor"] = "Picks a value by device form factor (Desktop, Mobile), with Default as the fallback.",
        };

    /// <param name="project">The document's project context, or null when the workspace has not
    /// been indexed (or the document sits outside every known .csproj). A null project still
    /// yields markup-extension hovers - that table needs no metadata - but no element or member
    /// hovers, which do.</param>
    public static HoverResult? Build(XamlDocument doc, int offset, ProjectContext? project)
    {
        try
        {
            if (doc is null)
            {
                return null;
            }

            int caret = Math.Clamp(offset, 0, (doc.Text ?? string.Empty).Length);

            if (doc.FindElementAt(caret) is not { } element)
            {
                return null;
            }

            foreach (var attribute in element.Attributes)
            {
                if (attribute.NameNode is { } attributeName && Contains(attributeName.Span, caret))
                {
                    return ForAttribute(doc, element, attribute, project);
                }

                if (ForMarkupExtension(attribute, caret) is { } extensionHover)
                {
                    return extensionHover;
                }
            }

            return ForElement(doc, element, caret, project);
        }
        catch
        {
            // A hover fires on mouse movement, many times a second; a failed request surfaces in
            // VS Code as an error toast. No popup is always the better answer.
            return null;
        }
    }

    // ---- Element names --------------------------------------------------------------------

    private static HoverResult? ForElement(XamlDocument doc, IXmlElementSyntax element, int caret, ProjectContext? project)
    {
        var nameNode = NameNodeAt(element, caret);
        if (nameNode is null || project is null)
        {
            return null;
        }

        string prefix = nameNode.Prefix ?? string.Empty;
        string localName = nameNode.LocalName ?? string.Empty;

        // A property element ("Grid.RowDefinitions") names a member of its parent, not a type -
        // resolving it needs the owner-side path this builder deliberately does not attempt.
        if (localName.Length == 0 || localName.Contains('.'))
        {
            return null;
        }

        string? uri = doc.GetNamespaces(element).UriFor(prefix);
        if (uri is null)
        {
            return null;
        }

        var type = project.ResolveXmlNamespace(uri).FirstOrDefault(t => t.Name == localName);
        return type is null ? null : new HoverResult(Markdown(type.FullName, type.DocSummary), ToSpan(nameNode.Span));
    }

    /// <summary>The name node the caret is actually on: an element's start-tag name, or - for a
    /// paired element - its end-tag name, which is a separate token with its own span.</summary>
    private static XmlNameSyntax? NameNodeAt(IXmlElementSyntax element, int caret)
    {
        if (element.NameNode is { } startName && Contains(startName.Span, caret))
        {
            return startName;
        }

        if (element is XmlElementSyntax paired && paired.EndTag?.NameNode is { } endName && Contains(endName.Span, caret))
        {
            return endName;
        }

        return null;
    }

    // ---- Attribute names ------------------------------------------------------------------

    private static HoverResult? ForAttribute(
        XamlDocument doc, IXmlElementSyntax element, XmlAttributeSyntax attribute, ProjectContext? project)
    {
        if (project is null)
        {
            return null;
        }

        string prefix = attribute.NameNode?.Prefix ?? string.Empty;
        string localName = attribute.NameNode?.LocalName ?? string.Empty;
        var span = ToSpan(attribute.NameNode!.Span);

        var namespaces = doc.GetNamespaces(element);
        string? uri = namespaces.UriFor(prefix);

        // xmlns declarations and the x:/mc: directives are not members of anything.
        if (prefix == "xmlns" || (prefix.Length == 0 && localName == "xmlns") ||
            uri is null || uri == UnoNamespaces.Xaml || uri == UnoNamespaces.MarkupCompat)
        {
            return null;
        }

        int dot = localName.LastIndexOf('.');
        if (dot > 0)
        {
            var owner = project.ResolveXmlNamespace(uri).FirstOrDefault(t => t.Name == localName[..dot]);
            var attached = owner is null
                ? null
                : MembersOf(project, owner).FirstOrDefault(m => m.Name == localName[(dot + 1)..] && (m.IsAttached || m.IsAlsoAttached));

            return attached is null
                ? null
                : new HoverResult(Markdown(localName + " : " + attached.TypeFullName, attached.DocSummary), span);
        }

        if (prefix.Length > 0)
        {
            return null; // the only prefixed member spelling in XAML is "prefix:Owner.Name"
        }

        string elementPrefix = element.NameNode?.Prefix ?? string.Empty;
        string? elementUri = namespaces.UriFor(elementPrefix);
        var type = elementUri is null
            ? null
            : project.ResolveXmlNamespace(elementUri).FirstOrDefault(t => t.Name == (element.NameNode?.LocalName ?? string.Empty));

        var member = type is null ? null : MembersOf(project, type).FirstOrDefault(m => m.Name == localName);
        return member is null
            ? null
            : new HoverResult(Markdown(localName + " : " + member.TypeFullName, member.DocSummary), span);
    }

    // ---- Markup-extension names -----------------------------------------------------------

    private static HoverResult? ForMarkupExtension(XmlAttributeSyntax attribute, int caret)
    {
        string value = attribute.Value ?? string.Empty;
        if (!MarkupExtensionParser.IsMarkupExtension(value) || attribute.ValueNode is not { } valueNode)
        {
            return null;
        }

        // The unquoted content's document offset - the same coordinate space
        // MarkupExtensionParser.Parse's baseOffset expects, since `value` IS that content.
        int contentStart = valueNode.StartQuoteToken?.Span.End ?? valueNode.Span.Start;

        var node = MarkupExtensionParser.Parse(value, contentStart)?.InnermostAt(caret);
        if (node is null || !node.NameSpan.Contains(caret))
        {
            return null;
        }

        return MarkupExtensionDescriptions.TryGetValue(node.Name, out var description)
            ? new HoverResult(Markdown("{" + node.Name + "}", description), node.NameSpan)
            : null;
    }

    // ---- Shared -----------------------------------------------------------------------------

    /// <summary>Declared + inherited members when a catalog is loaded, declared members only when
    /// it isn't - the same degradation <c>CompletionEngine.MembersOf</c> applies, so hover and
    /// completion never disagree about what a type has.</summary>
    private static IEnumerable<XamlMemberInfo> MembersOf(ProjectContext project, XamlTypeInfo type) =>
        project.Assemblies is { } catalog ? catalog.AllMembers(type) : type.Members;

    private static string Markdown(string signature, string? summary)
    {
        var builder = new StringBuilder();
        builder.Append("```xaml\n").Append(signature).Append("\n```");

        if (!string.IsNullOrWhiteSpace(summary))
        {
            builder.Append("\n\n").Append(summary!.Trim());
        }

        return builder.ToString();
    }

    private static bool Contains(TextSpan span, int offset) => offset >= span.Start && offset <= span.End;

    private static Span ToSpan(TextSpan span) => new(span.Start, span.Length);
}
