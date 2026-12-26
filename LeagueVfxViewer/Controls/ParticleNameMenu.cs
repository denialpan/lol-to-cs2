using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using LeagueVfxViewer.Models;
using LeagueVfxViewer.Services;

namespace LeagueVfxViewer.Controls;

internal static class ParticleNameMenu
{
    public static void Attach(ItemsControl items)
    {
        // Resolve the row when the menu opens. Virtualized rows can be reused
        // after a filter change, and the highlighted system may be different.
        var style = new Style(items is ComboBox ? typeof(ComboBoxItem) : typeof(ListBoxItem));
        style.Setters.Add(new Setter(FrameworkElement.ContextMenuProperty, Create()));
        items.ItemContainerStyle = style;
        if (items is ComboBox combo)
            combo.ContextMenu = Create();
        else
            items.PreviewMouseDown += (_, e) =>
            {
                // Copying from a list must not start a different preview.
                if (e.ChangedButton == MouseButton.Right && e.OriginalSource is DependencyObject source &&
                    ItemsControl.ContainerFromElement(items, source) is ListBoxItem)
                    e.Handled = true;
            };
    }

    public static ContextMenu Create(string? name = null)
    {
        var menu = new ContextMenu();
        var copy = new MenuItem { Header = "_Copy system name" };
        menu.Items.Add(copy);
        menu.Opened += (_, _) =>
        {
            var item = menu.PlacementTarget switch
            {
                ComboBox combo => combo.SelectedItem,
                ContentControl row => row.Content,
                _ => null
            };
            copy.Tag = name ?? (item switch
            {
                ParticleEntry entry => entry.Name,
                QueuedSystem queued => queued.Name,
                ParticleSystemDefinition system => system.Name,
                _ => null
            });
            copy.IsEnabled = copy.Tag is string { Length: > 0 };
        };
        copy.Click += (_, _) =>
        {
            if (copy.Tag is not string text) return;
            try { Clipboard.SetText(text); }
            catch (ExternalException)
            {
                MessageBox.Show("The clipboard is busy. Try copying the system name again.",
                    "Copy system name", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        };
        return menu;
    }
}
