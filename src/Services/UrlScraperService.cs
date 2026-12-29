using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Web;
using WallpaperApp.Models;

namespace WallpaperApp.Services;

public sealed class UrlScraperService
{
    private const long MaxImageBytes = 60L * 1024 * 1024;
    private const long MinImageBytes = 12 * 1024; // Reject tiny UI assets & blank placeholders

    private static readonly Regex NonWallpaperUrlRegex = new(
        @"(?:/|_|-|\b)(avatar|profile|icon|favicon|logo|badge|emoji|emote|sticker|button|btn|sprite|advert|/ads/|adserver|tracking|pixel|analytics|widget|gravatar|spacer|blank|placeholder|loading|spinner|arrow|qrcode|qr_code|captcha|watermark)(?:/|_|-|\b|\.)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex ThumbnailUrlRegex = new(
        @"(?:/|_|-)(thumb|thumbs|thumbnail|small|tiny|mini|xs|sm|ico|w150|w200|w250|w300|w320|w400|w480|s160|s200|s320|s400|s480|avt)(?:/|_|-|\.)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex SmallUiFileRegex = new(
        @"/(?:logo|menu[-_]?mobile|fav|fb|twitter|pinterest|instagram|youtube|discord|share|avt)\.(?:png|jpe?g|webp)$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex ResolutionHintRegex = new(
        @"(\d{3,5})\s*[xX×]\s*(\d{3,5})",
        RegexOptions.Compiled);

