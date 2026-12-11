using CommunityToolkit.Mvvm.ComponentModel;

namespace CueDeck.Core.Model;

/// <summary>A kind of item in the show, such as Song or Film, with the colour of its rows.</summary>
public sealed partial class Category : ObservableObject
{
    public Guid Id { get; set; } = Guid.NewGuid();

    [ObservableProperty] private string _name = "";

    /// <summary>Colour as #RRGGBB.</summary>
    [ObservableProperty] private string _color = "#4C9AFF";

    public static IReadOnlyList<string> Palette { get; } =
        ["#4C9AFF", "#F27B3D", "#3DBE7A", "#E36FD6", "#F2D34C", "#9B6BF2", "#E0463F", "#3CC5C9", "#8C95A8"];

    public static IEnumerable<Category> Defaults() =>
    [
        new() { Name = "Song", Color = "#4C9AFF" },
        new() { Name = "Film", Color = "#F27B3D" },
        new() { Name = "Speech", Color = "#3DBE7A" },
        new() { Name = "Dance and play", Color = "#E36FD6" },
        new() { Name = "Break", Color = "#8C95A8" },
    ];
}
