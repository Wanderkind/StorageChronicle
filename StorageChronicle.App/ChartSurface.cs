using System.Windows.Automation.Peers;
using System.Windows.Controls;

namespace StorageChronicle.App;

/// <summary>
/// The free-space chart canvas. A plain Canvas has no automation peer, so its name and state were
/// invisible to assistive technology and to UI tests. This exposes the chart as one image element
/// whose item status describes what is actually drawn.
/// </summary>
public sealed class ChartSurface : Canvas
{
    protected override AutomationPeer OnCreateAutomationPeer() => new ChartSurfacePeer(this);

    private sealed class ChartSurfacePeer(ChartSurface owner) : FrameworkElementAutomationPeer(owner)
    {
        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.Image;
        protected override string GetClassNameCore() => nameof(ChartSurface);
        protected override bool IsControlElementCore() => true;
        protected override bool IsContentElementCore() => true;
        // The drawn shapes are described by the item status and the readings table, not as child elements.
        protected override List<AutomationPeer>? GetChildrenCore() => null;
    }
}
