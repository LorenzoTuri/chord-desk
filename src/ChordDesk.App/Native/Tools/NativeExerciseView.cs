using ChordDesk.App.Features.Settings;
using Microsoft.Maui.Controls.Shapes;

namespace ChordDesk.App.Native.Tools;

/// <summary>
/// Short practice exercises by category — goal plus exact steps on themed
/// cards. Static content, standard tuning, comfortable tempos; no tracking
/// or audio.
/// </summary>
internal sealed class NativeExerciseView : ContentView
{
    private sealed record Exercise(string Title, string Goal, string Steps);

    private static readonly (string Name, Exercise[] Items)[] Categories =
    {
        ("Bending", new[]
        {
            new Exercise("Match the target",
                "Bend up to a known pitch until it matches.",
                "On the G string play fret 9, return to fret 7 and bend a whole step "
                + "until it matches. Use supporting fingers, release and reset — 5 slow reps."),
            new Exercise("Half-step control",
                "Land a half-step bend exactly on pitch.",
                "On the B string play fret 6, then bend from fret 5 to match. "
                + "Hold for two beats without drifting — 5 reps."),
        }),
        ("Picking", new[]
        {
            new Exercise("Alternating strokes",
                "Keep strict down/up strokes even and relaxed.",
                "On the low E string play frets 5–6–7–8 down/up/down/up at 60 BPM, "
                + "one click per note."),
            new Exercise("String changes",
                "Keep the stroke pattern across a string change.",
                "Alternate frets 5 and 7 on the D string, then the same on G; "
                + "keep alternate strokes across the string change, loop slowly."),
        }),
        ("Timing", new[]
        {
            new Exercise("Count the offbeats",
                "Center the '&' between beats.",
                "Mute the strings and play eighth notes at 60 BPM, saying "
                + "'1 & 2 & 3 & 4 &' — keep the 'and' centered."),
            new Exercise("Leave space",
                "Stay steady while playing less.",
                "Same count — play only beats 2 and 4 and keep counting the rests."),
        }),
        ("Legato", new[]
        {
            new Exercise("Hammer-ons",
                "Hammer as loud as a picked note.",
                "On the G string pick fret 5 then hammer to 7 at 50 BPM; match loudness."),
            new Exercise("Pull-offs",
                "Pull off cleanly without noise.",
                "On the G string cover frets 5 and 7, pick fret 7 and pull to 5 — "
                + "keep the adjacent strings quiet."),
        }),
    };

    private readonly Picker _category = new();
    private readonly VerticalStackLayout _cards = new() { Spacing = 8 };

    public NativeExerciseView()
    {
        _category.ItemsSource = Categories.Select(c => c.Name).ToList();
        _category.SelectedIndex = 0;
        SemanticProperties.SetDescription(_category, "Exercise category");
        _category.SelectedIndexChanged += (_, _) => Rebuild();

        Content = new ScrollView
        {
            Content = new VerticalStackLayout
            {
                Spacing = 8,
                Padding = 12,
                Children =
                {
                    new Label { Text = "Exercises", FontAttributes = FontAttributes.Bold },
                    _category,
                    new Label
                    {
                        Text = "Standard tuning. Start at the listed comfortable tempo — "
                            + "speed up only when every rep is clean.",
                        FontSize = 12, Opacity = 0.7,
                    },
                    _cards,
                },
            },
        };
        Rebuild();
    }

    private void Rebuild()
    {
        _cards.Children.Clear();
        foreach (var item in Categories[Math.Max(0, _category.SelectedIndex)].Items)
        {
            var card = new Border
            {
                StrokeShape = new RoundRectangle { CornerRadius = 8 },
                StrokeThickness = 1,
                Padding = 12,
                Content = new VerticalStackLayout
                {
                    Spacing = 4,
                    Children =
                    {
                        new Label { Text = item.Title, FontAttributes = FontAttributes.Bold, FontSize = 14 },
                        new Label { Text = $"Goal: {item.Goal}", FontSize = 12, Opacity = 0.8 },
                        new Label { Text = item.Steps, FontSize = 13 },
                    },
                },
            };
            card.SetAppThemeColor(VisualElement.BackgroundColorProperty,
                Color.FromArgb(AppPalette.ListRestLight), Color.FromArgb(AppPalette.ListRestDark));
            card.SetAppTheme<Brush>(Border.StrokeProperty,
                new SolidColorBrush(Color.FromArgb(AppPalette.BorderLight)),
                new SolidColorBrush(Color.FromArgb(AppPalette.ListBorderDark)));
            _cards.Children.Add(card);
        }
    }
}
