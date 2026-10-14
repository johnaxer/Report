using System.Text.Encodings.Web;
using Report.Web.Options;

namespace Report.Web.Services;

public static class HomePageRenderer
{
    public static string Render(string template, BrandingOptions branding, string news = "", PathString pathBase = default)
    {
        var newsHtml = string.IsNullOrWhiteSpace(news)
            ? "<div class=\"announcements-empty\"><div><h3>目前沒有公告</h3><p>最新的網站消息將在這裡發布。</p></div></div>"
            : "<div class=\"news-content\">" + NewsMarkdownRenderer.Render(news) + "</div>";
        return template
            .Replace("{{APPLICATION_BASE}}", HtmlEncoder.Default.Encode(ApplicationPath.Url(pathBase)), StringComparison.Ordinal)
            .Replace("{{FILES_RETURN_URL}}", Uri.EscapeDataString(ApplicationPath.Url(pathBase, "/files")), StringComparison.Ordinal)
            .Replace("{{WEBSITE_NAME}}", HtmlEncoder.Default.Encode(branding.WebsiteName), StringComparison.Ordinal)
            .Replace("{{ENGLISH_ABBREVIATION}}", HtmlEncoder.Default.Encode(branding.EnglishAbbreviation), StringComparison.Ordinal)
            .Replace("{{NEWS_CONTENT}}", newsHtml, StringComparison.Ordinal);
    }
}
