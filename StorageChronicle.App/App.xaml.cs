using System.Windows;
using System.Windows.Media;

namespace StorageChronicle.App;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        ApplyContrast();
        SystemParameters.StaticPropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(SystemParameters.HighContrast))
                ApplyContrast();
        };
    }

    // In Windows high contrast, decorative stripes use the theme's window color instead of a fixed tint.
    private void ApplyContrast() =>
        Resources["AlternateRowBrush"] = SystemParameters.HighContrast
            ? SystemColors.WindowBrush
            : new SolidColorBrush(Color.FromRgb(0xF5, 0xF7, 0xF9));
}
