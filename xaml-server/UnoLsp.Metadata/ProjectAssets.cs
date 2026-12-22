using System.Text.Json;

namespace UnoLsp.Metadata;

/// <summary>
/// Reads obj/project.assets.json (the NuGet restore output) and resolves the compile-time
/// assembly (dll) paths for the *first* target framework listed. Real Uno projects only ever
/// have one target in a normal (non-multi-targeted) restore; for a multi-targeted project we
/// take the first target as a pragmatic v1 choice rather than merging/union-ing all TFMs.
/// </summary>
public static class ProjectAssets
{
    public static IReadOnlyList<string> ResolveCompileAssemblies(string assetsJsonPath)
    {
        var result = new List<string>();

        using var stream = File.OpenRead(assetsJsonPath);
        using var document = JsonDocument.Parse(stream);
        var root = document.RootElement;

        if (!root.TryGetProperty("targets", out var targetsElement) || targetsElement.ValueKind != JsonValueKind.Object)
            return result;

        JsonProperty? firstTarget = null;
        foreach (var candidate in targetsElement.EnumerateObject())
        {
            firstTarget = candidate;
            break;
        }
        if (firstTarget is not { } target)
            return result;

        var packageFolders = new List<string>();
        if (root.TryGetProperty("packageFolders", out var packageFoldersElement) && packageFoldersElement.ValueKind == JsonValueKind.Object)
        {
            foreach (var folder in packageFoldersElement.EnumerateObject())
                packageFolders.Add(folder.Name.TrimEnd('/', '\\'));
        }

        foreach (var library in target.Value.EnumerateObject())
        {
            if (library.Value.ValueKind != JsonValueKind.Object)
                continue;

            // Only "package" entries resolve to on-disk NuGet packages. "project" (and any other
            // library-range) entries reference other projects in the solution, not packages under
            // packageFolders, and are out of scope for this task.
            if (!library.Value.TryGetProperty("type", out var typeElement) || typeElement.GetString() != "package")
                continue;

            if (!library.Value.TryGetProperty("compile", out var compileElement) || compileElement.ValueKind != JsonValueKind.Object)
                continue;

            // library.Name is "PackageId/Version".
            var idAndVersion = library.Name.Split('/', 2);
            if (idAndVersion.Length != 2)
                continue;

            var id = idAndVersion[0].ToLowerInvariant();
            var version = idAndVersion[1].ToLowerInvariant();

            foreach (var compileEntry in compileElement.EnumerateObject())
            {
                var relativePath = compileEntry.Name; // e.g. "lib/net8.0/Fake.Controls.dll" (always '/'-separated)
                var segments = relativePath.Split('/');
                if (segments.Length == 0)
                    continue;

                var fileName = segments[^1];
                if (fileName == "_._")
                    continue; // NuGet's "no assets here" placeholder

                var resolved = TryResolve(packageFolders, id, version, segments);
                if (resolved is not null)
                    result.Add(resolved);
            }
        }

        return result;
    }

    private static string? TryResolve(List<string> packageFolders, string id, string version, string[] relativeSegments)
    {
        foreach (var folder in packageFolders)
        {
            var pathParts = new string[3 + relativeSegments.Length];
            pathParts[0] = folder;
            pathParts[1] = id;
            pathParts[2] = version;
            Array.Copy(relativeSegments, 0, pathParts, 3, relativeSegments.Length);

            var candidate = Path.Combine(pathParts);
            if (File.Exists(candidate))
                return candidate;
        }

        return null;
    }
}