    private static readonly Regex DetailPageLinkRegex = new(
        @"(?:/(?:w|wallpaper|wallpapers|wall|photo|view|download|full|original|image|img)/[^""'\s<>#?]+|/20\d\d/\d\d/[^""'\s<>#?]+\.html)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly HttpClient Http = CreateHttpClient();
    private readonly StorageService _storage;

    public UrlScraperService(StorageService storage)
    {
        _storage = storage;
    }

    private static HttpClient CreateHttpClient()
    {
        var handler = new HttpClientHandler
        {
            AutomaticDecompression = DecompressionMethods.All,
            AllowAutoRedirect = true,
            MaxAutomaticRedirections = 10
        };
        var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(25) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd(
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36");
        client.DefaultRequestHeaders.Accept.ParseAdd(
            "text/html,application/xhtml+xml,application/xml;q=0.9,image/avif,image/webp,image/png,image/jpeg,*/*;q=0.8");
        client.DefaultRequestHeaders.AcceptLanguage.ParseAdd("en-US,en;q=0.9");
        return client;
    }

    public static List<string> ParseUrlsFromText(string rawText)
    {
        var results = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(rawText)) return results;

        // Split glued URLs like "https://a.com/xhttps://b.com/y" cleanly
        rawText = Regex.Replace(rawText, @"(?<!^)https?://", " $0", RegexOptions.IgnoreCase);

        var urlMatches = Regex.Matches(rawText, @"https?://[^\s""'<>()\[\]{}]+", RegexOptions.IgnoreCase);
        foreach (Match m in urlMatches)
        {
            string cleaned = m.Value.TrimEnd('.', ',', ';', ')', ']', '"', '\'');
            if (Uri.TryCreate(cleaned, UriKind.Absolute, out var uri) &&
                (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps) &&
                seen.Add(uri.AbsoluteUri))
            {
                results.Add(uri.AbsoluteUri);
            }
        }

        foreach (var rawLine in rawText.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            string line = rawLine.Trim().Trim('"', '\'');
            if (string.IsNullOrWhiteSpace(line) || line.StartsWith('#') || line.StartsWith("//")) continue;
            if (!line.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
                !line.StartsWith("https://", StringComparison.OrdinalIgnoreCase) &&
                line.Contains('.') && !line.Contains(' '))
            {
                string candidate = "https://" + line;
                if (Uri.TryCreate(candidate, UriKind.Absolute, out var uri) && seen.Add(uri.AbsoluteUri))
                {
                    results.Add(uri.AbsoluteUri);
                }
            }
        }
        return results;
    }

    private static readonly Regex WallpaperBoostRegex = new(
        @"(wallpaper|desktop|4k|uhd|2k|qhd|fhd|1080p?|1440p?|2160p?|3840|2560|1920|original|fullsize|full_size|keyvisual|key_visual|/kv|artwork|background)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static long EstimateResolutionScore(string url, string label = "")
    {
        long score = 0;
        string combined = $"{url} {label}";
        foreach (Match m in ResolutionHintRegex.Matches(combined))
        {
            if (int.TryParse(m.Groups[1].Value, out int w) && int.TryParse(m.Groups[2].Value, out int h)
                && w >= 640 && h >= 360 && w <= 16384 && h <= 16384)
            {
                long area = (long)w * h;
                if (area > score) score = area;
            }
        }
        if (Regex.IsMatch(combined, @"\b(original|raw|fullsize|full_size|source|master)\b", RegexOptions.IgnoreCase)) score += 20_000_000;
        if (Regex.IsMatch(combined, @"(?:^|[^a-z])(8k|4320p?)(?:[^a-z]|$)", RegexOptions.IgnoreCase)) score = Math.Max(score, 33_000_000);
        if (Regex.IsMatch(combined, @"(?:^|[^a-z])(5k|2880p?)(?:[^a-z]|$)", RegexOptions.IgnoreCase)) score = Math.Max(score, 14_700_000);
        if (Regex.IsMatch(combined, @"(?:^|[^a-z])(4k|uhd|2160p?)(?:[^a-z]|$)", RegexOptions.IgnoreCase)) score = Math.Max(score, 8_300_000);
        if (Regex.IsMatch(combined, @"(?:^|[^a-z])(2k|qhd|1440p?)(?:[^a-z]|$)", RegexOptions.IgnoreCase)) score = Math.Max(score, 3_680_000);
        if (Regex.IsMatch(combined, @"(?:^|[^a-z])(fhd|1080p?)(?:[^a-z]|$)", RegexOptions.IgnoreCase)) score = Math.Max(score, 2_070_000);
        if (Regex.IsMatch(combined, @"\b(download)\b", RegexOptions.IgnoreCase)) score += 500_000;
        // Strongly prefer desktop PC wallpapers over mobile/phone portrait variants
        if (Regex.IsMatch(combined, @"(?:-pc-|/pc-|_pc_|desktop|widescreen)", RegexOptions.IgnoreCase)) score += 50_000_000;
        if (Regex.IsMatch(combined, @"(?:-phone-|/phone-|_phone_|-mobile-|/mobile-)", RegexOptions.IgnoreCase)) score -= 40_000_000;
        // Heavily penalize thumbnail/resized URLs so they never beat full-res og:image / wallpaper images
        if (ThumbnailUrlRegex.IsMatch(url) || SmallUiFileRegex.IsMatch(url)) score -= 100_000_000;
        return score;
    }

    private static readonly Regex IgnoreNavPathRegex = new(
        @"/(login|signin|signup|register|logout|about|contact|privacy|terms|faq|help|account|settings|profile|cart|checkout|tag|tags|search|category|categories|page/\d+|feed|rss)(/|$|\?)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static List<Uri> ExtractDetailPageLinks(string html, Uri pageUri)
    {
        var results = new List<Uri>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void TryAdd(string rawHref)
        {
            string raw = WebUtility.HtmlDecode(rawHref).Trim();
            if (string.IsNullOrWhiteSpace(raw) || raw.StartsWith('#') || raw.StartsWith("javascript:", StringComparison.OrdinalIgnoreCase)) return;
            if (!Uri.TryCreate(pageUri, raw, out var resolved)) return;
            if (resolved.Scheme != Uri.UriSchemeHttp && resolved.Scheme != Uri.UriSchemeHttps) return;
            if (!string.Equals(resolved.Host, pageUri.Host, StringComparison.OrdinalIgnoreCase)) return;
            if (string.Equals(resolved.AbsoluteUri, pageUri.AbsoluteUri, StringComparison.OrdinalIgnoreCase)) return;

            string path = resolved.AbsolutePath.ToLowerInvariant();
            if (path.EndsWith(".jpg") || path.EndsWith(".jpeg") || path.EndsWith(".png") || path.EndsWith(".webp") ||
                path.EndsWith(".svg") || path.EndsWith(".css") || path.EndsWith(".js") || path.EndsWith(".zip") ||
                path.EndsWith(".pdf") || path.EndsWith(".ico"))
                return;
            if (IgnoreNavPathRegex.IsMatch(path)) return;

            if (seen.Add(resolved.AbsoluteUri)) results.Add(resolved);
        }

        // 1. Links matching known wallpaper detail URL patterns
        foreach (Match m in Regex.Matches(html, @"<a\b[^>]*\bhref\s*=\s*[""']([^""']+)[""']", RegexOptions.IgnoreCase))
        {
            string href = m.Groups[1].Value;
            if (DetailPageLinkRegex.IsMatch(href)) TryAdd(href);
        }

        // 2. Any same-host <a> wrapping an <img> thumbnail (catches custom gallery URL structures!)
        foreach (Match m in Regex.Matches(html, @"<a\b[^>]*\bhref\s*=\s*[""']([^""']+)[""'][^>]*>[\s\S]{0,600}?<img\b", RegexOptions.IgnoreCase))
        {
            TryAdd(m.Groups[1].Value);
        }

        return results;
    }

    private static async Task<ImageCandidate?> ResolveHighestResFromDetailPageAsync(Uri detailUri, CancellationToken ct)
    {
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(10));
            using var req = new HttpRequestMessage(HttpMethod.Get, detailUri);
            req.Headers.Referrer = detailUri;
            using var resp = await Http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token);
            if (!resp.IsSuccessStatusCode) return null;

            string mediaType = resp.Content.Headers.ContentType?.MediaType?.ToLowerInvariant() ?? string.Empty;
            if (mediaType.StartsWith("image/") && !mediaType.Contains("svg"))
            {
                return new ImageCandidate(detailUri.AbsoluteUri, "", 100);
            }

            string html = await resp.Content.ReadAsStringAsync(cts.Token);
            var finalUri = resp.RequestMessage?.RequestUri ?? detailUri;
            var pageCandidates = ExtractImageCandidates(html, finalUri);
            if (pageCandidates.Count == 0) return null;

            // Extract detail page ID token (e.g. "wp16732082" from /w/wp16732082) so main image beats related sidebar thumbnails
            string pageSlug = Path.GetFileNameWithoutExtension(finalUri.AbsolutePath);
            bool hasSlugToken = !string.IsNullOrEmpty(pageSlug) && pageSlug.Length >= 5 && pageSlug.Any(char.IsDigit);

            // Pick the single highest resolution main image candidate from this detail page
            return pageCandidates
                .OrderByDescending(c => hasSlugToken && c.Url.Contains(pageSlug, StringComparison.OrdinalIgnoreCase) && !ThumbnailUrlRegex.IsMatch(c.Url) ? 1 : 0)
                .ThenByDescending(c => EstimateResolutionScore(c.Url, c.AltTitle))
                .ThenByDescending(c => c.Priority)
                .First();
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch { return null; }
    }

    public async Task<ScrapeReport> ImportUrlsIntoFolderAsync(
        IReadOnlyList<string> inputUrls,
        WallpaperFolder targetFolder,
        AppSettings settings,
        HashSet<string> existingHashes,
        Action<ScrapeProgress> onProgress,
        Action<WallpaperItem> onWallpaperDownloaded,
        CancellationToken ct)
    {
        var report = new ScrapeReport();
        var sessionHashes = new HashSet<string>(existingHashes, StringComparer.OrdinalIgnoreCase);

        foreach (string rawUrl in inputUrls)
        {
            ct.ThrowIfCancellationRequested();
            if (!Uri.TryCreate(rawUrl, UriKind.Absolute, out var targetUri))
            {
                report.FailedCount++;
                report.LastErrorMessage = $"Unable to access: invalid URL ({rawUrl})";
                onProgress(new ScrapeProgress { StatusText = report.LastErrorMessage });
                continue;
            }

            report.UrlsProcessed++;
            onProgress(new ScrapeProgress { StatusText = $"Analyzing {targetUri.Host}..." });

            try
            {
                using var pageCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                pageCts.CancelAfter(TimeSpan.FromSeconds(15));

                using var req = new HttpRequestMessage(HttpMethod.Get, targetUri);
                using var resp = await Http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, pageCts.Token);
                if (!resp.IsSuccessStatusCode)
                {
                    report.FailedCount++;
                    string msg = (int)resp.StatusCode == 403
                        ? $"Unable to access {targetUri.Host} (HTTP 403 / Cloudflare protection)"
                        : $"Unable to access {targetUri.Host} (HTTP {(int)resp.StatusCode})";
                    report.LastErrorMessage = msg;
                    onProgress(new ScrapeProgress { StatusText = msg });
                    continue;
                }

                string mediaType = resp.Content.Headers.ContentType?.MediaType?.ToLowerInvariant() ?? string.Empty;

                if (mediaType.StartsWith("image/") && !mediaType.Contains("svg") && !mediaType.Contains("icon"))
                {
                    long totalLen = resp.Content.Headers.ContentLength ?? 0;
                    long liveBytes = 0;
                    report.CandidatesFound++;
                    byte[]? bytes = await ReadContentWithLimitAsync(resp.Content, delta =>
                    {
                        long cur = Interlocked.Add(ref liveBytes, delta);
                        onProgress(new ScrapeProgress
                        {
                            CompletedCandidates = 0,
                            TotalCandidates = 1,
                            SavedCount = report.DownloadedCount,
                            DownloadedBytes = cur,
                            KnownTotalBytes = Math.Max(totalLen, cur),
                            StatusText = $"Downloading from {targetUri.Host}..."
                        });
                    }, pageCts.Token);

                    if (bytes != null)
                    {
                        lock (report) report.TotalDownloadedBytes += bytes.Length;
                        await TrySaveImageAsync(
                            bytes, targetUri, targetUri, string.Empty,
                            targetFolder, settings, sessionHashes, report, _ => { }, onWallpaperDownloaded, isDirectImageUrl: true);
                    }
                    onProgress(new ScrapeProgress
                    {
                        CompletedCandidates = 1,
                        TotalCandidates = 1,
                        SavedCount = report.DownloadedCount,
                        SkippedCount = report.SkippedFiltered + report.SkippedDuplicate,
                        DownloadedBytes = bytes?.Length ?? 0,
                        KnownTotalBytes = Math.Max(totalLen, bytes?.Length ?? 0),
                        StatusText = "Done"
                    });
                    continue;
                }

                string body = await resp.Content.ReadAsStringAsync(pageCts.Token);
                Uri finalPageUri = resp.RequestMessage?.RequestUri ?? targetUri;
                var candidates = ExtractImageCandidates(body, finalPageUri);
                var allHtmlBuilder = new System.Text.StringBuilder(body);
                var extraDetailLinks = new List<Uri>();

                void MergeCandidateUrl(string url, string alt, int priority)
                {
                    if (candidates.All(c => !string.Equals(c.Url, url, StringComparison.OrdinalIgnoreCase)))
                    {
                        candidates.Add(new ImageCandidate(url, alt, priority));
                    }
                }

                bool isHtmlLike = mediaType.Contains("html") || string.IsNullOrEmpty(mediaType);
                bool hasStaticPagination = isHtmlLike && ExtractStaticNextPageUrl(body, finalPageUri) != null;
                bool usedEdgeExpansion = false;

                // If the page exposes clean static pagination links (e.g. Blogger blog-pager-older-link / updated-max / rel=next),
                // follow ALL pages directly via fast HTTP first — much faster and 100% reliable!
                if (isHtmlLike && hasStaticPagination)
                {
                    var visitedStaticPages = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { finalPageUri.AbsoluteUri };
                    string curHtml = body;
                    Uri curUri = finalPageUri;
                    for (int p = 2; p <= 50; p++)
                    {
                        ct.ThrowIfCancellationRequested();
                        Uri? nextUri = ExtractStaticNextPageUrl(curHtml, curUri);
                        if (nextUri == null || !visitedStaticPages.Add(nextUri.AbsoluteUri)) break;

                        onProgress(new ScrapeProgress { StatusText = $"Loading page {p}..." });
                        try
                        {
                            using var pCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                            pCts.CancelAfter(TimeSpan.FromSeconds(15));
                            using var pReq = new HttpRequestMessage(HttpMethod.Get, nextUri);
                            pReq.Headers.Referrer = curUri;
                            using var pResp = await Http.SendAsync(pReq, HttpCompletionOption.ResponseHeadersRead, pCts.Token);
                            if (!pResp.IsSuccessStatusCode) break;

                            curHtml = await pResp.Content.ReadAsStringAsync(pCts.Token);
                            curUri = pResp.RequestMessage?.RequestUri ?? nextUri;
                            allHtmlBuilder.AppendLine(curHtml);
                            foreach (var pc in ExtractImageCandidates(curHtml, curUri))
                                MergeCandidateUrl(pc.Url, pc.AltTitle, pc.Priority);
                            usedEdgeExpansion = true;
                        }
                        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                        catch { break; }
                    }
                }

                // Otherwise use headless Edge CDP to render JS/SPA pages and click "Read More" / "Load More" buttons!
                if (isHtmlLike && !usedEdgeExpansion && settings.EnableDynamicBrowserScrape &&
                    (HasReadMoreOrDynamicHint(body) || candidates.Count < 25))
                {
                    var expanded = await EdgeCdpExpander.ExpandAndCaptureAsync(
                        finalPageUri.AbsoluteUri,
                        status => onProgress(new ScrapeProgress { StatusText = status }),
                        ct);

                    if (expanded != null)
                    {
                        if (!string.IsNullOrWhiteSpace(expanded.Html))
                        {
                            allHtmlBuilder.AppendLine(expanded.Html);
                            var domCandidates = ExtractImageCandidates(expanded.Html, finalPageUri);
                            foreach (var dc in domCandidates) MergeCandidateUrl(dc.Url, dc.AltTitle, dc.Priority);
                        }
                        foreach (string imgUrl in expanded.DiscoveredImageUrls)
                        {
                            if (!NonWallpaperUrlRegex.IsMatch(imgUrl))
                            {
                                MergeCandidateUrl(imgUrl, string.Empty, 82);
                            }
                        }
                        foreach (string detUrl in expanded.DiscoveredDetailLinks)
                        {
                            if (Uri.TryCreate(detUrl, UriKind.Absolute, out var du) &&
                                !IgnoreNavPathRegex.IsMatch(du.AbsolutePath))
                            {
                                extraDetailLinks.Add(du);
                            }
                        }
                    }
                }

                // Resolve highest-resolution images from any linked wallpaper detail/resolution-picker pages
                if (isHtmlLike)
                {
                    var detailLinks = ExtractDetailPageLinks(allHtmlBuilder.ToString(), finalPageUri);
                    foreach (var exUri in extraDetailLinks)
                    {
                        if (detailLinks.All(d => !string.Equals(d.AbsoluteUri, exUri.AbsoluteUri, StringComparison.OrdinalIgnoreCase)))
                            detailLinks.Add(exUri);
                    }

                    if (detailLinks.Count > 0)
                    {
                        var resolvedFromDetails = new List<ImageCandidate>();
                        int dDone = 0;
                        onProgress(new ScrapeProgress { StatusText = $"Scanning {detailLinks.Count} wallpaper page(s) for highest resolution..." });
                        using var dSem = new SemaphoreSlim(6);
                        var dTasks = detailLinks.Select(async dUri =>
                        {
                            await dSem.WaitAsync(ct);
                            try
                            {
                                var best = await ResolveHighestResFromDetailPageAsync(dUri, ct);
                                if (best != null)
                                {
                                    lock (resolvedFromDetails)
                                    {
                                        if (resolvedFromDetails.All(c => !string.Equals(c.Url, best.Url, StringComparison.OrdinalIgnoreCase)))
                                            resolvedFromDetails.Add(best);
                                    }
                                }
                            }
                            finally
                            {
                                int done = Interlocked.Increment(ref dDone);
                                if (done % 5 == 0 || done == detailLinks.Count)
                                {
                                    onProgress(new ScrapeProgress
                                    {
                                        CompletedCandidates = done,
                                        TotalCandidates = detailLinks.Count,
                                        StatusText = $"Resolving highest resolution ({done}/{detailLinks.Count})..."
                                    });
                                }
                                dSem.Release();
                            }
                        });
                        await Task.WhenAll(dTasks);

                        // If detail pages yielded high-res wallpapers, prefer those cleanly over index thumbnails!
                        if (resolvedFromDetails.Count > 0)
                        {
                            candidates = resolvedFromDetails;
                        }
                    }
                }

                // Order candidates so highest resolution versions are always downloaded first
                candidates = candidates
                    .OrderByDescending(c => EstimateResolutionScore(c.Url, c.AltTitle))
                    .ThenByDescending(c => c.Priority)
                    .ToList();

                if (candidates.Count == 0)
                {
                    byte[] rawBytes = System.Text.Encoding.Latin1.GetBytes(body);
                    if (!string.IsNullOrEmpty(WindowsWallpaperService.DetectImageExtension(rawBytes)))
                    {
                        report.CandidatesFound++;
                        await TrySaveImageAsync(
                            rawBytes, targetUri, finalPageUri, string.Empty,
                            targetFolder, settings, sessionHashes, report, _ => { }, onWallpaperDownloaded, isDirectImageUrl: true);
                    }
                    onProgress(new ScrapeProgress { StatusText = $"No wallpapers found on {finalPageUri.Host}" });
                    continue;
                }

                int totalCandidates = candidates.Count;
                report.CandidatesFound += totalCandidates;

                int completed = 0;
                long downloadedBytes = 0;
                long knownTotalBytes = 0;
                long lastReportTick = 0;

                void EmitProgress(string statusText, bool force = false)
                {
                    long now = Environment.TickCount64;
                    if (!force && now - Interlocked.Read(ref lastReportTick) < 120) return;
                    Interlocked.Exchange(ref lastReportTick, now);

                    long dl = Interlocked.Read(ref downloadedBytes);
                    long tot = Math.Max(Interlocked.Read(ref knownTotalBytes), dl);
                    int saved, skipped;
                    lock (report)
                    {
                        saved = report.DownloadedCount;
                        skipped = report.SkippedFiltered + report.SkippedDuplicate;
                    }
                    onProgress(new ScrapeProgress
                    {
                        CompletedCandidates = Volatile.Read(ref completed),
                        TotalCandidates = totalCandidates,
                        SavedCount = saved,
                        SkippedCount = skipped,
                        DownloadedBytes = dl,
                        KnownTotalBytes = tot,
                        StatusText = statusText
                    });
                }

                EmitProgress($"Scanning {targetFolder.Name}...", force: true);

                using var semaphore = new SemaphoreSlim(4);
                var tasks = candidates.Select(async cand =>
                {
                    await semaphore.WaitAsync(ct);
                    try
                    {
                        ct.ThrowIfCancellationRequested();
                        await DownloadCandidateAsync(
                            cand, finalPageUri, targetFolder, settings, sessionHashes, report,
                            addTotal => Interlocked.Add(ref knownTotalBytes, addTotal),
                            addBytes =>
                            {
                                Interlocked.Add(ref downloadedBytes, addBytes);
                                EmitProgress($"Downloading to {targetFolder.Name}...");
                            },
                            onWallpaperDownloaded,
                            ct);
                    }
                    finally
                    {
                        Interlocked.Increment(ref completed);
                        EmitProgress($"Downloading to {targetFolder.Name}...", force: true);
                        semaphore.Release();
                    }
                });
                await Task.WhenAll(tasks);

                lock (report) report.TotalDownloadedBytes += Interlocked.Read(ref downloadedBytes);
                EmitProgress("Completed", force: true);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                report.FailedCount++;
                report.LastErrorMessage = $"Unable to access {targetUri.Host}: {ex.Message}";
                onProgress(new ScrapeProgress { StatusText = report.LastErrorMessage });
            }
        }
        return report;
    }

