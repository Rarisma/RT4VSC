using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace UnoLsp.Metadata;

public sealed record SourceMemberInfo(string Name, string TypeText, string FilePath, int Offset);

public sealed class SourceTypeInfo
{
    public required string FullName { get; init; }
    public required string FilePath { get; init; }      // primary (first-seen) declaration
    public required int Offset { get; init; }
    public List<string> BaseTypeNames { get; } = new();  // syntactic, unresolved
    public List<SourceMemberInfo> Members { get; } = new(); // public properties, merged across partials
    public List<SourceMemberInfo> AttachedDps { get; } = new(); // from DependencyProperty.RegisterAttached("Name", ...)
    public List<SourceMemberInfo> Events { get; } = new(); // public events (field-like or with add/remove), merged across partials
}

/// <summary>
/// A queryable, in-memory index over the class declarations found by a syntax-only (no
/// <see cref="CSharpCompilation"/>, no semantic model) Roslyn parse of a project's .cs files:
/// full type names, syntactic (unresolved) base-type names, public auto/expression-bodied
/// properties, and <c>DependencyProperty.RegisterAttached(...)</c> attached-property
/// declarations.
///
/// Partial classes are merged: every partial declaration of the same full name contributes its
/// BaseTypeNames/Members/AttachedDps into one shared <see cref="SourceTypeInfo"/>.
/// FullName/FilePath/Offset always come from the "first-seen" declaration - the input file list
/// is sorted (ordinal) once, up front, and every file's contributions are tracked separately, so
/// which physical declaration counts as "primary" is a deterministic function of file path, not
/// of filesystem enumeration order or of which file happened to be scanned/rescanned most
/// recently.
///
/// Nested classes are skipped entirely (not walked, not indexed under any name) - XAML can never
/// reference a nested class by tag name, so there's nothing useful to index for one.
///
/// Never throws: a missing/unreadable file or a parse-level surprise contributes nothing for
/// that file rather than propagating an exception (Roslyn's own parser is already
/// error-tolerant and never throws for malformed C#; the extra guard here is for I/O failures).
/// </summary>
public sealed class SourceIndex
{
    private readonly object _lock = new();

    // Every file this index has ever been asked to scan, kept sorted so file-declaration order
    // (and therefore "first-seen" primacy on a partial-class merge) is always deterministic.
    private readonly SortedSet<string> _files = new(StringComparer.Ordinal);

    // Raw per-file fragments, in document order within each file. Rescan(file) replaces exactly
    // one entry here (or removes it, if the file no longer exists) and nothing else.
    private readonly Dictionary<string, List<TypeFragment>> _fragmentsByFile = new(StringComparer.Ordinal);

    private Dictionary<string, SourceTypeInfo> _byFullName = new(StringComparer.Ordinal);

    private SourceIndex()
    {
    }

    public static SourceIndex Scan(IEnumerable<string> csFiles)
    {
        var index = new SourceIndex();
        foreach (var file in csFiles.Distinct(StringComparer.Ordinal).OrderBy(f => f, StringComparer.Ordinal))
        {
            index._files.Add(file);
            index._fragmentsByFile[file] = ScanFile(file);
        }

        index.Rebuild();
        return index;
    }

    public SourceTypeInfo? GetType(string fullName)
    {
        lock (_lock)
        {
            return _byFullName.TryGetValue(fullName, out var info) ? info : null;
        }
    }

    public IEnumerable<SourceTypeInfo> All()
    {
        lock (_lock)
        {
            return _byFullName.Values.ToList();
        }
    }

    /// <summary>Replaces <paramref name="csFile"/>'s contributions atomically: rescans it if it
    /// still exists on disk, or drops its contributions entirely if it doesn't (a delete).</summary>
    public void Rescan(string csFile)
    {
        lock (_lock)
        {
            if (File.Exists(csFile))
            {
                _files.Add(csFile);
                _fragmentsByFile[csFile] = ScanFile(csFile);
            }
            else
            {
                _files.Remove(csFile);
                _fragmentsByFile.Remove(csFile);
            }

            Rebuild();
        }
    }

