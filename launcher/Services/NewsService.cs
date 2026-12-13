using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using FTBELauncher.Models;

namespace FTBELauncher.Services;

public static class NewsService
{
    public static string ChannelFeedPath { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "FromTheBunkerLauncher",
        "news.json");

    public static string CacheFeedPath { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "FromTheBunkerLauncher",
        "news-cache.json");

    public static string CacheMediaDirectory { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "FromTheBunkerLauncher",
        "news-cache-media");

    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(15) };

    private static readonly HttpClient ImageHttp = new() { Timeout = TimeSpan.FromSeconds(60) };


    private const string RepositoryApiUrl = "https://api.github.com/repos/QuartetQ/QGLauncherProject";

    private static string _commitEtag = "";
    private static string? _commitSha;
    private static DateTime _apiBlockedUntilUtc = DateTime.MinValue;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private static readonly CultureInfo Russian = CultureInfo.GetCultureInfo("ru-RU");

    /// <summary>
    /// Быстрая стартовая лента без сети: локальный канал редактора или демо.
    /// </summary>
    public static NewsFeedSnapshot LoadInitialNews()
    {
        var localItems = TryReadFeed(ChannelFeedPath, Path.GetDirectoryName(ChannelFeedPath) ?? "");
        return localItems.Count > 0
            ? new NewsFeedSnapshot(localItems, NewsSource.Local)
            : new NewsFeedSnapshot(GetDemoNews(), NewsSource.Demo);
    }

    /// <summary>
    /// GitHub → локальный канал → кэш → демо.
    /// Лента читается из GitHub API и raw-ссылки, привязанной к последнему
    /// коммиту, чтобы CDN не отдавал устаревший news.json.
    /// </summary>
    public static async Task<NewsFeedSnapshot> LoadNewsAsync(CancellationToken cancellationToken = default)
    {
        var commitSha = await GetLatestCommitShaAsync(cancellationToken);
        var mediaBase = string.IsNullOrWhiteSpace(commitSha)
            ? AppInfo.NewsMediaBaseUrl
            : BuildPinnedBaseUrl(commitSha) + "news/";

        string? json = null;
        if (!string.IsNullOrWhiteSpace(commitSha))
        {
            json = await TryFetchPinnedFeedAsync(commitSha, cancellationToken);
        }

        json ??= await TryFetchFeedViaApiAsync(cancellationToken);
        json ??= await TryFetchRawFeedAsync(cancellationToken);

        if (json is not null)
        {
            try
            {
                var document = JsonSerializer.Deserialize<NewsFeedDocument>(json, JsonOptions);
                if (document?.Items is not null)
                {
                    var items = await Task.Run(
                        () => MapEntries(document, mediaBase),
                        cancellationToken);

                    if (items.Count > 0)
                    {
                        TryWriteCache(json);
                        return new NewsFeedSnapshot(items, NewsSource.GitHub);
                    }

                    // Официальный канал пуст — старый кэш больше не актуален.
                    TryDeleteCache();
                }
            }
            catch
            {
                // Повреждённая лента — пробуем локальные данные.
            }
        }

        return await Task.Run(LoadLocalNews, cancellationToken);
    }

    private static async Task<string?> GetLatestCommitShaAsync(CancellationToken cancellationToken)
    {
        if (DateTime.UtcNow < _apiBlockedUntilUtc)
        {
            return null;
        }

        try
        {
            using var request = new HttpRequestMessage(
                HttpMethod.Get,
                $"{RepositoryApiUrl}/commits/{AppInfo.Branch}");
            request.Headers.UserAgent.ParseAdd($"QGLauncher/{AppInfo.VersionText}");
            request.Headers.Accept.ParseAdd("application/vnd.github+json");
            request.Headers.TryAddWithoutValidation("Cache-Control", "no-cache");

            if (!string.IsNullOrWhiteSpace(_commitEtag))
            {
                request.Headers.TryAddWithoutValidation("If-None-Match", _commitEtag);
            }

            using var response = await Http.SendAsync(request, cancellationToken);
            if (response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests)
            {
                _apiBlockedUntilUtc = DateTime.UtcNow.AddMinutes(10);
                return null;
            }

            if (response.StatusCode == HttpStatusCode.NotModified &&
                !string.IsNullOrWhiteSpace(_commitSha))
            {
                return _commitSha;
            }

            if (!response.IsSuccessStatusCode)
            {
                return null;
            }

            var etag = response.Headers.ETag?.Tag;
            if (!string.IsNullOrWhiteSpace(etag))
            {
                _commitEtag = etag;
            }

            using var document = JsonDocument.Parse(
                await response.Content.ReadAsStringAsync(cancellationToken));
            if (document.RootElement.TryGetProperty("sha", out var shaElement))
            {
                _commitSha = shaElement.GetString();
                return _commitSha;
            }
        }
        catch
        {
            // GitHub API недоступен — используем резервные источники.
        }

        return null;
    }

    private static string BuildPinnedBaseUrl(string commitSha)
        => $"https://raw.githubusercontent.com/{AppInfo.RepositoryOwner}/{AppInfo.RepositoryName}/{commitSha}/";

    private static async Task<string?> TryFetchPinnedFeedAsync(
        string commitSha,
        CancellationToken cancellationToken)
    {
        try
        {
            var url = BuildPinnedBaseUrl(commitSha) + "news/news.json";
            return await Http.GetStringAsync(url, cancellationToken);
        }
        catch
        {
            return null;
        }
    }

    private static async Task<string?> TryFetchFeedViaApiAsync(CancellationToken cancellationToken)
    {
        if (DateTime.UtcNow < _apiBlockedUntilUtc)
        {
            return null;
        }

        try
        {
            using var request = new HttpRequestMessage(
                HttpMethod.Get,
                $"{RepositoryApiUrl}/contents/news/news.json?ref={AppInfo.Branch}");
            request.Headers.UserAgent.ParseAdd($"QGLauncher/{AppInfo.VersionText}");
            request.Headers.Accept.ParseAdd("application/vnd.github+json");
            request.Headers.TryAddWithoutValidation("Cache-Control", "no-cache");

            using var response = await Http.SendAsync(request, cancellationToken);
            if (response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests)
            {
                _apiBlockedUntilUtc = DateTime.UtcNow.AddMinutes(10);
                return null;
            }

            if (!response.IsSuccessStatusCode)
            {
                return null;
            }

            using var document = JsonDocument.Parse(
                await response.Content.ReadAsStringAsync(cancellationToken));
            if (!document.RootElement.TryGetProperty("content", out var contentElement))
            {
                return null;
            }

            var content = contentElement.GetString();
            if (string.IsNullOrWhiteSpace(content))
            {
                return null;
            }

            var normalized = content
                .Replace("\n", "", StringComparison.Ordinal)
                .Replace("\r", "", StringComparison.Ordinal)
                .Replace(" ", "", StringComparison.Ordinal);
            var bytes = Convert.FromBase64String(normalized);
            return Encoding.UTF8.GetString(bytes);
        }
        catch
        {
            return null;
        }
    }

    private static async Task<string?> TryFetchRawFeedAsync(CancellationToken cancellationToken)
    {
        try
        {
            var separator = AppInfo.NewsFeedUrl.Contains('?') ? '&' : '?';
            var requestUrl = $"{AppInfo.NewsFeedUrl}{separator}t={DateTimeOffset.UtcNow.ToUnixTimeSeconds()}";
            return await Http.GetStringAsync(requestUrl, cancellationToken);
        }
        catch
        {
            return null;
        }
    }

    private static NewsFeedSnapshot LoadLocalNews()
    {
        var localDocument = ReadDocument(ChannelFeedPath);
        if (localDocument?.Items is not null)
        {
            var localItems = MapEntries(localDocument, Path.GetDirectoryName(ChannelFeedPath) ?? "");
            if (localItems.Count > 0)
            {
                return new NewsFeedSnapshot(localItems, NewsSource.Local);
            }

            // Локальная лента существует и пуста: значит, новости сняты с канала.
            return new NewsFeedSnapshot(Array.Empty<NewsItem>(), NewsSource.Local);
        }

        var cachedDocument = ReadDocument(CacheFeedPath);
        if (cachedDocument?.Items is not null)
        {
            var cachedItems = MapEntries(cachedDocument, AppInfo.NewsMediaBaseUrl);
            if (cachedItems.Count > 0)
            {
                return new NewsFeedSnapshot(cachedItems, NewsSource.Cache);
            }
        }

        return new NewsFeedSnapshot(GetDemoNews(), NewsSource.Demo);
    }

    private static List<NewsItem> TryReadFeed(string path, string baseLocation)
    {
        try
        {
            var document = ReadDocument(path);
            return document?.Items is null
                ? new List<NewsItem>()
                : MapEntries(document, baseLocation);
        }
        catch
        {
            return new List<NewsItem>();
        }
    }

    private static NewsFeedDocument? ReadDocument(string path)
    {
        try
        {
            if (!File.Exists(path))
            {
                return null;
            }

            var json = File.ReadAllText(path);
            return JsonSerializer.Deserialize<NewsFeedDocument>(json, JsonOptions);
        }
        catch
        {
            return null;
        }
    }

    private static List<NewsItem> MapEntries(NewsFeedDocument document, string baseLocation)
    {
        var result = new List<NewsItem>();

        foreach (var entry in document.Items)
        {
            if (string.IsNullOrWhiteSpace(entry.Title))
            {
                continue;
            }

            var before = entry.TextBeforeImage?.Trim() ?? "";
            var after = entry.TextAfterImage?.Trim() ?? "";
            var image = LoadChannelImage(entry.ImagePath, baseLocation);

            result.Add(new NewsItem
            {
                Tag = string.IsNullOrWhiteSpace(entry.Tag) ? "НОВОСТЬ" : entry.Tag,
                Date = string.IsNullOrWhiteSpace(entry.Date)
                    ? entry.PublishedAt.ToString("dd MMM yyyy", Russian).ToUpperInvariant().Replace(".", "")
                    : entry.Date,
                Title = entry.Title.Trim(),
                Excerpt = BuildExcerpt(entry.Excerpt, before, after),
                Body = before,
                TextBeforeImage = before,
                TextAfterImage = after,
                Image = image,
                ImageCaption = image is null ? "" : entry.ImageCaption?.Trim() ?? "",
                FontFamily = string.IsNullOrWhiteSpace(entry.FontFamily) ? "Inter" : entry.FontFamily,
                BodyFontSize = Math.Clamp(entry.BodyFontSize, 9, 40),
                TitleFontFamily = string.IsNullOrWhiteSpace(entry.TitleFontFamily) ? "Oswald" : entry.TitleFontFamily,
                TitleFontSize = Math.Clamp(entry.TitleFontSize, 14, 64)
            });
        }

        return result;
    }

    private static string BuildExcerpt(string? excerpt, string before, string after)
    {
        if (!string.IsNullOrWhiteSpace(excerpt))
        {
            return excerpt.Trim();
        }

        var source = string.Join(" ", new[] { before, after }
            .Where(text => !string.IsNullOrWhiteSpace(text)))
            .Trim();

        if (string.IsNullOrWhiteSpace(source))
        {
            return "Новость QUARGAME.";
        }

        return source.Length <= 170 ? source : source[..167].TrimEnd() + "…";
    }

    private static ImageSource? LoadChannelImage(string? path, string baseLocation)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                return null;
            }

            var value = path.Trim().Replace('\\', '/');

            if (Uri.TryCreate(value, UriKind.Absolute, out var absolute) &&
                (absolute.Scheme == Uri.UriSchemeHttp || absolute.Scheme == Uri.UriSchemeHttps))
            {
                return LoadRemoteBitmap(absolute);
            }

            if (Path.IsPathRooted(path))
            {
                return File.Exists(path) ? LoadBitmap(new Uri(path, UriKind.Absolute)) : null;
            }

            if (Uri.TryCreate(baseLocation, UriKind.Absolute, out var baseUri) &&
                (baseUri.Scheme == Uri.UriSchemeHttp || baseUri.Scheme == Uri.UriSchemeHttps))
            {
                var normalizedBase = baseLocation.EndsWith("/", StringComparison.Ordinal)
                    ? baseLocation
                    : baseLocation + "/";
                return LoadRemoteBitmap(new Uri(new Uri(normalizedBase), value));
            }

            var resolved = Path.Combine(baseLocation, path);
            return File.Exists(resolved) ? LoadBitmap(new Uri(resolved, UriKind.Absolute)) : null;
        }
        catch
        {
            return null;
        }
    }

    private static ImageSource? LoadBitmap(Uri uri)
    {
        try
        {
            var bitmap = new BitmapImage();
            bitmap.BeginInit();
            bitmap.CacheOption = BitmapCacheOption.OnLoad;
            bitmap.CreateOptions = BitmapCreateOptions.IgnoreImageCache;
            bitmap.UriSource = uri;
            bitmap.EndInit();
            bitmap.Freeze();
            return bitmap;
        }
        catch
        {
            return null;
        }
    }

    private static ImageSource? LoadRemoteBitmap(Uri uri)
    {
        var cachePath = BuildMediaCachePath(uri);

        try
        {
            var bytes = ImageHttp.GetByteArrayAsync(uri).GetAwaiter().GetResult();
            if (bytes.Length > 0)
            {
                TryWriteMediaCache(cachePath, bytes);
                if (File.Exists(cachePath))
                {
                    return LoadBitmap(new Uri(cachePath, UriKind.Absolute));
                }
            }
        }
        catch
        {
            // Нет сети — попробуем локальный кэш картинки.
        }

        try
        {
            return File.Exists(cachePath)
                ? LoadBitmap(new Uri(cachePath, UriKind.Absolute))
                : null;
        }
        catch
        {
            return null;
        }
    }

    private static string BuildMediaCachePath(Uri uri)
    {
        var fileName = Path.GetFileName(uri.LocalPath);
        if (string.IsNullOrWhiteSpace(fileName))
        {
            fileName = "news-image.png";
        }

        var invalid = Path.GetInvalidFileNameChars();
        var safeName = new string(fileName.Select(ch => invalid.Contains(ch) ? '_' : ch).ToArray());
        return Path.Combine(CacheMediaDirectory, safeName);
    }

    private static void TryWriteMediaCache(string path, byte[] bytes)
    {
        try
        {
            var directory = Path.GetDirectoryName(path);
            if (!string.IsNullOrWhiteSpace(directory))
            {
                Directory.CreateDirectory(directory);
            }

            File.WriteAllBytes(path, bytes);
        }
        catch
        {
            // Кэш картинок необязателен.
        }
    }

    private static void TryWriteCache(string json)
    {
        try
        {
            var directory = Path.GetDirectoryName(CacheFeedPath);
            if (!string.IsNullOrWhiteSpace(directory))
            {
                Directory.CreateDirectory(directory);
            }

            File.WriteAllText(CacheFeedPath, json);
        }
        catch
        {
            // Кэш необязателен.
        }
    }

    private static void TryDeleteCache()
    {
        try
        {
            if (File.Exists(CacheFeedPath))
            {
                File.Delete(CacheFeedPath);
            }
        }
        catch
        {
            // Кэш необязателен.
        }
    }

    public static IReadOnlyList<NewsItem> GetDemoNews()
    {
        return new List<NewsItem>
        {
            new()
            {
                Tag = "ЛАУНЧЕР",
                Date = "05 ДЕК 2026",
                Title = "Лаунчер: первый запуск",
                Excerpt = "Рабочий каркас готов: запуск игры, проверка файлов, настройки и демо-канал обновлений.",
                Body = "Собрали первую версию лаунчера «From the Bunker». Это ещё не финальный клиент, но уже рабочий инструмент: он находит игру в выбранной папке, запускает её, проверяет файлы и хранит настройки.\n\n" +
                       "Что уже есть:\n" +
                       "— выбор папки игры и автоматический поиск .exe;\n" +
                       "— запуск с правильным рабочим каталогом;\n" +
                       "— проверка количества файлов и размера сборки;\n" +
                       "— новости, настройки и быстрые ссылки на каналы команды;\n" +
                       "— интерфейс в стиле промо-сайта.\n\n" +
                       "Источник обновлений пока не подключён: кнопка проверки работает в демо-режиме. Когда появится файловый сервер или GitHub Releases, сюда добавится настоящая проверка версий и загрузка патчей.",
                Image = LoadDemoImage("news-bunker.jpg"),
                ImageCaption = "БУНКЕР 003 // АРХИВ"
            },
            new()
            {
                Tag = "ДНЕВНИК",
                Date = "28 НОЯ 2026",
                Title = "Дневник разработки #01 — Долина и точки контроля",
                Excerpt = "Как устроена карта, зачем нужны базовые лагеря и почему удержать точку сложнее, чем захватить.",
                Body = "Долина — не декорация. Каждая высота, мост и дом на карте влияют на то, кто контролирует ресурсы и пути снабжения.\n\n" +
                       "В основе матча — сеть точек: базы, лагеря, отдельные дома и транспортные узлы. Захват даёт плацдарм, но одновременно растягивает фронт. Чем больше территории, тем больше направлений нужно защищать.\n\n" +
                       "Сейчас мы тестируем темп захвата, стоимость укреплений и поведение ИИ на средних картах. Баланс ещё далёк от финала — и это нормально для альфы.",
                Image = LoadDemoImage("news-church.jpg"),
                ImageCaption = "ЦЕРКОВЬ ВОЗРОЖДЕНИЯ // IN-GAME"
            },
            new()
            {
                Tag = "ПАТЧ",
                Date = "21 НОЯ 2026",
                Title = "0.1.0-alpha: первые системы",
                Excerpt = "Внутренняя сборка: экономика, строительство, захват точек и базовый интерфейс командования.",
                Body = "Что вошло в сборку 0.1.0-alpha:\n\n" +
                       "— базовый цикл экономики: ресурсы, склады, расход на строительство;\n" +
                       "— первые здания и укрепления;\n" +
                       "— захват и удержание точек контроля;\n" +
                       "— интерфейс командования и тактическая карта;\n" +
                       "— ночной цикл и переключение освещения.\n\n" +
                       "Сборка пока внутренняя: мы не публикуем её до стабилизации сетевой части и первых тестов на внешних конфигурациях. Следите за новостями в Discord.",
                Image = LoadDemoImage("news-cannibal.jpg"),
                ImageCaption = "ХИЖИНА КАННИБАЛОВ // IN-GAME"
            },
            new()
            {
                Tag = "СОБЫТИЕ",
                Date = "12 НОЯ 2026",
                Title = "Альфа-тест: набор отрядов",
                Excerpt = "Открываем первый набор участников закрытой альфы. Подробности и форма — в Discord.",
                Body = "Мы начинаем набирать первую волну тестировщиков. Нужны люди, готовые не только играть, но и писать короткие отчёты: что понятно, что ломается, где скучно.\n\n" +
                       "Что понадобится:\n" +
                       "— Windows-ПК и желание играть в RTS;\n" +
                       "— Discord для связи с командой;\n" +
                       "— готовность тестировать сырые механики и терпеть баги.\n\n" +
                       "Заявки и все детали — в Discord-сервере QUARGAME. Ссылка есть на экране «Поддержка» и на сайте проекта.",
                Image = LoadDemoImage("news-village.jpg"),
                ImageCaption = "ДЕРЕВНЯ // IN-GAME"
            }
        };
    }

    private static ImageSource? LoadDemoImage(string fileName)
    {
        try
        {
            var image = new BitmapImage();
            image.BeginInit();
            image.UriSource = new Uri($"pack://application:,,,/Assets/Images/{fileName}", UriKind.Absolute);
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.EndInit();
            image.Freeze();
            return image;
        }
        catch
        {
            return null;
        }
    }
}