    private async Task DownloadCandidateAsync(
        ImageCandidate candidate,
        Uri pageUri,
        WallpaperFolder targetFolder,
        AppSettings settings,
        HashSet<string> sessionHashes,
        ScrapeReport report,
        Action<long> onKnownTotalDelta,
        Action<long> onBytesDelta,
        Action<WallpaperItem> onWallpaperDownloaded,
        CancellationToken ct)
    {
        if (!Uri.TryCreate(candidate.Url, UriKind.Absolute, out var imgUri)) return;
        for (int attempt = 0; attempt < 2; attempt++)
        {
            try
            {
                using var reqCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                reqCts.CancelAfter(TimeSpan.FromSeconds(15));

                using var req = new HttpRequestMessage(HttpMethod.Get, imgUri);
                req.Headers.Referrer = pageUri;
                using var resp = await Http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, reqCts.Token);
                if (resp.StatusCode == HttpStatusCode.TooManyRequests || resp.StatusCode == HttpStatusCode.ServiceUnavailable)
                {
                    if (attempt == 0)
                    {
                        await Task.Delay(800, ct);
                        continue;
                    }
                    lock (report) report.FailedCount++;
                    return;
                }
                if (!resp.IsSuccessStatusCode)
                {
                    lock (report) report.FailedCount++;
                    return;
                }

                string? ctHeader = resp.Content.Headers.ContentType?.MediaType?.ToLowerInvariant();
                if (!string.IsNullOrEmpty(ctHeader) &&
                    (ctHeader.Contains("svg") || ctHeader.Contains("html") || ctHeader.Contains("json") || ctHeader.Contains("javascript")))
                {
                    lock (report) report.SkippedFiltered++;
                    return;
                }

                if (resp.Content.Headers.ContentLength is long cl && cl > 0 && cl <= MaxImageBytes)
                {
                    onKnownTotalDelta(cl);
                }

                byte[]? bytes = await ReadContentWithLimitAsync(resp.Content, onBytesDelta, reqCts.Token);
                if (bytes == null)
                {
                    lock (report) report.SkippedFiltered++;
                    return;
                }

                await TrySaveImageAsync(
                    bytes, imgUri, pageUri, candidate.AltTitle,
                    targetFolder, settings, sessionHashes, report, _ => { }, onWallpaperDownloaded, isDirectImageUrl: false);
                return;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch
            {
                if (attempt == 0)
                {
                    try { await Task.Delay(500, ct); } catch { }
                    continue;
                }
                lock (report) report.FailedCount++;
            }
        }
    }