    private void Rebuild()
    {
        var merged = new Dictionary<string, SourceTypeInfo>(StringComparer.Ordinal);

        foreach (var file in _files) // sorted -> deterministic "first-seen" order
        {
            if (!_fragmentsByFile.TryGetValue(file, out var fragments))
                continue;

            foreach (var fragment in fragments)
            {
                if (!merged.TryGetValue(fragment.FullName, out var info))
                {
                    info = new SourceTypeInfo
                    {
                        FullName = fragment.FullName,
                        FilePath = fragment.FilePath,
                        Offset = fragment.Offset,
                    };
                    merged[fragment.FullName] = info;
                }

                info.BaseTypeNames.AddRange(fragment.BaseTypeNames);
                info.Members.AddRange(fragment.Members);
                info.AttachedDps.AddRange(fragment.AttachedDps);
                info.Events.AddRange(fragment.Events);
            }
        }

        _byFullName = merged;
    }

    private static List<TypeFragment> ScanFile(string filePath)
    {
        try
        {
            var text = File.ReadAllText(filePath);
            var tree = CSharpSyntaxTree.ParseText(text, path: filePath);
            var root = tree.GetCompilationUnitRoot();

            var fragments = new List<TypeFragment>();
            WalkMembers(root.Members, string.Empty, filePath, fragments);
            return fragments;
        }
        catch
        {
            // Missing/unreadable file - never throw out of a scan; contribute nothing for it.
            return new List<TypeFragment>();
        }
    }

    private static void WalkMembers(SyntaxList<MemberDeclarationSyntax> members, string namespacePrefix, string filePath, List<TypeFragment> into)
    {
        foreach (var member in members)
        {
            switch (member)
            {
                // Covers both block-form ("namespace A { namespace B { ... } }") and
                // file-scoped ("namespace A.B;") namespaces uniformly, and nests to any depth.
                case BaseNamespaceDeclarationSyntax ns:
                    var name = ns.Name.ToString();
                    var combined = namespacePrefix.Length == 0 ? name : namespacePrefix + "." + name;
                    WalkMembers(ns.Members, combined, filePath, into);
                    break;

                case ClassDeclarationSyntax cls:
                    into.Add(BuildFragment(cls, namespacePrefix, filePath));
                    // Deliberately does NOT recurse into cls.Members: nested classes can't be
                    // referenced by XAML tag name, so they're skipped entirely - not indexed
                    // under any name, not even a qualified/nested one.
                    break;
            }
        }
    }

    private static TypeFragment BuildFragment(ClassDeclarationSyntax cls, string namespacePrefix, string filePath)
    {
        var className = cls.Identifier.Text;
        var fullName = namespacePrefix.Length == 0 ? className : namespacePrefix + "." + className;

        var fragment = new TypeFragment
        {
            FullName = fullName,
            FilePath = filePath,
            Offset = cls.Identifier.SpanStart,
        };

        if (cls.BaseList is { } baseList)
        {
            foreach (var baseType in baseList.Types)
                fragment.BaseTypeNames.Add(ExtractSimpleName(baseType.Type));
        }

        // Names of the class's own fields, so a property backed by a registered "XProperty"
        // field (WinUI's DependencyProperty, Avalonia's StyledProperty/DirectProperty) is indexed
        // even though its accessors have bodies (`get => GetValue(XProperty);`).
        var fieldNames = new HashSet<string>(
            cls.Members.OfType<FieldDeclarationSyntax>()
                .SelectMany(f => f.Declaration.Variables)
                .Select(v => v.Identifier.Text),
            StringComparer.Ordinal);

        foreach (var member in cls.Members)
        {
            if (member is PropertyDeclarationSyntax prop && IsIndexableProperty(prop, fieldNames))
            {
                fragment.Members.Add(new SourceMemberInfo(
                    prop.Identifier.Text,
                    prop.Type.ToString(),
                    filePath,
                    prop.Identifier.SpanStart));
            }
        }

        CollectAttachedDps(cls, filePath, fragment.AttachedDps);

        // Public events, so `PathSelected="OnPathSelected"` on a project control is a known member.
        foreach (var member in cls.Members)
        {
            if (!member.Modifiers.Any(SyntaxKind.PublicKeyword) || member.Modifiers.Any(SyntaxKind.StaticKeyword))
                continue;

            if (member is EventFieldDeclarationSyntax eventField)
            {
                foreach (var variable in eventField.Declaration.Variables)
                    fragment.Events.Add(new SourceMemberInfo(
                        variable.Identifier.Text, eventField.Declaration.Type.ToString(), filePath, variable.Identifier.SpanStart));
            }
            else if (member is EventDeclarationSyntax eventDecl)
            {
                fragment.Events.Add(new SourceMemberInfo(
                    eventDecl.Identifier.Text, eventDecl.Type.ToString(), filePath, eventDecl.Identifier.SpanStart));
            }
        }

        return fragment;
    }

