using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;

namespace StorageChronicle.App;

/// <summary>
/// Raises a screen-reader announcement for a status line. WPF does not announce LiveSetting
/// changes by itself; callers announce phase changes and results, never every file.
/// </summary>
internal static class Announcer
{
    public static void Announce(TextBlock status)
    {
        if (AutomationProperties.GetLiveSetting(status) == AutomationLiveSetting.Off)
            AutomationProperties.SetLiveSetting(status, AutomationLiveSetting.Polite);
        (UIElementAutomationPeer.FromElement(status) ?? UIElementAutomationPeer.CreatePeerForElement(status))
            ?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
    }
}