    private Task TrySaveImageAsync(
        byte[] bytes,
        Uri imgUri,
        Uri pageUri,
        string altTitle,
        WallpaperFolder targetFolder,
        AppSettings settings,
        HashSet<string> sessionHashes,
        ScrapeReport report,
        Action<string> log,
        Action<WallpaperItem> onWallpaperDownloaded,
        bool isDirectImageUrl)
    {
        if (bytes.Length < MinImageBytes && !isDirectImageUrl)
        {
            lock (report) report.SkippedFiltered++;
            return Task.CompletedTask;
        }

        var (width, height, detectedExt) = WindowsWallpaperService.InspectImageBytes(bytes);
        if (string.IsNullOrEmpty(detectedExt) || detectedExt == ".gif" || width <= 0 || height <= 0)
        {
            lock (report) report.SkippedFiltered++;
            return Task.CompletedTask;
        }

        if (!isDirectImageUrl && !IsLikelyWallpaper(width, height, bytes.Length, imgUri, altTitle, settings))
        {
            lock (report) report.SkippedFiltered++;
            return Task.CompletedTask;
        }

        if (isDirectImageUrl && (width < settings.MinScrapeWidth || height < settings.MinScrapeHeight))
        {
            lock (report) report.SkippedFiltered++;
            return Task.CompletedTask;
        }

        string hash = StorageService.ComputeSha256(bytes);
        lock (sessionHashes)
        {
            if (!sessionHashes.Add(hash))
            {
                lock (report) report.SkippedDuplicate++;
                return Task.CompletedTask;
            }
        }

        // Ensure every downloaded wallpaper is saved strictly as .jpg or .png (convert .webp / .bmp to lossless .png)
        string finalExt = detectedExt;
        byte[] finalBytes = bytes;
        if (detectedExt is not ".jpg" and not ".png")
        {
            try
            {
                finalBytes = WindowsWallpaperService.ConvertBytesToPng(bytes);
                finalExt = ".png";
            }
            catch
            {
                // Fallback if WIC cannot re-encode unusual codec
                lock (report) report.SkippedFiltered++;
                return Task.CompletedTask;
            }
        }

        string rawBase = DeriveBaseName(imgUri, altTitle);
        string destPath;
        lock (_storage)
        {
            destPath = _storage.AllocateUniqueFilePath(targetFolder, rawBase, finalExt);
            File.WriteAllBytes(destPath, finalBytes);
        }

        string fileName = Path.GetFileName(destPath);
        var item = new WallpaperItem
        {
            Id = Guid.NewGuid().ToString("N"),
            FileName = fileName,
            FullPath = destPath,
            RelativePath = Path.Combine(targetFolder.RelativePath, fileName),
            FolderId = targetFolder.Id,
            Title = !string.IsNullOrWhiteSpace(altTitle) ? StorageService.SanitizeFileName(altTitle) : Path.GetFileNameWithoutExtension(destPath),
            SourceUrl = imgUri.AbsoluteUri,
            PageUrl = pageUri.AbsoluteUri,
            Width = width,
            Height = height,
            FileSizeBytes = finalBytes.Length,
            ContentHash = hash,
            DownloadedAt = DateTime.Now
        };

        lock (report)
        {
            report.DownloadedCount++;
            report.NewItems.Add(item);
        }

        log($"Saved {item.FileName} ({width}×{height})");
        onWallpaperDownloaded(item);
        return Task.CompletedTask;
    }