    // "public auto/expression-bodied properties": a public property whose accessors are all
    // bodiless (`get;`/`set;` - a compiler-synthesized backing field) or whose value comes
    // entirely from an expression body (`=> expr`, implicitly get-only). A property with any
    // accessor that has a real block or expression body is a computed property, not a plain
    // data member, and is excluded.
    private static bool IsIndexableProperty(PropertyDeclarationSyntax prop, HashSet<string> fieldNames)
    {
        if (!prop.Modifiers.Any(SyntaxKind.PublicKeyword))
            return false;

        // A wrapper around a registered property object: its accessors have bodies, but it is
        // exactly the kind of member XAML sets.
        if (fieldNames.Contains(prop.Identifier.Text + "Property"))
            return true;

        if (prop.ExpressionBody is not null)
            return true;

        if (prop.AccessorList is { } accessors)
            return accessors.Accessors.All(a => a.Body is null && a.ExpressionBody is null);

        return false;
    }

    // Base-list identifiers: a generic base ("List<Foo>")
    // strips its type arguments ("List"); a qualified base ("Foo.Bar.Control") keeps only its
    // last segment ("Control"). The SIMPLE name is what's stored - never the full qualified
    // text - so downstream chain-walking (SourceTypeToXamlType) can match a base name against
    // other simple type names (both source types and catalog types) uniformly, without needing
    // to resolve `using` imports itself.
    private static string ExtractSimpleName(TypeSyntax type) => type switch
    {
        GenericNameSyntax generic => generic.Identifier.Text,
        QualifiedNameSyntax qualified => ExtractSimpleName(qualified.Right),
        AliasQualifiedNameSyntax aliasQualified => ExtractSimpleName(aliasQualified.Name),
        SimpleNameSyntax simple => simple.Identifier.Text,
        _ => type.ToString(),
    };

