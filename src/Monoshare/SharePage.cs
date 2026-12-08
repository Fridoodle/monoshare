using System.Net;
using System.Text;
namespace Monoshare;

// What the page shows. Chat apps build their preview from the Open Graph tags; browsers get a player or the
// image (when the browser can show it) and always a download button.
// VideoUrl: what the page's player plays (null: no player). EmbedUrl: the og:video chat apps play (null: none).
// AudioUrl: what the page's audio player plays (null: none). ViewUrl: the file in the browser's own viewer (null: none).
internal sealed record SharePageInfo(string Title, string Description, string PageUrl, string FileUrl,
    string? ImageUrl = null, int ImageWidth = 0, int ImageHeight = 0, string? VideoUrl = null,
    string? EmbedUrl = null, int EmbedWidth = 0, int EmbedHeight = 0, bool ShowImage = false, string? AudioUrl = null, string? ViewUrl = null);

internal static class SharePage
{
    public static string Describe(long bytes, TimeSpan? duration = null, int width = 0, int height = 0)
    {
        var parts = new List<string>();
        if (duration is { } d && d > TimeSpan.Zero) parts.Add(d.TotalHours >= 1 ? $"{(int)d.TotalHours}:{d.Minutes:00}:{d.Seconds:00}" : $"{(int)d.TotalMinutes}:{d.Seconds:00}");
        if (width > 0 && height > 0) parts.Add($"{width}×{height}");
        parts.Add(SharePolicy.Size(bytes));
        return string.Join(" · ", parts);
    }
    public static string Build(SharePageInfo p)
    {
        string E(string value) => WebUtility.HtmlEncode(value);
        var html = new StringBuilder();
        html.Append("<!doctype html><html lang=\"en\"><head><meta charset=\"utf-8\"><meta name=\"viewport\" content=\"width=device-width,initial-scale=1\"><meta name=\"robots\" content=\"noindex\">");
        html.Append($"<title>{E(p.Title)}</title>");
        void Meta(string property, string value) => html.Append($"<meta property=\"{property}\" content=\"{E(value)}\">");
        Meta("og:site_name", "MonoShare"); Meta("og:type", p.EmbedUrl != null ? "video.other" : "website"); Meta("og:title", p.Title); Meta("og:description", p.Description); Meta("og:url", p.PageUrl);
        if (p.ImageUrl != null)
        {
            Meta("og:image", p.ImageUrl); Meta("og:image:secure_url", p.ImageUrl);
            if (p.ImageWidth > 0 && p.ImageHeight > 0) { Meta("og:image:width", p.ImageWidth.ToString()); Meta("og:image:height", p.ImageHeight.ToString()); }
        }
        if (p.EmbedUrl != null)
        {
            Meta("og:video", p.EmbedUrl); Meta("og:video:secure_url", p.EmbedUrl); Meta("og:video:type", "video/mp4"); Meta("og:video:width", p.EmbedWidth.ToString()); Meta("og:video:height", p.EmbedHeight.ToString());
        }
        string card = p.EmbedUrl != null ? "player" : p.ImageUrl != null ? "summary_large_image" : "summary";
        html.Append($"<meta name=\"twitter:card\" content=\"{card}\"><meta name=\"twitter:title\" content=\"{E(p.Title)}\">");
        if (p.ImageUrl != null) html.Append($"<meta name=\"twitter:image\" content=\"{E(p.ImageUrl)}\">");
        html.Append("<style>html,body{margin:0;height:100%;background:#0c0c0c;color:#f0f0f0;font:14px Segoe UI,system-ui,sans-serif}main{min-height:100%;display:flex;flex-direction:column;align-items:center;justify-content:center;gap:14px;padding:16px;box-sizing:border-box;text-align:center}video,img{max-width:100%;max-height:80vh;background:#000}audio{width:min(480px,100%)}h1{margin:0;font-size:16px;font-weight:600;word-break:break-all}p{margin:0;color:#a0a0a0}a{display:inline-block;padding:10px 22px;border:1px solid #f0f0f0;border-radius:6px;color:#0c0c0c;background:#f0f0f0;text-decoration:none;font-weight:600}a:hover,a.v{background:#0c0c0c;color:#f0f0f0}a.v:hover{background:#f0f0f0;color:#0c0c0c}div{display:flex;gap:10px}</style></head><body><main>");
        if (p.VideoUrl != null) html.Append($"<video src=\"{E(p.VideoUrl)}\"{(p.ImageUrl != null ? $" poster=\"{E(p.ImageUrl)}\"" : "")} controls playsinline preload=\"metadata\"></video>");
        else if (p.ShowImage && p.ImageUrl != null) html.Append($"<img src=\"{E(p.ImageUrl)}\" alt=\"{E(p.Title)}\">");
        if (p.AudioUrl != null) html.Append($"<audio src=\"{E(p.AudioUrl)}\" controls preload=\"metadata\"></audio>");
        html.Append($"<h1>{E(p.Title)}</h1><p>{E(p.Description)}</p><div>");
        if (p.ViewUrl != null) html.Append($"<a class=\"v\" href=\"{E(p.ViewUrl)}\" target=\"_blank\" rel=\"noopener\">View</a>");
        html.Append($"<a href=\"{E(p.FileUrl)}?download\" download>Download</a></div>");
        html.Append("</main></body></html>");
        return html.ToString();
    }
}
