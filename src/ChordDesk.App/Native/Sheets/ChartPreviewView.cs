namespace ChordDesk.App.Native.Sheets;

/// <summary>
/// Tiny task wrapper around a rendered chart preview: a workspace tab on
/// Windows, a modal page with a Close footer on Android.
/// </summary>
internal sealed class ChartPreviewView : WorkspaceTaskView
{
    public ChartPreviewView(string title, View preview, WorkspaceTaskHost? host = null) : base(host)
    {
        Title = title;
        var grid = new Grid
        {
            RowDefinitions =
            {
                new RowDefinition(GridLength.Star),
                new RowDefinition(GridLength.Auto),
            },
        };
        grid.Add(preview, 0, 0);
        if (!IsTabbed)
        {
            var close = new Button { Text = "Close" };
            close.Clicked += async (_, _) => await CloseTaskAsync();
            grid.Add(new HorizontalStackLayout
            {
                Padding = new Thickness(10, 6),
                Children = { close },
            }, 0, 1);
        }
        Content = grid;
    }
}
