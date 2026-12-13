using System.Windows.Media;

namespace FTBELauncher.Models;

public sealed class NewsItem
{
    public required string Tag { get; init; }
    public required string Date { get; init; }
    public required string Title { get; init; }
    public required string Excerpt { get; init; }
    public required string Body { get; init; }
    public ImageSource? Image { get; init; }
    public string ImageCaption { get; init; } = "";
    public string TextBeforeImage { get; init; } = "";
    public string TextAfterImage { get; init; } = "";
    public string FontFamily { get; init; } = "Inter";
    public double BodyFontSize { get; init; } = 13.8;
    public string TitleFontFamily { get; init; } = "Oswald";
    public double TitleFontSize { get; init; } = 27;
}

public enum NewsSource
{
    Demo,
    Local,
    Cache,
    GitHub
}

public sealed class NewsFeedSnapshot
{
    public NewsFeedSnapshot(IReadOnlyList<NewsItem> items, NewsSource source)
    {
        Items = items;
        Source = source;
    }

    public IReadOnlyList<NewsItem> Items { get; }
    public NewsSource Source { get; }
    public bool IsDemo => Source == NewsSource.Demo;
}
