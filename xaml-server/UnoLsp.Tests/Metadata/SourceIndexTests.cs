using UnoLsp.Metadata;
using static UnoLsp.Tests.Metadata.MiniprojectFixture;

namespace UnoLsp.Tests.Metadata;

public class SourceIndexTests
{
    [Fact]
    public void SourceIndex_finds_partial_class_members_and_attached_dps()
    {
        var idx = SourceIndex.Scan(FixtureFiles("*.cs"));
        var badge = idx.GetType("Mini.App.Controls.Badge")!;
        Assert.Contains(badge.Members, m => m.Name == "Label" && m.TypeText == "string");
        Assert.Contains(badge.AttachedDps, m => m.Name == "Pulse");
        Assert.Contains("Control", badge.BaseTypeNames);
        var page = idx.GetType("Mini.App.MainPage")!;
        Assert.Contains(page.Members, m => m.Name == "Greeting");
    }

    [Fact]
    public void Partial_declarations_across_files_merge_into_one_type_with_first_seen_primary()
    {
        var dir = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
        Directory.CreateDirectory(dir);

        // "A.cs" sorts before "B.cs" ordinally, so A's declaration is the deterministic
        // "first-seen" primary (FilePath/Offset), regardless of directory enumeration order.
        var fileA = Path.Combine(dir, "A.cs");
        var fileB = Path.Combine(dir, "B.cs");
        File.WriteAllText(fileA, """
            namespace Merge.Test;
            public partial class Widget : Control
            {
                public string FromA { get; set; } = "";
            }
            """);
        File.WriteAllText(fileB, """
            namespace Merge.Test;
            public partial class Widget
            {
                public string FromB { get; set; } = "";
            }
            """);

        // Passed out of order on purpose - Scan must sort internally, not trust caller order.
        var idx = SourceIndex.Scan(new[] { fileB, fileA });

        var widget = idx.GetType("Merge.Test.Widget")!;
        Assert.Equal(fileA, widget.FilePath);
        Assert.Contains("Control", widget.BaseTypeNames);
        Assert.Contains(widget.Members, m => m.Name == "FromA" && m.FilePath == fileA);
        Assert.Contains(widget.Members, m => m.Name == "FromB" && m.FilePath == fileB);
    }

    [Fact]
    public void Nested_classes_are_not_indexed()
    {
        var dir = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
        Directory.CreateDirectory(dir);
        var file = Path.Combine(dir, "Nesting.cs");
        File.WriteAllText(file, """
            namespace Nest.Test;
            public class Outer
            {
                public string Visible { get; set; } = "";
                public class Inner
                {
                    public string Hidden { get; set; } = "";
                }
            }
            """);

        var idx = SourceIndex.Scan(new[] { file });

        Assert.NotNull(idx.GetType("Nest.Test.Outer"));
        Assert.Null(idx.GetType("Nest.Test.Outer.Inner"));
        Assert.Null(idx.GetType("Nest.Test.Inner"));
        Assert.DoesNotContain(idx.All(), t => t.FullName.Contains("Inner"));
    }

    [Fact]
    public void Rescan_reflects_added_and_removed_members()
    {
        var dir = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
        Directory.CreateDirectory(dir);
        var file = Path.Combine(dir, "Live.cs");
        File.WriteAllText(file, """
            namespace Live.Test;
            public partial class Thing
            {
                public string Old { get; set; } = "";
            }
            """);

        var idx = SourceIndex.Scan(new[] { file });
        Assert.Contains(idx.GetType("Live.Test.Thing")!.Members, m => m.Name == "Old");

        File.WriteAllText(file, """
            namespace Live.Test;
            public partial class Thing
            {
                public string New { get; set; } = "";
            }
            """);
        idx.Rescan(file);

        var thing = idx.GetType("Live.Test.Thing")!;
        Assert.DoesNotContain(thing.Members, m => m.Name == "Old");
        Assert.Contains(thing.Members, m => m.Name == "New");
    }

    // Regression test: a nested class's own RegisterAttached(...) call must
    // never leak into the OUTER class's AttachedDps - nested classes are skipped entirely (not
    // indexed under any name), so nothing from inside one should surface anywhere else either.
    // The outer class's own attached DP must still be detected correctly alongside the fix.
    [Fact]
    public void Nested_class_RegisterAttached_does_not_leak_into_outer_AttachedDps()
    {
        var dir = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
        Directory.CreateDirectory(dir);
        var file = Path.Combine(dir, "NestedDp.cs");
        File.WriteAllText(file, """
            namespace Nest.Dp;
            public partial class Outer
            {
                public static readonly DependencyProperty OuterProperty =
                    DependencyProperty.RegisterAttached("OuterOnly", typeof(bool), typeof(Outer), new PropertyMetadata(false));

                public class Inner
                {
                    public static readonly DependencyProperty InnerProperty =
                        DependencyProperty.RegisterAttached("InnerOnly", typeof(bool), typeof(Inner), new PropertyMetadata(false));
                }
            }
            """);

        var idx = SourceIndex.Scan(new[] { file });
        var outer = idx.GetType("Nest.Dp.Outer")!;

        Assert.Contains(outer.AttachedDps, m => m.Name == "OuterOnly");
        Assert.DoesNotContain(outer.AttachedDps, m => m.Name == "InnerOnly");
        Assert.Null(idx.GetType("Nest.Dp.Outer.Inner"));
        Assert.Null(idx.GetType("Nest.Dp.Inner"));
    }
}
