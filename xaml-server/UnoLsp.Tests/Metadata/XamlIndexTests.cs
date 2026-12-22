using UnoLsp.Metadata;
using static UnoLsp.Tests.Metadata.MiniprojectFixture;

namespace UnoLsp.Tests.Metadata;

public class XamlIndexTests
{
    [Fact]
    public void XamlIndex_finds_resources_names_classes()
    {
        var idx = XamlIndex.Scan(FixtureFiles("*.xaml"));
        Assert.Contains(idx.Resources, r => r.Key == "AccentBrush" && r.ElementName == "SolidColorBrush");
        Assert.Contains(idx.Resources, r => r.Key == "TitleSize");
        Assert.Contains(idx.Names, n => n.Name == "Title");
        Assert.True(idx.ClassToFile.ContainsKey("Mini.App.MainPage"));
    }

    [Fact]
    public void Rescan_reflects_added_and_removed_resources()
    {
        var dir = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
        Directory.CreateDirectory(dir);
        var file = Path.Combine(dir, "Live.xaml");
        File.WriteAllText(file, """
            <Application xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
                         xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml">
              <Application.Resources>
                <SolidColorBrush x:Key="OldBrush" Color="Red" />
              </Application.Resources>
            </Application>
            """);

        var idx = XamlIndex.Scan(new[] { file });
        Assert.Contains(idx.Resources, r => r.Key == "OldBrush");

        File.WriteAllText(file, """
            <Application xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
                         xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml">
              <Application.Resources>
                <SolidColorBrush x:Key="NewBrush" Color="Blue" />
              </Application.Resources>
            </Application>
            """);
        idx.Rescan(file);

        Assert.DoesNotContain(idx.Resources, r => r.Key == "OldBrush");
        Assert.Contains(idx.Resources, r => r.Key == "NewBrush");
    }
}