    private static bool IsLikelyWallpaper(int width, int height, long byteCount, Uri imgUri, string altTitle, AppSettings settings)
    {
        // Enforce user minimum resolution threshold
        if (width < settings.MinScrapeWidth || height < settings.MinScrapeHeight) return false;
        if (settings.ScrapeLandscapeOnly && width <= height) return false;

        // Reject extreme skinny web banners/strips (e.g. 1200x120 ads) and ultra-tall article screenshots
        double aspect = (double)width / height;
        if (aspect > 3.6 || aspect < 0.45) return false;

        // Reject suspiciously tiny compressed placeholders (flat color boxes, empty frames)
        if (width >= 1000 && byteCount < 28 * 1024) return false;

        // Reject obvious UI/icon/avatar URLs or alt text unless resolution is unmistakably high-res wallpaper (e.g. >= 1920x1080)
        bool isFullHdPlus = (width >= 1920 && height >= 1080) || (width >= 1080 && height >= 1920);
        string signalText = $"{imgUri.AbsolutePath} {altTitle}";
        if (!isFullHdPlus)
        {
            if (NonWallpaperUrlRegex.IsMatch(signalText)) return false;
            if (ThumbnailUrlRegex.IsMatch(imgUri.AbsolutePath) && width < 1280) return false;
        }

        // For non-explicitly-HD images, require a reasonable wallpaper area
        if (settings.MinScrapeWidth >= 800 && (long)width * height < 400_000) return false;

        return true;
    }

