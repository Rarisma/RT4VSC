namespace UnoLsp.Parsing;

/// <summary>Markup-extension names whose meaning several features share, so completion,
/// navigation, rename and semantic tokens agree on them.</summary>
public static class MarkupExtensionNames
{
    /// <summary>
    /// True for an extension whose first positional argument is a resource KEY:
    /// <c>{StaticResource}</c> (both dialects), WinUI's <c>{ThemeResource}</c> and Avalonia's
    /// <c>{DynamicResource}</c>.
    /// </summary>
    public static bool IsResourceLookup(string? name) =>
        name is "StaticResource" or "ThemeResource" or "DynamicResource";

    /// <summary>
    /// True for an Avalonia binding extension whose path is resolved against the nearest
    /// <c>x:DataType</c>: <c>{Binding}</c> (compiled when <c>x:CompileBindings</c> or the project
    /// default says so), <c>{CompiledBinding}</c> and <c>{ReflectionBinding}</c>.
    /// </summary>
    public static bool IsAvaloniaBinding(string? name) =>
        name is "Binding" or "CompiledBinding" or "ReflectionBinding";
}
