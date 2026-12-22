using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace DlsiteCollector;

internal sealed class DmmProduct
{
    public DmmProduct(
        string contentId,
        string name,
        string? makerName,
        string? releaseDate,
        string? imageUrl,
        string? imageExtension,
        string productUrl,
        string? backgroundImageUrl = null,
        string? backgroundImageExtension = null)
    {
        ContentId = contentId;
        Name = name;
        MakerName = makerName;
        ReleaseDate = releaseDate;
        ImageUrl = imageUrl;
        ImageExtension = imageExtension;
        BackgroundImageUrl = backgroundImageUrl;
        BackgroundImageExtension = backgroundImageExtension;
        ProductUrl = productUrl;
    }

    public string ContentId { get; }

    public string Name { get; }

    public string? MakerName { get; }

    public string? ReleaseDate { get; }

    public string? ImageUrl { get; }

    public string? ImageExtension { get; }

    public string? BackgroundImageUrl { get; }

    public string? BackgroundImageExtension { get; }

    public string ProductUrl { get; }
}

internal static class DmmProductParser
{
    private static readonly Regex LdJsonPattern = new(
        "<script[^>]*type=[\"']application/ld\\+json[\"'][^>]*>([\\s\\S]*?)</script>",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex MetaTagPattern = new(
        "<meta\\s+[^>]*?(?:property|name)=[\"'](og:[^\"']+)[\"'][^>]*?content=[\"']([^\"']*)[\"'][^>]*?>",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex MetaTagReversePattern = new(
        "<meta\\s+[^>]*?content=[\"']([^\"']*)[\"'][^>]*?(?:property|name)=[\"'](og:[^\"']+)[\"'][^>]*?>",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex SampleImagePattern = new(
        "https://(?:doujin-assets|pics)\\.dmm\\.(?:co\\.jp|com)/[^\"'\\s<>]*?jp-0*1\\.(?:jpg|jpeg|png|webp)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex ReleaseDatePattern = new(
        "(?:配信開始日|発売日)[\\s\\S]{0,400}?(\\d{4})[/-](\\d{2})[/-](\\d{2})",
        RegexOptions.CultureInvariant);

    public static bool TryParse(string html, string requestedId, string fallbackUrl, out DmmProduct? product)
    {
        return TryParse(html, requestedId, fallbackUrl, out product, out _);
    }

    public static bool TryParse(string html, string requestedId, string fallbackUrl, out DmmProduct? product, out bool isIdMismatch)
    {
        product = null;
        isIdMismatch = false;
        if (string.IsNullOrWhiteSpace(html))
        {
            return false;
        }

        string? name = null;
        string? makerName = null;
        string? productUrl = null;
        string? imageUrl = null;
        string? backgroundUrl = null;
        string? breadcrumbMaker = null;
        string? sku = null;

        foreach (Match match in LdJsonPattern.Matches(html))
        {
            var json = CleanLdJson(match.Groups[1].Value);
            if (json.Length == 0)
            {
                continue;
            }

            JsonDocument document;
            try
            {
                document = JsonDocument.Parse(json);
            }
            catch (JsonException)
            {
                continue;
            }

            using (document)
            {
                InspectLdJsonElement(
                    document.RootElement,
                    ref name,
                    ref makerName,
                    ref productUrl,
                    ref imageUrl,
                    ref backgroundUrl,
                    ref breadcrumbMaker,
                    ref sku);
            }
        }

        var og = ReadOpenGraph(html);
        if (string.IsNullOrWhiteSpace(name) && og.TryGetValue("og:title", out var ogTitle))
        {
            name = ogTitle;
        }

        if (string.IsNullOrWhiteSpace(imageUrl) && og.TryGetValue("og:image", out var ogImage))
        {
            imageUrl = NormalizeHttpUrl(ogImage);
        }

        if (string.IsNullOrWhiteSpace(productUrl) && og.TryGetValue("og:url", out var ogUrl))
        {
            productUrl = NormalizeHttpUrl(ogUrl);
        }

        if (string.IsNullOrWhiteSpace(makerName))
        {
            makerName = breadcrumbMaker;
        }

        if (string.IsNullOrWhiteSpace(name))
        {
            return false;
        }

        if (!string.IsNullOrWhiteSpace(sku)
            && DmmIds.TryNormalize(sku, out var normalizedSku)
            && !string.Equals(normalizedSku, requestedId, StringComparison.OrdinalIgnoreCase))
        {
            isIdMismatch = true;
            return false;
        }

        if (string.IsNullOrWhiteSpace(productUrl))
        {
            productUrl = NormalizeHttpUrl(fallbackUrl) ?? fallbackUrl;
        }

        if (DmmIds.TryExtractFromUrl(productUrl, out var parsedUrlId)
            && !string.Equals(parsedUrlId, requestedId, StringComparison.OrdinalIgnoreCase))
        {
            isIdMismatch = true;
            return false;
        }

        if (string.IsNullOrWhiteSpace(backgroundUrl))
        {
            var sampleMatch = SampleImagePattern.Match(html);
            if (sampleMatch.Success)
            {
                backgroundUrl = sampleMatch.Value;
            }
        }

        if (string.IsNullOrWhiteSpace(backgroundUrl))
        {
            backgroundUrl = imageUrl;
        }

        var releaseDate = ExtractReleaseDate(html);
        product = new DmmProduct(
            requestedId,
            name.Trim(),
            string.IsNullOrWhiteSpace(makerName) ? null : makerName.Trim(),
            releaseDate,
            imageUrl,
            ExtensionFromUrl(imageUrl),
            productUrl,
            backgroundUrl,
            ExtensionFromUrl(backgroundUrl));
        return true;
    }

    private static string CleanLdJson(string raw)
    {
        var text = raw.Trim();
        if (text.StartsWith("//<![CDATA[", StringComparison.Ordinal))
        {
            text = text.Substring("//<![CDATA[".Length);
        }
        else if (text.StartsWith("<![CDATA[", StringComparison.Ordinal))
        {
            text = text.Substring("<![CDATA[".Length);
        }

        text = text.Trim();
        if (text.EndsWith("//]]>", StringComparison.Ordinal))
        {
            text = text.Substring(0, text.Length - "//]]>".Length);
        }
        else if (text.EndsWith("]]>", StringComparison.Ordinal))
        {
            text = text.Substring(0, text.Length - "]]>".Length);
        }

        return text.Trim().TrimEnd(';').Trim();
    }

    private static void InspectLdJsonElement(
        JsonElement element,
        ref string? name,
        ref string? makerName,
        ref string? productUrl,
        ref string? imageUrl,
        ref string? backgroundUrl,
        ref string? breadcrumbMaker,
        ref string? sku)
    {
        if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in element.EnumerateArray())
            {
                InspectLdJsonElement(item, ref name, ref makerName, ref productUrl, ref imageUrl, ref backgroundUrl, ref breadcrumbMaker, ref sku);
            }

            return;
        }

        if (element.ValueKind != JsonValueKind.Object)
        {
            return;
        }

        var type = ReadString(element, "@type");
        if (string.Equals(type, "Product", StringComparison.OrdinalIgnoreCase))
        {
            if (string.IsNullOrWhiteSpace(name))
            {
                name = DecodeText(ReadString(element, "name"));
            }

            if (string.IsNullOrWhiteSpace(sku))
            {
                sku = DecodeText(ReadString(element, "sku"));
            }

            if (string.IsNullOrWhiteSpace(makerName)
                && element.TryGetProperty("brand", out var brand)
                && brand.ValueKind == JsonValueKind.Object)
            {
                makerName = DecodeText(ReadString(brand, "name"));
            }

            if (string.IsNullOrWhiteSpace(productUrl)
                && element.TryGetProperty("offers", out var offers)
                && offers.ValueKind == JsonValueKind.Object)
            {
                productUrl = NormalizeHttpUrl(ReadString(offers, "url"));
            }

            if (element.TryGetProperty("image", out var image))
            {
                ReadProductImages(image, ref imageUrl, ref backgroundUrl);
            }

            return;
        }

        if (string.Equals(type, "BreadcrumbList", StringComparison.OrdinalIgnoreCase)
            && string.IsNullOrWhiteSpace(breadcrumbMaker)
            && element.TryGetProperty("itemListElement", out var items)
            && items.ValueKind == JsonValueKind.Array)
        {
            foreach (var listItem in items.EnumerateArray())
            {
                if (listItem.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                var itemUrl = "";
                var itemName = "";
                if (listItem.TryGetProperty("item", out var itemObj))
                {
                    if (itemObj.ValueKind == JsonValueKind.Object)
                    {
                        itemUrl = ReadString(itemObj, "@id") ?? ReadString(itemObj, "url") ?? "";
                        itemName = ReadString(itemObj, "name") ?? "";
                    }
                    else if (itemObj.ValueKind == JsonValueKind.String)
                    {
                        itemUrl = itemObj.GetString() ?? "";
                        itemName = ReadString(listItem, "name") ?? "";
                    }
                }

                if ((itemUrl.IndexOf("article=maker", StringComparison.OrdinalIgnoreCase) >= 0
                     || itemUrl.IndexOf("maker=", StringComparison.OrdinalIgnoreCase) >= 0)
                    && !string.IsNullOrWhiteSpace(itemName))
                {
                    breadcrumbMaker = DecodeText(itemName);
                    break;
                }
            }
        }
    }

    private static void ReadProductImages(JsonElement image, ref string? imageUrl, ref string? backgroundUrl)
    {
        var urls = new List<string>();
        if (image.ValueKind == JsonValueKind.String)
        {
            var normalized = NormalizeHttpUrl(image.GetString());
            if (normalized is not null)
            {
                urls.Add(normalized);
            }
        }
        else if (image.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in image.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.String)
                {
                    continue;
                }

                var normalized = NormalizeHttpUrl(item.GetString());
                if (normalized is not null)
                {
                    urls.Add(normalized);
                }
            }
        }

        if (urls.Count == 0)
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(imageUrl))
        {
            imageUrl = urls[0];
        }

