using UnoLsp.Metadata;

namespace UnoLsp.Tests.Metadata;

public class ProjectContextTests
{
    // Regression test: a synthetic catalog shaped exactly like the REAL Uno.UI.dll
    // surface (checked against the real package) - Microsoft.UI.Xaml.FrameworkElement's own
    // base-chain never reaches DependencyObject at all (there, DependencyObject is an interface
    // FrameworkElement/UIElement *implement*, not a base class - so its BaseTypeFullName chain
    // terminates at System.Object directly), yet a source type deriving (even transitively,
    // through Control) from FrameworkElement must still be recognized as a control candidate.
    [Fact]
    public void Source_type_deriving_from_Control_is_a_control_candidate_against_a_real_shaped_catalog()
    {
        var frameworkElement = new XamlTypeInfo
        {
            Name = "FrameworkElement",
            ClrNamespace = "Microsoft.UI.Xaml",
            BaseTypeFullName = "System.Object", // never reaches DependencyObject - real Uno shape
        };
        var control = new XamlTypeInfo
        {
            Name = "Control",
            ClrNamespace = "Microsoft.UI.Xaml.Controls",
            BaseTypeFullName = "Microsoft.UI.Xaml.FrameworkElement",
        };
        var catalog = MetadataCatalog.FromTypes(new[] { frameworkElement, control });

        var dir = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
        Directory.CreateDirectory(dir);
        var file = Path.Combine(dir, "MyBadge.cs");
        File.WriteAllText(file, """
            namespace My.App;
            public partial class MyBadge : Control
            {
                public string Label { get; set; } = "";
            }
            """);

        var ctx = new ProjectContext
        {
            CsprojPath = Path.Combine(dir, "My.csproj"),
            RootNamespace = "My.App",
            Assemblies = catalog,
            Sources = SourceIndex.Scan(new[] { file }),
            Xaml = XamlIndex.Scan(Array.Empty<string>()),
        };

        Assert.True(ctx.MetadataLoaded);

        var types = ctx.ResolveXmlNamespace("using:My.App").ToList();

        Assert.Contains(types, t => t.Name == "MyBadge" && t.Members.Any(m => m.Name == "Label"));
    }

    // Without the fix, the old rule (catalog type must literally derive from
    // "Microsoft.UI.Xaml.DependencyObject" via the class chain) would find nothing, since this
    // catalog - like the real one - has no class deriving from DependencyObject at all.
    [Fact]
    public void Source_type_deriving_from_unknown_base_is_not_a_control_candidate()
    {
        var frameworkElement = new XamlTypeInfo
        {
            Name = "FrameworkElement",
            ClrNamespace = "Microsoft.UI.Xaml",
            BaseTypeFullName = "System.Object",
        };
        var catalog = MetadataCatalog.FromTypes(new[] { frameworkElement });

        var dir = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
        Directory.CreateDirectory(dir);
        var file = Path.Combine(dir, "NotAControl.cs");
        File.WriteAllText(file, """
            namespace My.App;
            public class NotAControl : SomeRandomThing
            {
                public string Whatever { get; set; } = "";
            }
            """);

        var ctx = new ProjectContext
        {
            CsprojPath = Path.Combine(dir, "My.csproj"),
            RootNamespace = "My.App",
            Assemblies = catalog,
            Sources = SourceIndex.Scan(new[] { file }),
            Xaml = XamlIndex.Scan(Array.Empty<string>()),
        };

        var types = ctx.ResolveXmlNamespace("using:My.App").ToList();

        Assert.DoesNotContain(types, t => t.Name == "NotAControl");
    }