    private static string DeriveBaseName(Uri imgUri, string altTitle)
    {
        if (!string.IsNullOrWhiteSpace(altTitle))
        {
            string cleanAlt = StorageService.SanitizeFileName(altTitle);
            if (cleanAlt.Length >= 3) return cleanAlt;
        }
        string seg = Path.GetFileNameWithoutExtension(imgUri.AbsolutePath);
        if (!string.IsNullOrWhiteSpace(seg) && seg.Length >= 3 && seg != "image")
        {
            return StorageService.SanitizeFileName(Uri.UnescapeDataString(seg));
        }
        return $"sp_{DateTime.Now:yyyyMMdd_HHmmss}";
    }

    private static async Task<byte[]?> ReadContentWithLimitAsync(HttpContent content, Action<long>? onBytesDelta, CancellationToken ct)
    {
        if (content.Headers.ContentLength is > MaxImageBytes) return null;
        await using var stream = await content.ReadAsStreamAsync(ct);
        using var ms = new MemoryStream();
        byte[] buffer = new byte[81920];
        long total = 0;
        int read;
        while ((read = await stream.ReadAsync(buffer, ct)) > 0)
        {
            total += read;
            if (total > MaxImageBytes) return null;
            ms.Write(buffer, 0, read);
            onBytesDelta?.Invoke(read);
        }
        return ms.ToArray();
    }

    private sealed record ImageCandidate(string Url, string AltTitle, int Priority);

