namespace FTBELauncher.Models;

public sealed class NewsFeedDocument
{
    public int Version { get; set; } = 1;
    public DateTime UpdatedAt { get; set; } = DateTime.Now;
    public List<NewsFeedEntry> Items { get; set; } = new();
}

public sealed class NewsFeedEntry
{
    public string Id { get; set; } = "";
    public string Tag { get; set; } = "";
    public string Date { get; set; } = "";
    public string Title { get; set; } = "";
    public string Excerpt { get; set; } = "";
    public string TextBeforeImage { get; set; } = "";
    public string TextAfterImage { get; set; } = "";
    public string ImagePath { get; set; } = "";
    public string ImageCaption { get; set; } = "";
    public string FontFamily { get; set; } = "Inter";
    public double BodyFontSize { get; set; } = 13.8;
    public string TitleFontFamily { get; set; } = "Oswald";
    public double TitleFontSize { get; set; } = 27;
    public DateTime PublishedAt { get; set; } = DateTime.Now;
}