    // Regression test: ResolveXmlNamespace must never throw when Assemblies is
    // concurrently reassigned on another thread (e.g. WorkspaceIndexer.OnFileChanged reloading a
    // project's catalog after a fresh restore) mid-resolve. Before the fix, the method (and its
    // private helpers) re-read the Assemblies property multiple times after an initial null
    // check, so a toggle landing between two of those reads could turn a "not null" check into a
    // NullReferenceException a few lines later.
    [Fact]
    public async Task ResolveXmlNamespace_does_not_throw_when_Assemblies_is_concurrently_toggled()
    {
        var catalog = MetadataCatalog.FromTypes(new[]
        {
            new XamlTypeInfo { Name = "FrameworkElement", ClrNamespace = "Microsoft.UI.Xaml", BaseTypeFullName = "System.Object" },
            new XamlTypeInfo { Name = "Control", ClrNamespace = "Microsoft.UI.Xaml.Controls", BaseTypeFullName = "Microsoft.UI.Xaml.FrameworkElement" },
        });

        var dir = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
        Directory.CreateDirectory(dir);
        var file = Path.Combine(dir, "Race.cs");
        File.WriteAllText(file, """
            namespace Race.Test;
            public class Thing : Control
            {
                public string Prop { get; set; } = "";
            }
            """);

        var ctx = new ProjectContext
        {
            CsprojPath = Path.Combine(dir, "Race.csproj"),
            RootNamespace = "Race.Test",
            Assemblies = null,
            Sources = SourceIndex.Scan(new[] { file }),
            Xaml = XamlIndex.Scan(Array.Empty<string>()),
        };

        using var cts = new CancellationTokenSource();

        var toggleTask = Task.Run(() =>
        {
            while (!cts.IsCancellationRequested)
                ctx.Assemblies = ctx.Assemblies is null ? catalog : null;
        });

        var resolveTasks = Enumerable.Range(0, 1000).Select(_ => Task.Run(() =>
        {
            ctx.ResolveXmlNamespace("using:Race.Test").ToList();
            ctx.ResolveXmlNamespace("http://schemas.microsoft.com/winfx/2006/xaml/presentation").ToList();
        }));

        Exception? caught = null;
        try
        {
            await Task.WhenAll(resolveTasks);
        }
        catch (Exception ex)
        {
            caught = ex;
        }

        await cts.CancelAsync();
        await toggleTask;

        Assert.Null(caught);
    }

    // ---- EffectiveMembersOf --------------------------------------------------------

    private static ProjectContext BuildContext(MetadataCatalog? catalog, params (string FileName, string Code)[] files)
    {
        var dir = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
        Directory.CreateDirectory(dir);
        var paths = new List<string>();
        foreach (var (fileName, code) in files)
        {
            var path = Path.Combine(dir, fileName);
            File.WriteAllText(path, code);
            paths.Add(path);
        }

        return new ProjectContext
        {
            CsprojPath = Path.Combine(dir, "Test.csproj"),
            RootNamespace = "My.App",
            Assemblies = catalog,
            Sources = SourceIndex.Scan(paths),
            Xaml = XamlIndex.Scan(Array.Empty<string>()),
        };
    }

    private static MetadataCatalog FrameworkElementControlCatalog(params XamlMemberInfo[] extraFrameworkElementMembers)
    {
        var frameworkElement = new XamlTypeInfo
        {
            Name = "FrameworkElement",
            ClrNamespace = "Microsoft.UI.Xaml",
            BaseTypeFullName = "System.Object",
        };
        foreach (var member in extraFrameworkElementMembers)
        {
            frameworkElement.Members.Add(member);
        }

        var control = new XamlTypeInfo
        {
            Name = "Control",
            ClrNamespace = "Microsoft.UI.Xaml.Controls",
            BaseTypeFullName = "Microsoft.UI.Xaml.FrameworkElement",
        };

        return MetadataCatalog.FromTypes(new[] { frameworkElement, control });
    }

    [Fact]
    public void EffectiveMembersOf_combines_own_and_catalog_inherited_members()
    {
        var catalog = FrameworkElementControlCatalog(
            new XamlMemberInfo { Name = "Width", TypeFullName = "double" });

        var ctx = BuildContext(catalog, ("MyBadge.cs", """
            namespace My.App;
            public partial class MyBadge : Control
            {
                public string Label { get; set; } = "";
            }
            """));

        var members = ctx.EffectiveMembersOf("My.App.MyBadge");

        Assert.NotNull(members);
        Assert.Contains(members!, m => m.Name == "Label" && m.TypeFullName == "string");
        Assert.Contains(members!, m => m.Name == "Width" && m.TypeFullName == "double");
    }

    [Fact]
    public void EffectiveMembersOf_prefers_the_nearest_declaration_on_a_name_collision_with_the_catalog()
    {
        var catalog = FrameworkElementControlCatalog(); // Control itself carries no members
        var frameworkElement = catalog.TypesInClrNamespace("Microsoft.UI.Xaml").Single(t => t.Name == "FrameworkElement");
        frameworkElement.Members.Add(new XamlMemberInfo { Name = "Label", TypeFullName = "int" });

        var ctx = BuildContext(catalog, ("MyBadge.cs", """
            namespace My.App;
            public partial class MyBadge : Control
            {
                public string Label { get; set; } = "";
            }
            """));

        var members = ctx.EffectiveMembersOf("My.App.MyBadge");

        var label = Assert.Single(members!, m => m.Name == "Label");
        Assert.Equal("string", label.TypeFullName); // MyBadge's own declaration wins over FrameworkElement's
    }