    private static List<ImageCandidate> ExtractImageCandidates(string html, Uri pageUri)
    {
        var candidates = new List<ImageCandidate>();
        var seenUrls = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void AddCandidate(string? raw, string alt, int priority)
        {
            if (string.IsNullOrWhiteSpace(raw)) return;
            raw = WebUtility.HtmlDecode(raw).Trim().Trim('"', '\'');
            if (raw.StartsWith("data:", StringComparison.OrdinalIgnoreCase) ||
                raw.StartsWith("blob:", StringComparison.OrdinalIgnoreCase) ||
                raw.StartsWith("javascript:", StringComparison.OrdinalIgnoreCase)) return;

            raw = raw.Replace(@"\/", "/").Replace(@"\u002F", "/", StringComparison.OrdinalIgnoreCase)
                     .Replace(@"\u0026", "&", StringComparison.OrdinalIgnoreCase);

            if (!Uri.TryCreate(pageUri, raw, out var resolved)) return;
            if (resolved.Scheme != Uri.UriSchemeHttp && resolved.Scheme != Uri.UriSchemeHttps) return;

            string lowerPath = resolved.AbsolutePath.ToLowerInvariant();
            if (lowerPath.EndsWith(".svg") || lowerPath.EndsWith(".ico") ||
                lowerPath.Contains("favicon") || lowerPath.Contains("1x1")) return;

            if (NonWallpaperUrlRegex.IsMatch(lowerPath) || SmallUiFileRegex.IsMatch(lowerPath)) priority -= 80;
            if (ThumbnailUrlRegex.IsMatch(lowerPath)) priority -= 80;
            if (!ThumbnailUrlRegex.IsMatch(lowerPath) && !SmallUiFileRegex.IsMatch(lowerPath) &&
                (WallpaperBoostRegex.IsMatch(lowerPath) || WallpaperBoostRegex.IsMatch(alt))) priority += 35;

            if (resolved.AbsolutePath.Contains("_next/image", StringComparison.OrdinalIgnoreCase))
            {
                var query = HttpUtility.ParseQueryString(resolved.Query);
                string? inner = query["url"];
                if (!string.IsNullOrWhiteSpace(inner)) AddCandidate(inner, alt, priority + 25);
            }

            int existingIdx = candidates.FindIndex(c => string.Equals(c.Url, resolved.AbsoluteUri, StringComparison.OrdinalIgnoreCase));
            if (existingIdx < 0)
            {
                seenUrls.Add(resolved.AbsoluteUri);
                candidates.Add(new ImageCandidate(resolved.AbsoluteUri, alt, priority));
            }
            else if (priority > candidates[existingIdx].Priority || (string.IsNullOrEmpty(candidates[existingIdx].AltTitle) && !string.IsNullOrEmpty(alt)))
            {
                var prev = candidates[existingIdx];
                candidates[existingIdx] = new ImageCandidate(
                    prev.Url,
                    !string.IsNullOrEmpty(alt) ? alt : prev.AltTitle,
                    Math.Max(prev.Priority, priority));
            }
        }

        var baseMatch = Regex.Match(html, @"<base\b[^>]*\bhref\s*=\s*[""']([^""']+)[""']", RegexOptions.IgnoreCase);
        if (baseMatch.Success && Uri.TryCreate(pageUri, baseMatch.Groups[1].Value, out var customBase))
            pageUri = customBase;

        foreach (Match m in Regex.Matches(html,
            @"<meta\b[^>]*(?:property|name)\s*=\s*[""'](?:og:image(?::secure_url)?|twitter:image(?::src)?)[""'][^>]*\bcontent\s*=\s*[""']([^""']+)[""']",
            RegexOptions.IgnoreCase))
            AddCandidate(m.Groups[1].Value, "", 90);

        foreach (Match m in Regex.Matches(html,
            @"<a\b[^>]*\bhref\s*=\s*[""']([^""']+\.(?:jpe?g|png|webp|bmp)(?:\?[^""']*)?)[""']",
            RegexOptions.IgnoreCase))
            AddCandidate(m.Groups[1].Value, "", 100);

        foreach (Match imgTag in Regex.Matches(html, @"<(?:img|source)\b[^>]*>", RegexOptions.IgnoreCase))
        {
            string tag = imgTag.Value;
            string alt = ExtractAttr(tag, "alt") ?? ExtractAttr(tag, "title") ?? string.Empty;

            foreach (string srcsetAttr in new[] { "data-srcset", "srcset" })
            {
                string? srcset = ExtractAttr(tag, srcsetAttr);
                if (!string.IsNullOrWhiteSpace(srcset))
                {
                    string? best = PickHighestResolutionFromSrcset(srcset);
                    if (best != null) AddCandidate(best, alt, 85);
                }
            }

            foreach (string hiAttr in new[] { "data-original", "data-hi-res-src", "data-full-src", "data-full", "data-large_image", "data-large", "data-zoom-image", "data-image", "data-lazy-src", "data-lazy", "data-src", "data-url", "data-bg", "data-background", "src" })
            {
                string? val = ExtractAttr(tag, hiAttr);
                if (!string.IsNullOrWhiteSpace(val))
                    AddCandidate(val, alt, hiAttr == "src" ? 70 : 80);
            }
        }

        foreach (Match m in Regex.Matches(html, @"url\(\s*[""']?([^""')]+)[""']?\s*\)", RegexOptions.IgnoreCase))
        {
            string u = m.Groups[1].Value;
            if (Regex.IsMatch(u, @"\.(?:jpe?g|png|webp|bmp)(?:\?|$)", RegexOptions.IgnoreCase))
                AddCandidate(u, "", 60);
        }

        foreach (Match m in Regex.Matches(html,
            @"(?:https?:|\\?/)\\?/[^""'\s<>()\\]+\.(?:jpe?g|png|webp|bmp)(?:\?[^""'\s<>()\\]*)?",
            RegexOptions.IgnoreCase))
        {
            string val = m.Value;
            if (val.StartsWith("http", StringComparison.OrdinalIgnoreCase) || val.StartsWith("/"))
                AddCandidate(val, "", 50);
        }

        return candidates.OrderByDescending(c => c.Priority).ToList();
    }

