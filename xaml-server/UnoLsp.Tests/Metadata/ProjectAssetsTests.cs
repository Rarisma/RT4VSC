using UnoLsp.Metadata;

namespace UnoLsp.Tests.Metadata;

public class ProjectAssetsTests
{
    private static string WriteFixture()
    {
        var dir = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
        Directory.CreateDirectory(dir);

        var dllDir = Path.Combine(dir, "packages", "fake.controls", "1.0.0", "lib", "net8.0");
        Directory.CreateDirectory(dllDir);
        File.WriteAllBytes(Path.Combine(dllDir, "Fake.Controls.dll"), Array.Empty<byte>());

        var packagesFolder = Path.Combine(dir, "packages") + "/";
        var json = $$"""
            {
              "version": 3,
              "targets": {
                "net8.0": {
                  "Fake.Controls/1.0.0": { "type": "package", "compile": { "lib/net8.0/Fake.Controls.dll": {} } },
                  "Fake.Meta/1.0.0": { "type": "package", "compile": { "lib/netstandard2.0/_._": {} } }
                }
              },
              "packageFolders": { {{System.Text.Json.JsonSerializer.Serialize(packagesFolder)}}: {} }
            }
            """;

        var assetsPath = Path.Combine(dir, "project.assets.json");
        File.WriteAllText(assetsPath, json);
        return assetsPath;
    }

    [Fact]
    public void Resolves_compile_dlls_and_skips_placeholders()
    {
        var assetsPath = WriteFixture();

        var dlls = ProjectAssets.ResolveCompileAssemblies(assetsPath);

        var one = Assert.Single(dlls);
        Assert.EndsWith(Path.Combine("net8.0", "Fake.Controls.dll"), one);
    }

    [Fact]
    public void Skips_non_package_target_entries()
    {
        var dir = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
        Directory.CreateDirectory(dir);
        var packagesFolder = Path.Combine(dir, "packages") + "/";
        var json = $$"""
            {
              "version": 3,
              "targets": {
                "net8.0": {
                  "MyProject/1.0.0": { "type": "project", "compile": { "bin/MyProject.dll": {} } }
                }
              },
              "packageFolders": { {{System.Text.Json.JsonSerializer.Serialize(packagesFolder)}}: {} }
            }
            """;
        var assetsPath = Path.Combine(dir, "project.assets.json");
        File.WriteAllText(assetsPath, json);

        var dlls = ProjectAssets.ResolveCompileAssemblies(assetsPath);

        Assert.Empty(dlls);
    }

    [Fact]
    public void Missing_dll_on_disk_is_skipped_without_throwing()
    {
        var dir = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
        Directory.CreateDirectory(dir);
        Directory.CreateDirectory(Path.Combine(dir, "packages"));
        var packagesFolder = Path.Combine(dir, "packages") + "/";
        var json = $$"""
            {
              "version": 3,
              "targets": {
                "net8.0": {
                  "Ghost.Pkg/2.0.0": { "type": "package", "compile": { "lib/net8.0/Ghost.Pkg.dll": {} } }
                }
              },
              "packageFolders": { {{System.Text.Json.JsonSerializer.Serialize(packagesFolder)}}: {} }
            }
            """;
        var assetsPath = Path.Combine(dir, "project.assets.json");
        File.WriteAllText(assetsPath, json);

        var dlls = ProjectAssets.ResolveCompileAssemblies(assetsPath);

        Assert.Empty(dlls);
    }
}