    // Dedup across TWO source levels: Middle shadows Control's imagined "Label", and Leaf (the
    // element's own type) shadows Middle's - the nearest (most-derived) declaration always wins.
    [Fact]
    public void EffectiveMembersOf_prefers_the_nearest_declaration_across_multiple_source_levels()
    {
        var catalog = FrameworkElementControlCatalog();

        var ctx = BuildContext(
            catalog,
            ("Middle.cs", """
                namespace My.App;
                public class Middle : Control
                {
                    public string Label { get; set; } = "";
                    public int Extra { get; set; }
                }
                """),
            ("Leaf.cs", """
                namespace My.App;
                public class Leaf : Middle
                {
                    public bool Label { get; set; }
                }
                """));

        var members = ctx.EffectiveMembersOf("My.App.Leaf");

        Assert.NotNull(members);
        var label = Assert.Single(members!, m => m.Name == "Label");
        Assert.Equal("bool", label.TypeFullName); // Leaf's own wins over Middle's
        Assert.Contains(members!, m => m.Name == "Extra"); // Middle's own member is still inherited
    }

    [Fact]
    public void EffectiveMembersOf_is_null_when_the_base_chain_never_reaches_the_catalog()
    {
        var catalog = FrameworkElementControlCatalog(); // has "Control", but not "NoSuchBase"

        var ctx = BuildContext(catalog, ("Orphan.cs", """
            namespace My.App;
            public class Orphan : NoSuchBase
            {
                public string X { get; set; } = "";
            }
            """));

        Assert.Null(ctx.EffectiveMembersOf("My.App.Orphan"));
    }

    [Fact]
    public void EffectiveMembersOf_is_null_when_Assemblies_has_not_loaded_yet()
    {
        // "Control" WOULD resolve if Assemblies were loaded - the point is that a null catalog
        // alone is enough to make the picture incomplete, independent of the base name itself.
        var ctx = BuildContext(null, ("MyBadge.cs", """
            namespace My.App;
            public class MyBadge : Control
            {
                public string Label { get; set; } = "";
            }
            """));

        Assert.Null(ctx.EffectiveMembersOf("My.App.MyBadge"));
    }

    [Fact]
    public void EffectiveMembersOf_is_null_for_a_type_not_in_the_source_index()
    {
        var ctx = BuildContext(FrameworkElementControlCatalog());

        Assert.Null(ctx.EffectiveMembersOf("Nowhere.At.All"));
    }

    // A type can list more than one base name (SourceIndex captures a class-plus-interfaces base
    // list with no distinction - see ProjectContext.CollectEffectiveMembers' own doc comment). An
    // EARLIER name that resolves to a source type whose OWN chain fails to reach the catalog must
    // not leak that source type's members into the result once a LATER name succeeds.
    [Fact]
    public void EffectiveMembersOf_does_not_leak_members_from_an_earlier_failed_base_name()
    {
        var catalog = FrameworkElementControlCatalog(
            new XamlMemberInfo { Name = "Width", TypeFullName = "double" });

        var ctx = BuildContext(
            catalog,
            ("Failing.cs", """
                namespace My.App;
                public class Failing : NoSuchBase
                {
                    public string LeakedProp { get; set; } = "";
                }
                """),
            ("Weird.cs", """
                namespace My.App;
                public class Weird : Failing, Control
                {
                    public string Own { get; set; } = "";
                }
                """));

        var members = ctx.EffectiveMembersOf("My.App.Weird");

        Assert.NotNull(members);
        Assert.Contains(members!, m => m.Name == "Own");
        Assert.Contains(members!, m => m.Name == "Width"); // reached via the second base name, Control
        Assert.DoesNotContain(members!, m => m.Name == "LeakedProp"); // Failing's failed attempt
    }

