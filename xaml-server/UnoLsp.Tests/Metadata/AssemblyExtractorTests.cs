using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using UnoLsp.Metadata;

namespace UnoLsp.Tests.Metadata;

public class AssemblyExtractorTests
{
    private static string CompileFixture()
    {
        var code = """
            namespace Fixture.Controls;
            public abstract class UIElement { }
            public class Control : UIElement { public double Width { get; set; } public event System.EventHandler? Tapped; }
            public class Grid : Control {
                public static int GetRow(Control c) => 0;
                public static void SetRow(Control c, int v) { }
            }
            public enum Visibility { Visible, Collapsed }
            """;
        var comp = CSharpCompilation.Create("Fixture.Controls",
            new[] { CSharpSyntaxTree.ParseText(code) },
            new[] { MetadataReference.CreateFromFile(typeof(object).Assembly.Location),
                    MetadataReference.CreateFromFile(Path.Combine(Path.GetDirectoryName(typeof(object).Assembly.Location)!, "System.Runtime.dll")) },
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        var path = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName() + ".dll");
        Assert.True(comp.Emit(path).Success);
        return path;
    }

    [Fact]
    public void Extracts_types_members_attached_and_enums()
    {
        var types = AssemblyExtractor.Extract(CompileFixture()).ToList();
        var control = types.Single(t => t.Name == "Control");
        Assert.Contains(control.Members, m => m.Name == "Width" && !m.IsEvent);
        Assert.Contains(control.Members, m => m.Name == "Tapped" && m.IsEvent);
        Assert.Equal("Fixture.Controls.UIElement", control.BaseTypeFullName);
        var grid = types.Single(t => t.Name == "Grid");
        Assert.Contains(grid.Members, m => m.Name == "Row" && m.IsAttached);
        var vis = types.Single(t => t.Name == "Visibility");
        Assert.True(vis.IsEnum);
        Assert.Equal(new[] { "Visible", "Collapsed" }, vis.EnumValues);
        Assert.True(types.Single(t => t.Name == "UIElement").IsAbstract);
    }

    [Fact]
    public void Catalog_walks_inheritance_for_members_and_derives_from()
    {
        var types = AssemblyExtractor.Extract(CompileFixture()).ToList();
        var catalog = MetadataCatalog.FromTypes(types);
        var grid = types.Single(t => t.Name == "Grid");

        var allMembers = catalog.AllMembers(grid).ToList();
        Assert.Contains(allMembers, m => m.Name == "Width");
        Assert.Contains(allMembers, m => m.Name == "Row" && m.IsAttached);

        Assert.True(catalog.DerivesFrom(grid, "Fixture.Controls.UIElement"));
        Assert.False(catalog.DerivesFrom(grid, "Fixture.Controls.NotARealBase"));
    }

    [Fact]
    public void Corrupt_dll_returns_empty_without_throwing()
    {
        var path = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName() + ".dll");
        File.WriteAllBytes(path, new byte[] { 1, 2, 3, 4, 5, 6, 7, 8 });

        var types = AssemblyExtractor.Extract(path).ToList();

