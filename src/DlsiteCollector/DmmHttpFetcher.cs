using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace DlsiteCollector;

internal interface IDmmFetcher
{
    Task<DmmFetchResult> FetchAsync(string contentId, string? explicitProductUrl, CancellationToken cancellationToken);
}

internal sealed class DmmFetchResult
{
    public DmmProduct? Product { get; init; }

    public byte[]? CoverBytes { get; init; }

    public string? CoverExtension { get; init; }

    public byte[]? BackgroundBytes { get; init; }

    public string? BackgroundExtension { get; init; }

    public string? Error { get; init; }

    public bool Succeeded => Product is not null && Error is null;
}

internal sealed class DmmHttpFetcher : IDmmFetcher
{
    private readonly HttpClient http;

    public DmmHttpFetcher()
        : this(CreateClient())
    {
    }

    public DmmHttpFetcher(HttpClient http)
    {
        this.http = http;
    }

    public async Task<DmmFetchResult> FetchAsync(string contentId, string? explicitProductUrl, CancellationToken cancellationToken)
    {
        string? lastError = null;
        foreach (var candidateUrl in CandidateUrls(contentId, explicitProductUrl))
        {
            var result = await TryFetchPageAsync(contentId, candidateUrl, cancellationToken).ConfigureAwait(false);
            if (result.Succeeded || result.Product is not null)
            {
                return result;
            }

            lastError = result.Error;
        }

        return new DmmFetchResult { Error = lastError ?? "DMM product was not found." };
    }

    private static IReadOnlyList<string> CandidateUrls(string contentId, string? explicitProductUrl)
    {
        if (!string.IsNullOrWhiteSpace(explicitProductUrl)
            && Uri.TryCreate(explicitProductUrl, UriKind.Absolute, out var uri)
            && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps))
        {
            return [uri.AbsoluteUri];
        }

        var escaped = Uri.EscapeDataString(contentId);
        if (contentId.StartsWith("d_", StringComparison.OrdinalIgnoreCase))
        {
            return
            [
                "https://www.dmm.co.jp/dc/doujin/-/detail/=/cid=" + escaped + "/"
            ];
        }

        return
        [
            "https://dlsoft.dmm.co.jp/detail/" + escaped + "/",
            "https://dlsoft.dmm.com/detail/" + escaped + "/",
            "https://www.dmm.co.jp/dc/doujin/-/detail/=/cid=" + escaped + "/"
        ];
    }

    private async Task<DmmFetchResult> TryFetchPageAsync(string contentId, string url, CancellationToken cancellationToken)
    {
        string? html;
        try
        {
            var bytes = await GetBytesWithRetryAsync(url, cancellationToken).ConfigureAwait(false);
            html = bytes is null ? null : Encoding.UTF8.GetString(bytes);
        }
        catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException or InvalidOperationException)
        {
            return new DmmFetchResult { Error = exception.Message };
        }

        if (html is null)
        {
            return new DmmFetchResult { Error = "DMM product was not found." };
        }

        if (!DmmProductParser.TryParse(html, contentId, url, out var product) || product is null)
        {
            return new DmmFetchResult { Error = "DMM product metadata could not be parsed." };
        }

        byte[]? coverBytes = null;
        string? coverExtension = null;
        if (!string.IsNullOrWhiteSpace(product.ImageUrl))
        {
            try
            {
                coverBytes = await GetBytesWithRetryAsync(product.ImageUrl, cancellationToken).ConfigureAwait(false);
                if (coverBytes is null || coverBytes.Length == 0)
                {
                    return new DmmFetchResult { Product = product, Error = "Cover image was empty." };
                }

                coverExtension = string.IsNullOrWhiteSpace(product.ImageExtension) ? ExtensionFromUrl(product.ImageUrl) : product.ImageExtension;
            }
            catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException or InvalidOperationException)
            {
                return new DmmFetchResult { Product = product, Error = "Cover download failed: " + exception.Message };
            }
        }

        byte[]? backgroundBytes = null;
        string? backgroundExtension = null;
        if (!string.IsNullOrWhiteSpace(product.BackgroundImageUrl))
        {
            if (coverBytes is not null && string.Equals(product.BackgroundImageUrl, product.ImageUrl, StringComparison.OrdinalIgnoreCase))
            {
                backgroundBytes = coverBytes;
                backgroundExtension = coverExtension;
            }
            else
            {
                try
                {
                    backgroundBytes = await GetBytesWithRetryAsync(product.BackgroundImageUrl, cancellationToken).ConfigureAwait(false);
                    if (backgroundBytes is null || backgroundBytes.Length == 0)
                    {
                        return new DmmFetchResult { Product = product, Error = "Background image was empty." };
                    }

                    backgroundExtension = string.IsNullOrWhiteSpace(product.BackgroundImageExtension)
                        ? ExtensionFromUrl(product.BackgroundImageUrl)
                        : product.BackgroundImageExtension;
                }
                catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException or InvalidOperationException)
                {
                    return new DmmFetchResult { Product = product, Error = "Background download failed: " + exception.Message };
                }
            }
        }

        return new DmmFetchResult
        {
            Product = product,
            CoverBytes = coverBytes,
            CoverExtension = coverExtension,
            BackgroundBytes = backgroundBytes,
            BackgroundExtension = backgroundExtension
        };
    }

    private async Task<byte[]?> GetBytesWithRetryAsync(string url, CancellationToken cancellationToken)
    {
        for (var attempt = 1; attempt <= 3; attempt++)
        {
            try
            {
                using var response = await http.GetAsync(url, cancellationToken).ConfigureAwait(false);
                if ((int)response.StatusCode == 404)
                {
                    return null;
                }

                if ((int)response.StatusCode == 429 || (int)response.StatusCode >= 500)
                {
                    if (attempt == 3)
                    {
                        throw new HttpRequestException("HTTP " + (int)response.StatusCode);
                    }

                    await Task.Delay(TimeSpan.FromSeconds(attempt), cancellationToken).ConfigureAwait(false);
                    continue;
                }

                response.EnsureSuccessStatusCode();
                return await response.Content.ReadAsByteArrayAsync().ConfigureAwait(false);
            }
            catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested && attempt < 3)
            {
                await Task.Delay(TimeSpan.FromSeconds(attempt), cancellationToken).ConfigureAwait(false);
            }
        }

        throw new HttpRequestException("Request failed.");
    }

    private static HttpClient CreateClient()
    {
        var cookies = new CookieContainer();
        cookies.Add(new Uri("https://www.dmm.co.jp"), new Cookie("age_check_done", "1", "/", ".dmm.co.jp"));
        cookies.Add(new Uri("https://www.dmm.com"), new Cookie("age_check_done", "1", "/", ".dmm.com"));
        var handler = new HttpClientHandler
        {
            CookieContainer = cookies,
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate
        };
        var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(30) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("LocalGameCatalogCollector/1.0");
        client.DefaultRequestHeaders.Accept.ParseAdd("text/html,application/xhtml+xml,image/*;q=0.8,*/*;q=0.5");
        return client;
    }

    private static string ExtensionFromUrl(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            return "jpg";
        }

        var extension = Path.GetExtension(uri.AbsolutePath).TrimStart('.').ToLowerInvariant();
        return extension.Length == 0 ? "jpg" : extension;
    }
}
