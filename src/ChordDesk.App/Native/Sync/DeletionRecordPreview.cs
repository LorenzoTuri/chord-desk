namespace ChordDesk.App.Native.Sync;

/// <summary>
/// Shared rendering for marker-only exchange rows: record-deletion entries
/// carry no live content, so they collapse into one expandable group at the
/// bottom of the preview instead of a label per item. The original row
/// texts show when tapped. Actual removals, adds and conflicts never take
/// this path — and the group always starts collapsed for a fresh preview.
/// </summary>
internal static class DeletionRecordPreview
{
    public static void Append(VerticalStackLayout entries, IReadOnlyList<string> markerLabels)
    {
        if (markerLabels.Count == 0)
            return;

        var list = new VerticalStackLayout
        {
            IsVisible = false,
            Spacing = 2,
            Margin = new Thickness(14, 2, 0, 0),
        };
        foreach (var text in markerLabels)
        {
            list.Children.Add(new Label
            {
                Text = text,
                FontSize = 13,
                LineBreakMode = LineBreakMode.WordWrap,
            });
        }
        var toggle = new Button
        {
            Text = $"Deletion records only ({markerLabels.Count}) — no live copies removed",
            FontSize = 12,
            HeightRequest = 34,
            Padding = new Thickness(10, 0),
            HorizontalOptions = LayoutOptions.Start,
        };
        toggle.Clicked += (_, _) => list.IsVisible = !list.IsVisible;
        entries.Children.Add(toggle);
        entries.Children.Add(list);
    }
}