        Assert.Empty(types);
    }

    [Fact]
    public void Missing_dll_returns_empty_without_throwing()
    {
        var path = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName() + ".dll");

        var types = AssemblyExtractor.Extract(path).ToList();

        Assert.Empty(types);
    }

    [Fact]
    public void Doc_summary_xml_lands_on_type_and_property()
    {
        var code = """
            namespace Fixture.Docs;
            /// <summary>A docked control.</summary>
            public class DocControl {
                /// <summary>The width value.</summary>
                public double Width { get; set; }
            }
            """;
        var comp = CSharpCompilation.Create("Fixture.Docs",
            new[] { CSharpSyntaxTree.ParseText(code) },
            new[] { MetadataReference.CreateFromFile(typeof(object).Assembly.Location),
                    MetadataReference.CreateFromFile(Path.Combine(Path.GetDirectoryName(typeof(object).Assembly.Location)!, "System.Runtime.dll")) },
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

        var dllPath = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName() + ".dll");
        var xmlPath = Path.ChangeExtension(dllPath, ".xml");
        var emitResult = comp.Emit(dllPath, pdbPath: null, xmlDocPath: xmlPath);
        Assert.True(emitResult.Success);
        Assert.True(File.Exists(xmlPath));

        var types = AssemblyExtractor.Extract(dllPath).ToList();
        var docControl = types.Single(t => t.Name == "DocControl");

        Assert.Equal("A docked control.", docControl.DocSummary);
        var width = docControl.Members.Single(m => m.Name == "Width");
        Assert.Equal("The width value.", width.DocSummary);
    }

    // ---------------------------------------------------------------------------------------
    // ContentProperty extraction ([ContentProperty] custom attribute -> XamlTypeInfo.ContentProperty)
    // ---------------------------------------------------------------------------------------

    private static string CompileToDll(string assemblyName, string code, params string[] extraReferencePaths)
    {
        var references = new List<MetadataReference>
        {
            MetadataReference.CreateFromFile(typeof(object).Assembly.Location),
            MetadataReference.CreateFromFile(Path.Combine(Path.GetDirectoryName(typeof(object).Assembly.Location)!, "System.Runtime.dll")),
        };
        foreach (var extra in extraReferencePaths)
            references.Add(MetadataReference.CreateFromFile(extra));

        var comp = CSharpCompilation.Create(assemblyName,
            new[] { CSharpSyntaxTree.ParseText(code) },
            references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        var path = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName() + ".dll");
        var emitResult = comp.Emit(path);
        Assert.True(emitResult.Success, string.Join(Environment.NewLine, emitResult.Diagnostics));
        return path;
    }

    // Mirrors the real WinUI/Uno shape: a parameterless ctor plus a NAMED "Name" argument
    // (Uno declares Name as a public field, WinUI as a property - both are named arguments in
    // the attribute blob), with a WPF-style single-string ctor alongside for the positional case.
    private const string ContentPropertyFixtureCode = """
        namespace Microsoft.UI.Xaml.Markup
        {
            public sealed class ContentPropertyAttribute : System.Attribute
            {
                public string Name;
                public ContentPropertyAttribute() { }
                public ContentPropertyAttribute(string name) { Name = name; }
            }
        }
        namespace Fixture.Content
        {
            using Microsoft.UI.Xaml.Markup;

            [ContentProperty(Name = "Children")]
            public class Panel { public System.Collections.Generic.List<object> Children { get; } = new(); }

            public class StackPanel : Panel { }

            [ContentProperty("Content")]
            public class ContentControl { public object Content { get; set; } }

            public class Plain { public string Text { get; set; } }
        }
        """;

    [Fact]
    public void ContentProperty_named_Name_argument_is_extracted()
    {
        var types = AssemblyExtractor.Extract(CompileToDll("Fixture.Content", ContentPropertyFixtureCode)).ToList();

        Assert.Equal("Children", types.Single(t => t.Name == "Panel").ContentProperty);
    }

    [Fact]
    public void ContentProperty_positional_string_argument_is_extracted()
    {
        var types = AssemblyExtractor.Extract(CompileToDll("Fixture.Content", ContentPropertyFixtureCode)).ToList();

        Assert.Equal("Content", types.Single(t => t.Name == "ContentControl").ContentProperty);
    }

    [Fact]
    public void ContentProperty_is_null_when_no_attribute_is_present()
    {
        var types = AssemblyExtractor.Extract(CompileToDll("Fixture.Content", ContentPropertyFixtureCode)).ToList();
        var catalog = MetadataCatalog.FromTypes(types);
        var plain = types.Single(t => t.Name == "Plain");

        Assert.Null(plain.ContentProperty);
        Assert.Null(catalog.ContentPropertyOf(plain));
    }

    [Fact]
    public void ContentProperty_is_not_copied_onto_derived_type_but_catalog_walks_base_chain()
    {
        var types = AssemblyExtractor.Extract(CompileToDll("Fixture.Content", ContentPropertyFixtureCode)).ToList();
        var catalog = MetadataCatalog.FromTypes(types);
        var panel = types.Single(t => t.Name == "Panel");
        var stackPanel = types.Single(t => t.Name == "StackPanel");

        Assert.Null(stackPanel.ContentProperty);             // declared-only, like Members
        Assert.Equal("Children", catalog.ContentPropertyOf(stackPanel));
        Assert.Equal("Children", catalog.ContentPropertyOf(panel));
    }

    [Fact]
    public void ContentProperty_attribute_declared_in_another_assembly_is_resolved()
    {
        // Consumer assembly: the attribute ctor is a MemberReference whose parent is a
        // TypeReference (the usual shape for app code referencing Uno.UI), not a MethodDefinition.
        var attributeDll = CompileToDll("Fixture.Content", ContentPropertyFixtureCode);
        var code = """
            namespace Fixture.Consumer;
            [Microsoft.UI.Xaml.Markup.ContentProperty(Name = "Items")]
            public class ItemsHost : Fixture.Content.Panel { }
            """;

        var types = AssemblyExtractor.Extract(CompileToDll("Fixture.Consumer", code, attributeDll)).ToList();

        Assert.Equal("Items", types.Single(t => t.Name == "ItemsHost").ContentProperty);
    }

    [Fact]
    public void ContentProperty_attribute_with_unusual_constructor_shape_yields_null_without_throwing()
    {
        // A same-named attribute with Type / array / enum fixed args and an object-typed "Name":
        // none of it is a string, so no ContentProperty - but nothing throws, and decoding it
        // must not disturb extraction of the sibling types.
        var code = """
            namespace Weird.Markup
            {
                public enum Mode { A, B }
                public sealed class ContentPropertyAttribute : System.Attribute
                {
                    public object Name;
                    public ContentPropertyAttribute(System.Type t, int[] xs, Mode m) { }
                }
            }
            namespace Fixture.Weird
            {
                [global::Weird.Markup.ContentProperty(typeof(int), new[] { 1, 2 }, global::Weird.Markup.Mode.B, Name = 5)]
                public class Odd { public int Value { get; set; } }

                [global::Weird.Markup.ContentProperty(typeof(string), new int[0], global::Weird.Markup.Mode.A)]
                public class Odder { }

                public class Fine { }
            }
            """;

        var types = AssemblyExtractor.Extract(CompileToDll("Fixture.Weird", code)).ToList();

        var odd = types.Single(t => t.Name == "Odd");
        Assert.Null(odd.ContentProperty);
        Assert.Contains(odd.Members, m => m.Name == "Value");
        Assert.Null(types.Single(t => t.Name == "Odder").ContentProperty);
        Assert.Contains(types, t => t.Name == "Fine");
    }

    [Fact]
    public void Corrupt_ContentProperty_attribute_blob_leaves_null_and_keeps_extracting()
    {
        var path = CompileToDll("Fixture.Content", ContentPropertyFixtureCode);

        // Find Panel's [ContentProperty(Name = "Children")] blob via the metadata reader, locate
        // those exact bytes in the file, and overwrite them with garbage so DecodeValue throws
        // for Panel only.
        var blob = Array.Empty<byte>();
        using (var pe = new PEReader(File.OpenRead(path)))
        {
            var reader = pe.GetMetadataReader();
            foreach (var typeHandle in reader.TypeDefinitions)
            {
                var typeDef = reader.GetTypeDefinition(typeHandle);
                if (reader.GetString(typeDef.Name) != "Panel")
                    continue;

                foreach (var attrHandle in typeDef.GetCustomAttributes())
                {
                    var candidate = reader.GetBlobBytes(reader.GetCustomAttribute(attrHandle).Value);
                    if (candidate.AsSpan().IndexOf("Children"u8) >= 0)
                        blob = candidate;
                }
            }
        }
        Assert.NotEmpty(blob);

        var bytes = File.ReadAllBytes(path);
        var offset = bytes.AsSpan().IndexOf(blob);
        Assert.True(offset >= 0, "attribute blob bytes not found in the emitted dll");
        for (var i = 0; i < blob.Length; i++)
            bytes[offset + i] = 0xFF;
        File.WriteAllBytes(path, bytes);

        var types = AssemblyExtractor.Extract(path).ToList();

        var panel = types.Single(t => t.Name == "Panel");
        Assert.Null(panel.ContentProperty);
        Assert.Contains(panel.Members, m => m.Name == "Children");                 // the rest of Panel still extracted
        Assert.Equal("Content", types.Single(t => t.Name == "ContentControl").ContentProperty); // siblings unaffected
        Assert.Equal(4, types.Count(t => t.ClrNamespace == "Fixture.Content"));
    }
}
