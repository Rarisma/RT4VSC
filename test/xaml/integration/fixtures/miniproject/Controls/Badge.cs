using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
namespace Mini.App.Controls;
public partial class Badge : Control
{
    public string Label { get; set; } = "";
    public int Count { get; set; }
    public static readonly DependencyProperty PulseProperty =
        DependencyProperty.RegisterAttached("Pulse", typeof(bool), typeof(Badge), new PropertyMetadata(false));
    public static bool GetPulse(DependencyObject o) => (bool)o.GetValue(PulseProperty);
    public static void SetPulse(DependencyObject o, bool v) => o.SetValue(PulseProperty, v);
}
