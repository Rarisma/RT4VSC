using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
namespace Multi.Lib.Controls;
public partial class Gauge : Control
{
    public int Level { get; set; }
    public static readonly DependencyProperty PulseProperty =
        DependencyProperty.RegisterAttached("Pulse", typeof(bool), typeof(Gauge), new PropertyMetadata(false));
    public static bool GetPulse(DependencyObject o) => (bool)o.GetValue(PulseProperty);
    public static void SetPulse(DependencyObject o, bool v) => o.SetValue(PulseProperty, v);
}