    // The `visited` set guards the CURRENT path against a base-name cycle, so it
    // must contain exactly the types on that path. A failed sibling branch's names are not on it,
    // and are now rolled back with that branch's scratch dictionary: `Widget : Dead, Mid` explores
    // Dead (which dies at Ghost -> NoSuchBase) before Mid, and Mid's own chain names Ghost again.
    // With the branch's names left behind, Mid's walk meets an already-visited Ghost and reads it
    // as a cycle instead of re-deciding it on its own merits.
    //
    // Honest note: this exact shape came out right even before the rollback, and no shape was found
    // that didn't - the walk returns on the FIRST success, so every name a failed branch leaves
    // behind belongs to a walk that genuinely failed, and skipping it reaches the same verdict. The
    // rollback is what makes that a property of the algorithm rather than a coincidence of it, and
    // this test pins the sibling contract: a later base name is judged on its own chain, and only
    // the branch that reaches the catalog contributes members.
    [Fact]
    public void EffectiveMembersOf_re_decides_a_shared_base_after_an_earlier_sibling_branch_failed()
    {
        var catalog = FrameworkElementControlCatalog(
            new XamlMemberInfo { Name = "Width", TypeFullName = "double" });

        var ctx = BuildContext(
            catalog,
            ("Ghost.cs", """
                namespace My.App;
                public class Ghost : NoSuchBase
                {
                    public string GhostProp { get; set; } = "";
                }
                """),
            ("Dead.cs", """
                namespace My.App;
                public class Dead : Ghost
                {
                    public string DeadProp { get; set; } = "";
                }
                """),
            ("Mid.cs", """
                namespace My.App;
                public class Mid : Ghost, Control
                {
                    public string MidProp { get; set; } = "";
                }
                """),
            ("Widget.cs", """
                namespace My.App;
                public class Widget : Dead, Mid
                {
                    public string Own { get; set; } = "";
                }
                """));

        var members = ctx.EffectiveMembersOf("My.App.Widget");

        Assert.NotNull(members);
        Assert.Contains(members!, m => m.Name == "Own");      // Widget's own
        Assert.Contains(members!, m => m.Name == "MidProp");  // the base name that reached the catalog
        Assert.Contains(members!, m => m.Name == "Width");    // and what the catalog anchor inherits
        Assert.DoesNotContain(members!, m => m.Name == "DeadProp");  // failed branch
        Assert.DoesNotContain(members!, m => m.Name == "GhostProp"); // failed in both branches

        // Mid on its own reaches the catalog by exactly the same route, with no earlier sibling in
        // front of it - the two answers must agree, whatever order the walk happened to try.
        var midMembers = ctx.EffectiveMembersOf("My.App.Mid");
        Assert.NotNull(midMembers);
        Assert.Contains(midMembers!, m => m.Name == "Width");
        Assert.DoesNotContain(midMembers!, m => m.Name == "GhostProp");
    }

    // A base-name cycle between source types (malformed/adversarial input - "class A : B" and
    // "class B : A") must not hang the walk; it counts as "never reached the catalog".
    [Fact]
    public void EffectiveMembersOf_does_not_hang_on_a_cycle_between_source_types()
    {
        var ctx = BuildContext(
            FrameworkElementControlCatalog(),
            ("A.cs", "namespace My.App; public class A : B { public string X { get; set; } = \"\"; }"),
            ("B.cs", "namespace My.App; public class B : A { public string Y { get; set; } = \"\"; }"));

        Assert.Null(ctx.EffectiveMembersOf("My.App.A"));
    }

    // ---------------------------------------------------------------------------------------
    // Resolution across a <ProjectReference>. The fixture is the standard Uno
    // two-project layout - App (with the ProjectReference) + Lib (the shared class library).
    // ---------------------------------------------------------------------------------------

    // The headline case: a XAML file in the App binds xmlns:lib="using:Multi.Lib.Controls" and
    // must get the library's control, its property AND its RegisterAttached DP - none of which
    // live in the App's own SourceIndex. This works with no catalog at all (the degraded rung),
    // through the well-known-suffix fallback, exactly as a same-project source type does.
    [Fact]
    public async Task ResolveXmlNamespace_sees_control_types_from_a_referenced_project()
    {
        var app = await MultiprojectFixture.AppContextAsync();

        Assert.False(app.MetadataLoaded);
        Assert.Null(app.Sources.GetType("Multi.Lib.Controls.Gauge")); // not the App's own type

        var gauge = app.ResolveXmlNamespace("using:Multi.Lib.Controls").Single(t => t.Name == "Gauge");

        Assert.Equal("Multi.Lib.Controls", gauge.ClrNamespace);
        Assert.Contains(gauge.Members, m => m.Name == "Level" && !m.IsAttached);
        Assert.Contains(gauge.Members, m => m.Name == "Pulse" && m.IsAttached);
    }

