using System.Net;
using LauncherVI;

internal sealed class WorkshopPreviewChecks : HttpMessageHandler
{
    public HttpStatusCode Status = HttpStatusCode.OK;
    public byte[] Data = [0xff, 0xd8, 0xff, 0xd9];
    public int Calls;

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Calls++;
        var result = new HttpResponseMessage(Status) { RequestMessage = request, Content = new ByteArrayContent(Data) };
        if (Status == HttpStatusCode.Redirect) result.Headers.Location = new Uri("https://example.org/cover.jpg");
        return Task.FromResult(result);
    }

    internal static async Task CheckImagesAsync(string directory)
    {
        var files = Directory.GetFiles(directory);
        if (files.Length == 0) throw new InvalidOperationException("No preview fixtures.");
        foreach (var path in files)
        {
            byte[] data = await File.ReadAllBytesAsync(path);
            if (!WorkshopPreview.MatchesType(path, data)) throw new InvalidDataException(Path.GetFileName(path));
            using var image = await WorkshopPreview.DecodeAsync(data, default);
            if (image is null || image.PixelWidth > 960 || image.PixelHeight > 540)
                throw new InvalidDataException(Path.GetFileName(path));
            Console.WriteLine($"{Path.GetFileName(path)} {data.Length} bytes -> {image.PixelWidth} x {image.PixelHeight}");
        }
    }

    internal static async Task RunAsync()
    {
        static void Require(bool ok, string message)
        {
            if (!ok) throw new InvalidOperationException(message);
        }
        var (items, counts, _) = LauncherWorkshopCatalogParser.ParseExtensionsJson("""
            {"items":[
              {"kind":"mod","id":"demo.mod","screenshots":["https://dl.ramirinko.top/workshop/thumb.jpg"]},
              {"kind":"plugin","id":"demo.plugin","screenshots":["https://dl.ramirinko.top/workshop/cover.webp"]},
              {"kind":"mod","id":"demo.bad","screenshots":["https://example.org/a.png","https://dl.ramirinko.top/workshop/b.png"]},
              {"kind":"plugin","id":"demo.empty","screenshots":[]}
            ]}
            """);
        Require(items[0].PreviewImage?.AbsolutePath == "/workshop/thumb.jpg" &&
            items[1].PreviewImage?.AbsolutePath == "/workshop/cover.webp", "first screenshot");
        Require(items.Skip(2).All(i => i.PreviewImage is null), "bad first image must not fall through");
        var themes = LauncherThemeCatalog.Parse("""
            {"schemaVersion":1,"packs":[{"id":"demo","displayName":"Demo","gameVariant":"vi","version":"1",
            "sizeBytes":1,"sha256":"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa",
            "url":"theme-packs/demo/1/demo.vitheme","previewImage":"theme-packs/demo/preview.png"}]}
            """, new Uri(LauncherThemeCatalog.DefaultUrl));
        var theme = LauncherWorkshopCatalogParser.MergeWithThemes(items, counts, themes).Single(i => i.Kind == "theme");
        Require(theme.PreviewImage?.AbsoluteUri == "https://dl.ramirinko.top/theme-packs/demo/preview.png", "theme preview");
        foreach (string raw in new[] { "http://dl.ramirinko.top/workshop/a.jpg", "https://dl.ramirinko.top.example/workshop/a.jpg",
            "https://user@dl.ramirinko.top/workshop/a.jpg", "https://dl.ramirinko.top:8443/workshop/a.jpg",
            "https://dl.ramirinko.top/theme-packs/a.jpg", "https://dl.ramirinko.top/workshop/a.jpg?secret=x",
            "https://dl.ramirinko.top/workshop/%2f/a.jpg", "https://dl.ramirinko.top/workshop/../a.jpg",
            "https://dl.ramirinko.top/workshop/a.svg", "https://dl.ramirinko.top/workshop/a.gif" })
            Require(LauncherWorkshopCatalogParser.PreviewUri(raw, false) is null, "rejected preview URL");
        var handler = new WorkshopPreviewChecks();
        using var client = new HttpClient(handler);
        Require(await WorkshopPreview.FetchAsync(items[0], client, default) is not null, "JPEG header");
        Require(await WorkshopPreview.FetchAsync(items[1], client, default) is null, "wrong content type");
        Require(!WorkshopPreview.MatchesType("a.webp", "RIFF1234WEBPANIM"u8), "animated WebP");
        Require(WorkshopPreview.MatchesType("a.webp", "RIFF1234WEBPVP8 "u8), "WebP");
        handler.Status = HttpStatusCode.Redirect;
        Require(await WorkshopPreview.FetchAsync(items[0], client, default) is null && handler.Calls == 3, "redirect refusal");
        handler.Status = HttpStatusCode.OK;
        handler.Data = new byte[WorkshopPreview.MaxBytes + 1];
        Require(await WorkshopPreview.FetchAsync(items[0], client, default) is null, "size cap");
    }
}