        if (string.IsNullOrWhiteSpace(backgroundUrl))
        {
            foreach (var candidate in urls)
            {
                if (!string.Equals(candidate, imageUrl, StringComparison.OrdinalIgnoreCase))
                {
                    backgroundUrl = candidate;
                    break;
                }
            }
        }
    }

    private static Dictionary<string, string> ReadOpenGraph(string html)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (Match match in MetaTagPattern.Matches(html))
        {
            var key = match.Groups[1].Value.Trim();
            var value = DecodeText(match.Groups[2].Value);
            if (!string.IsNullOrWhiteSpace(value) && !map.ContainsKey(key))
            {
                map[key] = value!;
            }
        }

        foreach (Match match in MetaTagReversePattern.Matches(html))
        {
            var value = DecodeText(match.Groups[1].Value);
            var key = match.Groups[2].Value.Trim();
            if (!string.IsNullOrWhiteSpace(value) && !map.ContainsKey(key))
            {
                map[key] = value!;
            }
        }

        return map;
    }

    private static string? ExtractReleaseDate(string html)
    {
        var match = ReleaseDatePattern.Match(html);
        if (!match.Success)
        {
            return null;
        }

        var candidate = match.Groups[1].Value + "-" + match.Groups[2].Value + "-" + match.Groups[3].Value;
        return DateTime.TryParseExact(candidate, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _)
            ? candidate
            : null;
    }

    private static string? ReadString(JsonElement element, string propertyName)
    {
        if (!element.TryGetProperty(propertyName, out var value))
        {
            return null;
        }

        return value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    }

    private static string? DecodeText(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        return WebUtility.HtmlDecode(value).Trim();
    }

    private static string? NormalizeHttpUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            return null;
        }

        var trimmed = WebUtility.HtmlDecode(url).Trim();
        if (trimmed.StartsWith("//", StringComparison.Ordinal))
        {
            trimmed = "https:" + trimmed;
        }

        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri))
        {
            return null;
        }

        return uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps
            ? uri.AbsoluteUri
            : null;
    }

    private static string? ExtensionFromUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url) || !Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            return null;
        }

        var ext = Path.GetExtension(uri.AbsolutePath).TrimStart('.').ToLowerInvariant();
        return ext.Length == 0 ? "jpg" : ext;
    }
}