    // DependencyProperty.RegisterAttached("Name", ...) anywhere in the class body (field
    // initializer, static constructor, wherever) - matched by invoked-member name only, since a
    // syntax-only scan has no semantic model to confirm the receiver is actually
    // System.Windows.DependencyProperty/Microsoft.UI.Xaml.DependencyProperty. The first argument
    // must be a string literal, or a nameof(...) expression (whose argument's last identifier
    // segment is used as the name).
    //
    // Bounded exactly like WalkMembers - DescendantNodes' optional
    // descendIntoChildren predicate stops the walk from ever entering a NESTED
    // ClassDeclarationSyntax's own body, so a nested class's own RegisterAttached(...) call
    // can't leak into the outer class's AttachedDps (nested classes are skipped entirely - see
    // this class's doc comment). Plain cls.DescendantNodes() (no predicate) does not have this
    // boundary and leaks nested-class attached DPs into the outer type.
    private static void CollectAttachedDps(ClassDeclarationSyntax cls, string filePath, List<SourceMemberInfo> into)
    {
        var invocations = cls
            .DescendantNodes(descendIntoChildren: n => n == cls || n is not ClassDeclarationSyntax)
            .OfType<InvocationExpressionSyntax>();

        foreach (var invocation in invocations)
        {
            var methodName = invocation.Expression switch
            {
                MemberAccessExpressionSyntax member => member.Name.Identifier.Text,
                SimpleNameSyntax simple => simple.Identifier.Text, // RegisterAttached(...) / RegisterAttached<...>(...)
                _ => null,
            };
            if (methodName != "RegisterAttached")
                continue;

            var args = invocation.ArgumentList.Arguments;
            if (args.Count == 0)
                continue;

            var name = ExtractAttachedName(args[0].Expression);
            if (name is null)
                continue;

            // Avalonia: AvaloniaProperty.RegisterAttached<TOwner, THost, TValue>("Name") - the
            // value type is the LAST generic argument. WinUI: RegisterAttached("Name", typeof(T), ...).
            var calledName = invocation.Expression is MemberAccessExpressionSyntax access
                ? access.Name
                : invocation.Expression as SimpleNameSyntax;
            var typeText = calledName is GenericNameSyntax generic && generic.TypeArgumentList.Arguments.Count > 0
                ? generic.TypeArgumentList.Arguments[^1].ToString()
                : ExtractAttachedTypeText(args);

            // "Member Offset = the identifier token's span start": for an attached DP this is
            // the identifier of the field it's assigned to (e.g. "PulseProperty" in
            // `public static readonly DependencyProperty PulseProperty = ...RegisterAttached(...)`)
            // - the position a go-to-definition/hover should land on. When the RegisterAttached
            // call isn't itself a field initializer (an unusual style), fall back to the
            // invocation's own span start.
            var offset = FindEnclosingDeclaratorIdentifierOffset(invocation, cls) ?? invocation.SpanStart;

            into.Add(new SourceMemberInfo(name, typeText, filePath, offset));
        }
    }

    private static string? ExtractAttachedName(ExpressionSyntax argExpr)
    {
        if (argExpr is LiteralExpressionSyntax lit && lit.IsKind(SyntaxKind.StringLiteralExpression))
            return lit.Token.ValueText;

        if (argExpr is InvocationExpressionSyntax { Expression: IdentifierNameSyntax { Identifier.Text: "nameof" } } nameofCall
            && nameofCall.ArgumentList.Arguments.Count == 1)
        {
            return nameofCall.ArgumentList.Arguments[0].Expression switch
            {
                IdentifierNameSyntax id => id.Identifier.Text,
                MemberAccessExpressionSyntax member => member.Name.Identifier.Text,
                _ => null,
            };
        }

        return null;
    }

    // RegisterAttached's 2nd argument is conventionally `typeof(T)`; when present, its syntactic
    // type text ("bool", "double", ...) is a far more useful TypeText than a hardcoded fallback -
    // consistent with how Members' TypeText is the raw source syntax text of the property type.
    private static string ExtractAttachedTypeText(SeparatedSyntaxList<ArgumentSyntax> args) =>
        args.Count >= 2 && args[1].Expression is TypeOfExpressionSyntax typeOf
            ? typeOf.Type.ToString()
            : "object";

    private static int? FindEnclosingDeclaratorIdentifierOffset(SyntaxNode node, ClassDeclarationSyntax boundary)
    {
        for (var current = node.Parent; current is not null && current != boundary; current = current.Parent)
        {
            if (current is VariableDeclaratorSyntax declarator)
                return declarator.Identifier.SpanStart;
        }

        return null;
    }

    private sealed class TypeFragment
    {
        public required string FullName { get; init; }
        public required string FilePath { get; init; }
        public required int Offset { get; init; }
        public List<string> BaseTypeNames { get; } = new();
        public List<SourceMemberInfo> Members { get; } = new();
        public List<SourceMemberInfo> AttachedDps { get; } = new();
        public List<SourceMemberInfo> Events { get; } = new();
    }
}