    private static string? ExtractAttr(string tag, string attrName)
    {
        var m = Regex.Match(tag, $@"\b{Regex.Escape(attrName)}\s*=\s*(?:""([^""]*)""|'([^']*)'|([^\s>]+))", RegexOptions.IgnoreCase);
        if (!m.Success) return null;
        return m.Groups[1].Success ? m.Groups[1].Value
             : m.Groups[2].Success ? m.Groups[2].Value
             : m.Groups[3].Value;
    }

    private static string? PickHighestResolutionFromSrcset(string srcset)
    {
        string? bestUrl = null;
        double bestScore = -1;
        foreach (string part in srcset.Split(',', StringSplitOptions.RemoveEmptyEntries))
        {
            string trimmed = part.Trim();
            if (string.IsNullOrEmpty(trimmed)) continue;
            string[] tokens = trimmed.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            string url = tokens[0];
            double score = 1;
            if (tokens.Length > 1)
            {
                string desc = tokens[1].ToLowerInvariant();
                if (desc.EndsWith("w") && double.TryParse(desc[..^1], out double w)) score = w;
                else if (desc.EndsWith("x") && double.TryParse(desc[..^1], out double x)) score = x * 1000;
            }
            if (score > bestScore) { bestScore = score; bestUrl = url; }
        }
        return bestUrl;
    }

    private static readonly Regex ReadMoreHintRegex = new(
        @"(read\s*more|load\s*more|show\s*more|view\s*more|see\s*more|load[-_]?more|read[-_]?more|infinite[-_]?scroll|查看更多|載入更多|加载更多|顯示更多|显示更多|展開更多|下一頁|下一页|rel=[""']next[""']|__NEXT_DATA__|id=[""'](?:app|root|__next)[""'])",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static bool HasReadMoreOrDynamicHint(string html) =>
        !string.IsNullOrEmpty(html) && ReadMoreHintRegex.IsMatch(html);

    private static Uri? ExtractStaticNextPageUrl(string html, Uri pageUri)
    {
        // 1. Blogger / uhdpaper older-posts pagination link (class='blog-pager-older-link')
        var bloggerNext = Regex.Match(html,
            @"<a\b[^>]*\bclass\s*=\s*[""'][^""']*blog-pager-older-link[^""']*[""'][^>]*\bhref\s*=\s*[""']([^""']+)[""']",
            RegexOptions.IgnoreCase);
        if (!bloggerNext.Success)
        {
            bloggerNext = Regex.Match(html,
                @"<a\b[^>]*\bhref\s*=\s*[""']([^""']+)[""'][^>]*\bclass\s*=\s*[""'][^""']*blog-pager-older-link[^""']*[""']",
                RegexOptions.IgnoreCase);
        }
        if (bloggerNext.Success && TryResolveSameHostPage(pageUri, bloggerNext.Groups[1].Value, out var bNext))
            return bNext;

        // 2. <link rel="next" href="..."> or <a rel="next" href="...">
        var relNext = Regex.Match(html,
            @"<(?:link|a)\b[^>]*\brel\s*=\s*[""']next[""'][^>]*\bhref\s*=\s*[""']([^""']+)[""']",
            RegexOptions.IgnoreCase);
        if (!relNext.Success)
        {
            relNext = Regex.Match(html,
                @"<(?:link|a)\b[^>]*\bhref\s*=\s*[""']([^""']+)[""'][^>]*\brel\s*=\s*[""']next[""']",
                RegexOptions.IgnoreCase);
        }
        if (relNext.Success && TryResolveSameHostPage(pageUri, relNext.Groups[1].Value, out var next1))
            return next1;

        // 3. <a href="...">Read More / Load More / Next / 查看更多</a> (stripping trailing » › → ↯ entities)
        foreach (Match m in Regex.Matches(html,
            @"<a\b[^>]*\bhref\s*=\s*[""']([^""']+)[""'][^>]*>([\s\S]{0,140}?)</a>",
            RegexOptions.IgnoreCase))
        {
            string rawInner = Regex.Replace(m.Groups[2].Value, "<[^>]+>", " ");
            string innerText = WebUtility.HtmlDecode(rawInner).Trim();
            string cleanedText = Regex.Replace(innerText, @"^[‹«←\s]+|[›»→↓↯Ↄ▼▽▾\u21AF\u2193\u25BC\u25BE\s]+$", "").Trim();
            if (Regex.IsMatch(cleanedText,
                @"^(read\s*more|load\s*more|show\s*more|view\s*more|see\s*more|older\s*posts?|more\s+wallpapers?|next\s*page|next|查看更多|載入更多|加载更多|顯示更多|显示更多|下一頁|下一页)$",
                RegexOptions.IgnoreCase))
            {
                if (TryResolveSameHostPage(pageUri, m.Groups[1].Value, out var next2))
                    return next2;
            }
        }
        return null;
    }

    private static bool TryResolveSameHostPage(Uri baseUri, string rawHref, out Uri? resolved)
    {
        resolved = null;
        string raw = WebUtility.HtmlDecode(rawHref).Trim();
        if (string.IsNullOrWhiteSpace(raw) || raw.StartsWith('#') || raw.StartsWith("javascript:", StringComparison.OrdinalIgnoreCase))
            return false;
        if (!Uri.TryCreate(baseUri, raw, out var uri)) return false;
        if (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) return false;
        if (!string.Equals(uri.Host, baseUri.Host, StringComparison.OrdinalIgnoreCase)) return false;
        if (string.Equals(uri.AbsoluteUri, baseUri.AbsoluteUri, StringComparison.OrdinalIgnoreCase)) return false;
        resolved = uri;
        return true;
    }
}
