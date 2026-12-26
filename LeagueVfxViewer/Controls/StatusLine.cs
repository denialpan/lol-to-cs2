using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;

namespace LeagueVfxViewer.Controls;

public sealed class StatusLine : TextBlock
{
    public StatusLine()
    {
        AutomationProperties.SetLiveSetting(this, AutomationLiveSetting.Polite);
        TextWrapping = TextWrapping.Wrap;
    }

    static StatusLine() => TextProperty.OverrideMetadata(typeof(StatusLine),
        new FrameworkPropertyMetadata("", Announce));

    private static void Announce(DependencyObject sender, DependencyPropertyChangedEventArgs args)
    {
        if (sender is StatusLine { IsLoaded: true } line && AutomationPeer.ListenerExists(AutomationEvents.LiveRegionChanged))
            UIElementAutomationPeer.CreatePeerForElement(line)?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
    }
}
