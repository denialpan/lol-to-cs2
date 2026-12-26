using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;

namespace LeagueVfxViewer.Services;

public sealed class SelectionHistory
{
    public static SelectionHistory Current { get; } = new(Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "LeagueVfxViewer", "recent.json"));

    private readonly string _path;
    private readonly Dictionary<string, string[]> _items = [];

    public SelectionHistory(string path)
    {
        _path = path;
        try
        {
            if (File.Exists(path))
                _items = JsonSerializer.Deserialize<Dictionary<string, string[]>>(File.ReadAllText(path)) ?? [];
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { }
    }

    public IEnumerable<string> Get(string group) =>
        (_items.GetValueOrDefault(group) ?? []).Where(s => !string.IsNullOrWhiteSpace(s)).Take(5);

    public void Remember(string group, string value)
    {
        if (string.IsNullOrWhiteSpace(value) || Get(group).FirstOrDefault() == value) return;
        _items[group] = Get(group).Prepend(value).Distinct(StringComparer.OrdinalIgnoreCase).Take(5).ToArray();
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            File.WriteAllText(_path + ".tmp", JsonSerializer.Serialize(_items));
            File.Move(_path + ".tmp", _path, true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Keep the current session usable when the profile is read-only.
        }
    }

    public IEnumerable<T> Matches<T>(string group, IEnumerable<T> choices, Func<T, string> key)
    {
        var saved = Get(group).ToArray();
        if (saved.Length == 0) yield break;
        var matches = new Dictionary<string, T>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in choices)
        {
            var id = key(item);
            if (saved.Contains(id, StringComparer.OrdinalIgnoreCase)) matches.TryAdd(id, item);
        }
        foreach (var id in saved)
            if (matches.TryGetValue(id, out var item)) yield return item;
    }

    // Keep the original item collection and indices intact, including its active filter.
    public void Attach(ComboBox box, string group, Func<object, string>? key = null, Func<object, string>? label = null)
        => Attach(box, () => group, key, label);

    public void Attach(ComboBox box, Func<string> group, Func<object, string>? key = null, Func<object, string>? label = null)
    {
        key ??= o => o.ToString()!;
        label ??= key;
        box.SelectionChanged += (_, _) =>
        {
            if (box.IsLoaded && (box.IsDropDownOpen || box.IsKeyboardFocusWithin) && box.SelectedItem is {} item)
                Remember(group(), key(item));
        };
        box.DropDownOpened += (_, _) =>
        {
            if (box.Template.FindName("PART_Popup", box) is not Popup { Child: { } content } popup) return;
            // Retain the theme's own list, scrolling and selection behavior.
            if (content is not DockPanel { Tag: StackPanel panel })
            {
                panel = new StackPanel();
                DockPanel.SetDock(panel, Dock.Top);
                var host = new DockPanel { Tag = panel, Background = SystemColors.WindowBrush };
                popup.Child = null;
                host.Children.Add(panel);
                host.Children.Add(content);
                popup.Child = host;
            }
            panel.Children.Clear();
            foreach (var item in Matches(group(), box.Items.Cast<object>(), key))
            {
                if (panel.Children.Count == 0)
                    panel.Children.Add(new TextBlock { Text = "Recent", Margin = new Thickness(9, 5, 0, 3),
                        Foreground = (Brush)box.FindResource("AccentBrush") });
                var button = new Button { Content = label(item), HorizontalContentAlignment = HorizontalAlignment.Left,
                    Padding = new Thickness(9, 3, 9, 3), BorderThickness = new Thickness(0), Focusable = false };
                if (item is Models.ParticleSystemDefinition system)
                    button.ContextMenu = Controls.ParticleNameMenu.Create(system.Name);
                button.Click += (_, _) =>
                {
                    box.SelectedItem = item;
                    Remember(group(), key(item));
                    box.IsDropDownOpen = false;
                };
                panel.Children.Add(button);
            }
            if (panel.Children.Count > 0) panel.Children.Add(new Separator());
        };
    }
}