    // The additive enumeration API for consumers that today walk `Sources.All()` directly
    // (CompletionEngine.SourceAttachedProperties is the one that matters): own-project types
    // first, then every referenced project's. `Sources` itself keeps its own-project-only
    // contract, so an un-switched consumer's behaviour is unchanged.
    [Fact]
    public async Task AllVisibleSourceTypes_spans_the_reference_closure_while_Sources_stays_own_project_only()
    {
        var app = await MultiprojectFixture.AppContextAsync();

        var visible = app.AllVisibleSourceTypes().Select(t => t.FullName).ToList();
        Assert.Contains("Multi.App.Controls.SuperGauge", visible);
        Assert.Contains("Multi.Lib.Controls.Gauge", visible);

        var own = app.Sources.All().Select(t => t.FullName).ToList();
        Assert.Contains("Multi.App.Controls.SuperGauge", own);
        Assert.DoesNotContain("Multi.Lib.Controls.Gauge", own);

        // The attached DP a completion/diagnostics consumer needs to offer "lib:Gauge.Pulse".
        var gauge = app.AllVisibleSourceTypes().Single(t => t.FullName == "Multi.Lib.Controls.Gauge");
        Assert.Contains(gauge.AttachedDps, dp => dp.Name == "Pulse");
    }

    // VisibleSources is the ordered backing list: the owning project's own index first (so an
    // own-project type always wins a simple-name collision), then the closure.
    [Fact]
    public async Task VisibleSources_and_VisibleXaml_put_the_owning_project_first()
    {
        var indexer = await MultiprojectFixture.IndexAsync();
        var app = indexer.ContextFor(MultiprojectFixture.AppMainPageXaml)!;
        var lib = indexer.ContextFor(MultiprojectFixture.LibGaugeSource)!;

        Assert.Equal(new[] { app.Sources, lib.Sources }, app.VisibleSources);
        Assert.Equal(new[] { app.Xaml, lib.Xaml }, app.VisibleXaml);
        Assert.Equal(new[] { lib.Sources }, lib.VisibleSources);
    }

    // App/Controls/SuperGauge.cs derives from the LIBRARY's Gauge, which in turn derives from a
    // catalog Control: one base-name chain crossing a project boundary on its way out to the
    // assemblies. Every level has to contribute - SuperGauge's own Boost, Gauge's Level (from the
    // other project) and FrameworkElement's inherited Width.
    [Fact]
    public async Task EffectiveMembersOf_walks_a_base_chain_that_crosses_a_project_reference()
    {
        var app = await MultiprojectFixture.AppContextAsync();
        app.Assemblies = TestCatalogs.WinUi;

        var members = app.EffectiveMembersOf("Multi.App.Controls.SuperGauge");

        Assert.NotNull(members);
        Assert.Contains(members!, m => m.Name == "Boost");   // own
        Assert.Contains(members!, m => m.Name == "Level");   // via the referenced project
        Assert.Contains(members!, m => m.Name == "Pulse");   // its attached DP, likewise
        Assert.Contains(members!, m => m.Name == "Width");   // and the catalog anchor's inherited
    }

    // The library's own type is reachable BY FULL NAME from the App too - EffectiveMembersOf's
    // entry lookup is a visible-sources lookup, not an own-index one.
    [Fact]
    public async Task EffectiveMembersOf_resolves_a_referenced_projects_type_by_full_name()
    {
        var app = await MultiprojectFixture.AppContextAsync();
        app.Assemblies = TestCatalogs.WinUi;

        var members = app.EffectiveMembersOf("Multi.Lib.Controls.Gauge");

        Assert.NotNull(members);
        Assert.Contains(members!, m => m.Name == "Level");
        Assert.Contains(members!, m => m.Name == "Width");
    }

    // Lib/Themes/Generic.xaml is where a real Uno library keeps its brushes; App.xaml merges it.
    // The App's resource-key view has to span the closure, while its OWN index still doesn't.
    [Fact]
    public async Task VisibleXaml_exposes_a_referenced_projects_resource_keys()
    {
        var app = await MultiprojectFixture.AppContextAsync();

        Assert.DoesNotContain(app.Xaml.Resources, r => r.Key == "LibBrush");
        Assert.Contains(app.VisibleXaml.SelectMany(x => x.Resources), r => r.Key == "LibBrush");
    }

    // Direction matters: a ProjectReference is one-way, so the library must never resolve a type
    // (or a base chain) that only exists in the App that consumes it.
    [Fact]
    public async Task A_referenced_project_does_not_see_the_referencing_projects_types()
    {
        var lib = await MultiprojectFixture.LibContextAsync();
        lib.Assemblies = TestCatalogs.WinUi;

        Assert.Empty(lib.ReferencedProjects);
        Assert.Empty(lib.ResolveXmlNamespace("using:Multi.App.Controls"));
        Assert.Null(lib.EffectiveMembersOf("Multi.App.Controls.SuperGauge"));

        // ...but its own type still resolves normally.
        Assert.Contains(lib.ResolveXmlNamespace("using:Multi.Lib.Controls"), t => t.Name == "Gauge");
    }
}
