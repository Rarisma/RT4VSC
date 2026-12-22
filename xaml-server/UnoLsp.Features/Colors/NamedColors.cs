namespace UnoLsp.Features.Colors;

/// <summary>
/// The 141 named colors WinUI's <c>Microsoft.UI.Colors</c> static class exposes - identical, name
/// for name and value for value, to the CSS/X11 extended color keyword table (the same set WPF's
/// <c>System.Windows.Media.Colors</c> and UWP's <c>Windows.UI.Colors</c> also expose). No "grey"
/// spelling variants and no CSS4-only <c>RebeccaPurple</c> - WinUI's table predates that addition
/// and never carried the alternate spellings its WPF/UWP ancestors didn't either.
///
/// <see cref="ByName"/> is looked up case-insensitively (XAML color literals are), but each entry
/// is stored under its canonical PascalCase spelling - the exact form <c>ColorExtractor</c> offers
/// back as a <c>colorPresentation</c> label - since <see cref="Dictionary{TKey,TValue}"/>
/// enumeration and <c>TryGetValue</c> both preserve the ORIGINAL key text regardless of the
/// comparer used to look it up.
///
/// <see cref="ByColor"/> is the reverse index: the canonical name for an exact RGBA value, used to
/// offer a named presentation only when one truly round-trips. Built once, from
/// <see cref="ByName"/>, with first-insertion-wins on any accidental duplicate value (none exist
/// in this table, but the guard costs nothing).
/// </summary>
public static class NamedColors
{
    public static readonly IReadOnlyDictionary<string, RgbaColor> ByName =
        new Dictionary<string, RgbaColor>(StringComparer.OrdinalIgnoreCase)
        {
            ["AliceBlue"] = new RgbaColor(0xF0, 0xF8, 0xFF, 0xFF),
            ["AntiqueWhite"] = new RgbaColor(0xFA, 0xEB, 0xD7, 0xFF),
            ["Aqua"] = new RgbaColor(0x00, 0xFF, 0xFF, 0xFF),
            ["Aquamarine"] = new RgbaColor(0x7F, 0xFF, 0xD4, 0xFF),
            ["Azure"] = new RgbaColor(0xF0, 0xFF, 0xFF, 0xFF),
            ["Beige"] = new RgbaColor(0xF5, 0xF5, 0xDC, 0xFF),
            ["Bisque"] = new RgbaColor(0xFF, 0xE4, 0xC4, 0xFF),
            ["Black"] = new RgbaColor(0x00, 0x00, 0x00, 0xFF),
            ["BlanchedAlmond"] = new RgbaColor(0xFF, 0xEB, 0xCD, 0xFF),
            ["Blue"] = new RgbaColor(0x00, 0x00, 0xFF, 0xFF),
            ["BlueViolet"] = new RgbaColor(0x8A, 0x2B, 0xE2, 0xFF),
            ["Brown"] = new RgbaColor(0xA5, 0x2A, 0x2A, 0xFF),
            ["BurlyWood"] = new RgbaColor(0xDE, 0xB8, 0x87, 0xFF),
            ["CadetBlue"] = new RgbaColor(0x5F, 0x9E, 0xA0, 0xFF),
            ["Chartreuse"] = new RgbaColor(0x7F, 0xFF, 0x00, 0xFF),
            ["Chocolate"] = new RgbaColor(0xD2, 0x69, 0x1E, 0xFF),
            ["Coral"] = new RgbaColor(0xFF, 0x7F, 0x50, 0xFF),
            ["CornflowerBlue"] = new RgbaColor(0x64, 0x95, 0xED, 0xFF),
            ["Cornsilk"] = new RgbaColor(0xFF, 0xF8, 0xDC, 0xFF),
            ["Crimson"] = new RgbaColor(0xDC, 0x14, 0x3C, 0xFF),
            ["Cyan"] = new RgbaColor(0x00, 0xFF, 0xFF, 0xFF),
            ["DarkBlue"] = new RgbaColor(0x00, 0x00, 0x8B, 0xFF),
            ["DarkCyan"] = new RgbaColor(0x00, 0x8B, 0x8B, 0xFF),
            ["DarkGoldenrod"] = new RgbaColor(0xB8, 0x86, 0x0B, 0xFF),
            ["DarkGray"] = new RgbaColor(0xA9, 0xA9, 0xA9, 0xFF),
            ["DarkGreen"] = new RgbaColor(0x00, 0x64, 0x00, 0xFF),
            ["DarkKhaki"] = new RgbaColor(0xBD, 0xB7, 0x6B, 0xFF),
            ["DarkMagenta"] = new RgbaColor(0x8B, 0x00, 0x8B, 0xFF),
            ["DarkOliveGreen"] = new RgbaColor(0x55, 0x6B, 0x2F, 0xFF),
            ["DarkOrange"] = new RgbaColor(0xFF, 0x8C, 0x00, 0xFF),
            ["DarkOrchid"] = new RgbaColor(0x99, 0x32, 0xCC, 0xFF),
            ["DarkRed"] = new RgbaColor(0x8B, 0x00, 0x00, 0xFF),
            ["DarkSalmon"] = new RgbaColor(0xE9, 0x96, 0x7A, 0xFF),
            ["DarkSeaGreen"] = new RgbaColor(0x8F, 0xBC, 0x8F, 0xFF),
            ["DarkSlateBlue"] = new RgbaColor(0x48, 0x3D, 0x8B, 0xFF),
            ["DarkSlateGray"] = new RgbaColor(0x2F, 0x4F, 0x4F, 0xFF),
            ["DarkTurquoise"] = new RgbaColor(0x00, 0xCE, 0xD1, 0xFF),
            ["DarkViolet"] = new RgbaColor(0x94, 0x00, 0xD3, 0xFF),
            ["DeepPink"] = new RgbaColor(0xFF, 0x14, 0x93, 0xFF),
            ["DeepSkyBlue"] = new RgbaColor(0x00, 0xBF, 0xFF, 0xFF),
            ["DimGray"] = new RgbaColor(0x69, 0x69, 0x69, 0xFF),
            ["DodgerBlue"] = new RgbaColor(0x1E, 0x90, 0xFF, 0xFF),
            ["Firebrick"] = new RgbaColor(0xB2, 0x22, 0x22, 0xFF),
            ["FloralWhite"] = new RgbaColor(0xFF, 0xFA, 0xF0, 0xFF),
            ["ForestGreen"] = new RgbaColor(0x22, 0x8B, 0x22, 0xFF),
            ["Fuchsia"] = new RgbaColor(0xFF, 0x00, 0xFF, 0xFF),
            ["Gainsboro"] = new RgbaColor(0xDC, 0xDC, 0xDC, 0xFF),
            ["GhostWhite"] = new RgbaColor(0xF8, 0xF8, 0xFF, 0xFF),
            ["Gold"] = new RgbaColor(0xFF, 0xD7, 0x00, 0xFF),
            ["Goldenrod"] = new RgbaColor(0xDA, 0xA5, 0x20, 0xFF),
            ["Gray"] = new RgbaColor(0x80, 0x80, 0x80, 0xFF),
            ["Green"] = new RgbaColor(0x00, 0x80, 0x00, 0xFF),
            ["GreenYellow"] = new RgbaColor(0xAD, 0xFF, 0x2F, 0xFF),
            ["Honeydew"] = new RgbaColor(0xF0, 0xFF, 0xF0, 0xFF),
            ["HotPink"] = new RgbaColor(0xFF, 0x69, 0xB4, 0xFF),
            ["IndianRed"] = new RgbaColor(0xCD, 0x5C, 0x5C, 0xFF),
            ["Indigo"] = new RgbaColor(0x4B, 0x00, 0x82, 0xFF),
            ["Ivory"] = new RgbaColor(0xFF, 0xFF, 0xF0, 0xFF),
            ["Khaki"] = new RgbaColor(0xF0, 0xE6, 0x8C, 0xFF),
            ["Lavender"] = new RgbaColor(0xE6, 0xE6, 0xFA, 0xFF),
            ["LavenderBlush"] = new RgbaColor(0xFF, 0xF0, 0xF5, 0xFF),
            ["LawnGreen"] = new RgbaColor(0x7C, 0xFC, 0x00, 0xFF),
            ["LemonChiffon"] = new RgbaColor(0xFF, 0xFA, 0xCD, 0xFF),
            ["LightBlue"] = new RgbaColor(0xAD, 0xD8, 0xE6, 0xFF),
            ["LightCoral"] = new RgbaColor(0xF0, 0x80, 0x80, 0xFF),
            ["LightCyan"] = new RgbaColor(0xE0, 0xFF, 0xFF, 0xFF),
            ["LightGoldenrodYellow"] = new RgbaColor(0xFA, 0xFA, 0xD2, 0xFF),
            ["LightGray"] = new RgbaColor(0xD3, 0xD3, 0xD3, 0xFF),
            ["LightGreen"] = new RgbaColor(0x90, 0xEE, 0x90, 0xFF),
            ["LightPink"] = new RgbaColor(0xFF, 0xB6, 0xC1, 0xFF),
            ["LightSalmon"] = new RgbaColor(0xFF, 0xA0, 0x7A, 0xFF),
            ["LightSeaGreen"] = new RgbaColor(0x20, 0xB2, 0xAA, 0xFF),
            ["LightSkyBlue"] = new RgbaColor(0x87, 0xCE, 0xFA, 0xFF),
            ["LightSlateGray"] = new RgbaColor(0x77, 0x88, 0x99, 0xFF),
            ["LightSteelBlue"] = new RgbaColor(0xB0, 0xC4, 0xDE, 0xFF),
            ["LightYellow"] = new RgbaColor(0xFF, 0xFF, 0xE0, 0xFF),
            ["Lime"] = new RgbaColor(0x00, 0xFF, 0x00, 0xFF),
            ["LimeGreen"] = new RgbaColor(0x32, 0xCD, 0x32, 0xFF),
            ["Linen"] = new RgbaColor(0xFA, 0xF0, 0xE6, 0xFF),
            ["Magenta"] = new RgbaColor(0xFF, 0x00, 0xFF, 0xFF),
            ["Maroon"] = new RgbaColor(0x80, 0x00, 0x00, 0xFF),
            ["MediumAquamarine"] = new RgbaColor(0x66, 0xCD, 0xAA, 0xFF),
            ["MediumBlue"] = new RgbaColor(0x00, 0x00, 0xCD, 0xFF),
            ["MediumOrchid"] = new RgbaColor(0xBA, 0x55, 0xD3, 0xFF),
            ["MediumPurple"] = new RgbaColor(0x93, 0x70, 0xDB, 0xFF),
            ["MediumSeaGreen"] = new RgbaColor(0x3C, 0xB3, 0x71, 0xFF),
            ["MediumSlateBlue"] = new RgbaColor(0x7B, 0x68, 0xEE, 0xFF),
            ["MediumSpringGreen"] = new RgbaColor(0x00, 0xFA, 0x9A, 0xFF),
            ["MediumTurquoise"] = new RgbaColor(0x48, 0xD1, 0xCC, 0xFF),
            ["MediumVioletRed"] = new RgbaColor(0xC7, 0x15, 0x85, 0xFF),
            ["MidnightBlue"] = new RgbaColor(0x19, 0x19, 0x70, 0xFF),
            ["MintCream"] = new RgbaColor(0xF5, 0xFF, 0xFA, 0xFF),
            ["MistyRose"] = new RgbaColor(0xFF, 0xE4, 0xE1, 0xFF),
            ["Moccasin"] = new RgbaColor(0xFF, 0xE4, 0xB5, 0xFF),
            ["NavajoWhite"] = new RgbaColor(0xFF, 0xDE, 0xAD, 0xFF),
            ["Navy"] = new RgbaColor(0x00, 0x00, 0x80, 0xFF),
            ["OldLace"] = new RgbaColor(0xFD, 0xF5, 0xE6, 0xFF),
            ["Olive"] = new RgbaColor(0x80, 0x80, 0x00, 0xFF),
            ["OliveDrab"] = new RgbaColor(0x6B, 0x8E, 0x23, 0xFF),
            ["Orange"] = new RgbaColor(0xFF, 0xA5, 0x00, 0xFF),
            ["OrangeRed"] = new RgbaColor(0xFF, 0x45, 0x00, 0xFF),
            ["Orchid"] = new RgbaColor(0xDA, 0x70, 0xD6, 0xFF),
            ["PaleGoldenrod"] = new RgbaColor(0xEE, 0xE8, 0xAA, 0xFF),
            ["PaleGreen"] = new RgbaColor(0x98, 0xFB, 0x98, 0xFF),
            ["PaleTurquoise"] = new RgbaColor(0xAF, 0xEE, 0xEE, 0xFF),
            ["PaleVioletRed"] = new RgbaColor(0xDB, 0x70, 0x93, 0xFF),
            ["PapayaWhip"] = new RgbaColor(0xFF, 0xEF, 0xD5, 0xFF),
            ["PeachPuff"] = new RgbaColor(0xFF, 0xDA, 0xB9, 0xFF),
            ["Peru"] = new RgbaColor(0xCD, 0x85, 0x3F, 0xFF),
            ["Pink"] = new RgbaColor(0xFF, 0xC0, 0xCB, 0xFF),
            ["Plum"] = new RgbaColor(0xDD, 0xA0, 0xDD, 0xFF),
            ["PowderBlue"] = new RgbaColor(0xB0, 0xE0, 0xE6, 0xFF),
            ["Purple"] = new RgbaColor(0x80, 0x00, 0x80, 0xFF),
            ["Red"] = new RgbaColor(0xFF, 0x00, 0x00, 0xFF),
            ["RosyBrown"] = new RgbaColor(0xBC, 0x8F, 0x8F, 0xFF),
            ["RoyalBlue"] = new RgbaColor(0x41, 0x69, 0xE1, 0xFF),
            ["SaddleBrown"] = new RgbaColor(0x8B, 0x45, 0x13, 0xFF),
            ["Salmon"] = new RgbaColor(0xFA, 0x80, 0x72, 0xFF),
            ["SandyBrown"] = new RgbaColor(0xF4, 0xA4, 0x60, 0xFF),
            ["SeaGreen"] = new RgbaColor(0x2E, 0x8B, 0x57, 0xFF),
            ["SeaShell"] = new RgbaColor(0xFF, 0xF5, 0xEE, 0xFF),
            ["Sienna"] = new RgbaColor(0xA0, 0x52, 0x2D, 0xFF),
            ["Silver"] = new RgbaColor(0xC0, 0xC0, 0xC0, 0xFF),
            ["SkyBlue"] = new RgbaColor(0x87, 0xCE, 0xEB, 0xFF),
            ["SlateBlue"] = new RgbaColor(0x6A, 0x5A, 0xCD, 0xFF),
            ["SlateGray"] = new RgbaColor(0x70, 0x80, 0x90, 0xFF),
            ["Snow"] = new RgbaColor(0xFF, 0xFA, 0xFA, 0xFF),
            ["SpringGreen"] = new RgbaColor(0x00, 0xFF, 0x7F, 0xFF),
            ["SteelBlue"] = new RgbaColor(0x46, 0x82, 0xB4, 0xFF),
            ["Tan"] = new RgbaColor(0xD2, 0xB4, 0x8C, 0xFF),
            ["Teal"] = new RgbaColor(0x00, 0x80, 0x80, 0xFF),
            ["Thistle"] = new RgbaColor(0xD8, 0xBF, 0xD8, 0xFF),
            ["Tomato"] = new RgbaColor(0xFF, 0x63, 0x47, 0xFF),
            ["Transparent"] = new RgbaColor(0xFF, 0xFF, 0xFF, 0x00),
            ["Turquoise"] = new RgbaColor(0x40, 0xE0, 0xD0, 0xFF),
            ["Violet"] = new RgbaColor(0xEE, 0x82, 0xEE, 0xFF),
            ["Wheat"] = new RgbaColor(0xF5, 0xDE, 0xB3, 0xFF),
            ["White"] = new RgbaColor(0xFF, 0xFF, 0xFF, 0xFF),
            ["WhiteSmoke"] = new RgbaColor(0xF5, 0xF5, 0xF5, 0xFF),
            ["Yellow"] = new RgbaColor(0xFF, 0xFF, 0x00, 0xFF),
            ["YellowGreen"] = new RgbaColor(0x9A, 0xCD, 0x32, 0xFF),
        };

    public static readonly IReadOnlyDictionary<RgbaColor, string> ByColor = BuildByColor();

    private static Dictionary<RgbaColor, string> BuildByColor()
    {
        var byColor = new Dictionary<RgbaColor, string>();
        foreach (var entry in ByName)
        {
            byColor.TryAdd(entry.Value, entry.Key); // first (alphabetically first) name wins on
                                                      // a value shared by more than one key - none
                                                      // exist in this table today, but Aqua/Cyan
                                                      // and Fuchsia/Magenta are the shape a future
                                                      // duplicate would take, so the guard is real.
        }

        return byColor;
    }
}
