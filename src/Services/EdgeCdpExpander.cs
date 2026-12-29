using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;

namespace WallpaperApp.Services;

public sealed class ExpandedPageSnapshot
{
    public string PageUrl { get; set; } = string.Empty;
    public string Html { get; set; } = string.Empty;
    public List<string> DiscoveredImageUrls { get; } = new();
    public List<string> DiscoveredDetailLinks { get; } = new();
    public int ClicksPerformed { get; set; }
    public int PagesVisited { get; set; }
}

/// <summary>
/// Drives installed Microsoft Edge in headless mode via Chrome DevTools Protocol (CDP)
/// using built-in .NET ClientWebSocket (zero external packages).
/// Automatically scrolls to trigger lazy loading and clicks "Read More" / "Load More" /
/// "Show More" / "View More" / "Next" controls to capture every wallpaper on a page.
/// </summary>
public static class EdgeCdpExpander
{
    private const int MaxExpansionRounds = 25;
    private static readonly HttpClient LocalHttp = new() { Timeout = TimeSpan.FromSeconds(5) };

    public static string? FindEdgeExecutable()
    {
        string[] candidates =
        {
            @"C:\Program Files (x86)\Microsoft\Edge\Application\msedge.exe",
            @"C:\Program Files\Microsoft\Edge\Application\msedge.exe"
        };
        return candidates.FirstOrDefault(File.Exists);
    }

    public static async Task<ExpandedPageSnapshot?> ExpandAndCaptureAsync(
        string startUrl,
        Action<string> reportStatus,
        CancellationToken ct)
    {
        string? edgePath = FindEdgeExecutable();
        if (edgePath == null) return null;

        int port = GetFreeTcpPort();
        string tempProfile = Path.Combine(Path.GetTempPath(), "sp_edge_cdp_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempProfile);

        Process? proc = null;
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = edgePath,
                Arguments = $"--headless=new --disable-gpu --no-first-run --no-default-browser-check --mute-audio --window-size=1920,1080 --remote-debugging-port={port} --user-data-dir=\"{tempProfile}\" about:blank",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };

            proc = Process.Start(psi);
            if (proc == null) return null;

            string? wsUrl = await WaitForPageWebSocketUrlAsync(port, ct);
            if (string.IsNullOrEmpty(wsUrl)) return null;

            using var ws = new ClientWebSocket();
            await ws.ConnectAsync(new Uri(wsUrl), ct);

            int cmdId = 0;

            async Task<JsonElement?> SendCdpAsync(string method, object? parameters = null, int timeoutMs = 15000)
            {
                int id = Interlocked.Increment(ref cmdId);
                string payload = JsonSerializer.Serialize(new { id, method, @params = parameters ?? new { } });
                byte[] sendBytes = Encoding.UTF8.GetBytes(payload);
                using var stepCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                stepCts.CancelAfter(timeoutMs);

                await ws.SendAsync(sendBytes, WebSocketMessageType.Text, true, stepCts.Token);

                var buffer = new byte[65536];
                while (true)
                {
                    using var ms = new MemoryStream();
                    WebSocketReceiveResult result;
                    do
                    {
                        result = await ws.ReceiveAsync(buffer, stepCts.Token);
                        if (result.MessageType == WebSocketMessageType.Close) return null;
                        ms.Write(buffer, 0, result.Count);
                    } while (!result.EndOfMessage);

                    string msg = Encoding.UTF8.GetString(ms.ToArray());
                    using var doc = JsonDocument.Parse(msg);
                    var root = doc.RootElement;
                    if (root.TryGetProperty("id", out var idProp) && idProp.GetInt32() == id)
                    {
                        if (root.TryGetProperty("result", out var resProp))
                        {
                            return resProp.Clone();
                        }
                        return null;
                    }
                }
            }

            async Task<string?> EvalStringAsync(string jsExpression, int timeoutMs = 12000)
            {
                var res = await SendCdpAsync("Runtime.evaluate", new
                {
                    expression = jsExpression,
                    returnByValue = true,
                    awaitPromise = true
                }, timeoutMs);

                if (res.HasValue &&
                    res.Value.TryGetProperty("result", out var inner) &&
                    inner.TryGetProperty("value", out var valProp))
                {
                    return valProp.ValueKind == JsonValueKind.String ? valProp.GetString() : valProp.GetRawText();
                }
                return null;
            }

            await SendCdpAsync("Page.enable");
            await SendCdpAsync("Runtime.enable");

            reportStatus("Loading page in browser engine...");
            await SendCdpAsync("Page.navigate", new { url = startUrl }, 20000);
            await WaitForDocumentReadyAsync(EvalStringAsync, ct);
            await Task.Delay(1400, ct);

            var snapshot = new ExpandedPageSnapshot { PageUrl = startUrl, PagesVisited = 1 };
            var seenImages = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var seenDetails = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var visitedPages = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { startUrl };
            var htmlChunks = new StringBuilder();

            async Task HarvestCurrentDomAsync()
            {
                string? harvestJson = await EvalStringAsync(HarvestDomJs, 12000);
                if (!string.IsNullOrWhiteSpace(harvestJson))
                {
                    try
                    {
                        using var doc = JsonDocument.Parse(harvestJson);
                        var root = doc.RootElement;
                        if (root.TryGetProperty("url", out var uProp) && uProp.ValueKind == JsonValueKind.String)
                        {
                            string? curUrl = uProp.GetString();
                            if (!string.IsNullOrWhiteSpace(curUrl))
                            {
                                snapshot.PageUrl = curUrl;
                                visitedPages.Add(curUrl);
                            }
                        }
                        if (root.TryGetProperty("images", out var imgsProp) && imgsProp.ValueKind == JsonValueKind.Array)
                        {
                            foreach (var el in imgsProp.EnumerateArray())
                            {
                                string? u = el.GetString();
                                if (!string.IsNullOrWhiteSpace(u) && seenImages.Add(u))
                                    snapshot.DiscoveredImageUrls.Add(u);
                            }
                        }
                        if (root.TryGetProperty("details", out var detProp) && detProp.ValueKind == JsonValueKind.Array)
                        {
                            foreach (var el in detProp.EnumerateArray())
                            {
                                string? u = el.GetString();
                                if (!string.IsNullOrWhiteSpace(u) && seenDetails.Add(u))
                                    snapshot.DiscoveredDetailLinks.Add(u);
                            }
                        }
                    }
                    catch { }
                }

                string? outerHtml = await EvalStringAsync("document.documentElement ? document.documentElement.outerHTML : ''", 12000);
                if (!string.IsNullOrWhiteSpace(outerHtml))
                {
                    htmlChunks.AppendLine(outerHtml);
                }
            }

            await HarvestCurrentDomAsync();

            int stagnantRounds = 0;
            for (int round = 1; round <= MaxExpansionRounds; round++)
            {
                ct.ThrowIfCancellationRequested();
                int beforeImgCount = seenImages.Count + seenDetails.Count;

                // Scroll progressively to trigger lazy-load & infinite scroll
                await EvalStringAsync(ScrollStepJs, 6000);
                await Task.Delay(700, ct);

                // Attempt to click "Read More" / "Load More" / "Show More" / "Next"
                string? clickResultJson = await EvalStringAsync(ClickReadMoreJs, 8000);
                string action = "none";
                string clickedLabel = "";
                string? nextHref = null;

                if (!string.IsNullOrWhiteSpace(clickResultJson))
                {
                    try
                    {
                        using var doc = JsonDocument.Parse(clickResultJson);
                        var r = doc.RootElement;
                        if (r.TryGetProperty("action", out var a)) action = a.GetString() ?? "none";
                        if (r.TryGetProperty("label", out var l)) clickedLabel = l.GetString() ?? "";
                        if (r.TryGetProperty("href", out var h) && h.ValueKind == JsonValueKind.String) nextHref = h.GetString();
                    }
                    catch { }
                }

                if (action == "navigate" && !string.IsNullOrWhiteSpace(nextHref))
                {
                    if (!visitedPages.Add(nextHref))
                    {
                        break; // Already visited next page -> stop loop
                    }
                    snapshot.ClicksPerformed++;
                    snapshot.PagesVisited++;
                    reportStatus($"Opening \"{clickedLabel}\" (page {snapshot.PagesVisited} · {seenImages.Count} found)...");
                    await SendCdpAsync("Page.navigate", new { url = nextHref }, 18000);
                    await WaitForDocumentReadyAsync(EvalStringAsync, ct);
                    await Task.Delay(1300, ct);
                    await HarvestCurrentDomAsync();
                    stagnantRounds = 0;
                    continue;
                }

                if (action == "clicked")
                {
                    snapshot.ClicksPerformed++;
                    reportStatus($"Expanding \"{clickedLabel}\" (pass {round} · {seenImages.Count} found)...");
                    await Task.Delay(1500, ct);
                    // Wait slightly longer if page is still settling
                    await WaitForDocumentReadyAsync(EvalStringAsync, ct);
                    await HarvestCurrentDomAsync();
                }
                else
                {
                    // No Read More button found — harvest once after scrolling in case infinite scroll loaded more
                    await Task.Delay(600, ct);
                    await HarvestCurrentDomAsync();
                }

                int afterImgCount = seenImages.Count + seenDetails.Count;
                if (afterImgCount > beforeImgCount)
                {
                    stagnantRounds = 0;
                    reportStatus($"Discovered {seenImages.Count} image(s) so far (pass {round})...");
                }
                else
                {
                    stagnantRounds++;
                    // If no Read More button existed and scroll yielded nothing new, exit right away!
                    if (action == "none" || stagnantRounds >= 2)
                    {
                        break;
                    }
                }
            }

            snapshot.Html = htmlChunks.ToString();
            return snapshot;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return null;
        }
        finally
        {
            try
            {
                if (proc != null && !proc.HasExited)
                {
                    proc.Kill(entireProcessTree: true);
                    proc.WaitForExit(2000);
                }
                proc?.Dispose();
            }
            catch { }

            try
            {
                if (Directory.Exists(tempProfile))
                    Directory.Delete(tempProfile, recursive: true);
            }
            catch { }
        }
    }

    private static async Task WaitForDocumentReadyAsync(Func<string, int, Task<string?>> evalAsync, CancellationToken ct)
    {
        for (int i = 0; i < 20; i++)
        {
            ct.ThrowIfCancellationRequested();
            string? state = await evalAsync("document.readyState", 3000);
            if (state == "complete" || state == "interactive")
            {
                if (state == "complete") return;
            }
            await Task.Delay(300, ct);
        }
    }

    private static async Task<string?> WaitForPageWebSocketUrlAsync(int port, CancellationToken ct)
    {
        string listUrl = $"http://127.0.0.1:{port}/json/list";
        for (int i = 0; i < 30; i++)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                string json = await LocalHttp.GetStringAsync(listUrl, ct);
                using var doc = JsonDocument.Parse(json);
                foreach (var target in doc.RootElement.EnumerateArray())
                {
                    if (target.TryGetProperty("type", out var t) && t.GetString() == "page" &&
                        target.TryGetProperty("webSocketDebuggerUrl", out var wsProp))
                    {
                        return wsProp.GetString();
                    }
                }
            }
            catch { }
            await Task.Delay(200, ct);
        }
        return null;
    }

    private static int GetFreeTcpPort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    private const string ScrollStepJs = """
        (() => {
            const h = Math.max(document.body ? document.body.scrollHeight : 0, document.documentElement ? document.documentElement.scrollHeight : 0);
            window.scrollTo({ top: h, behavior: 'instant' });
            return String(h);
        })()
        """;

    private const string HarvestDomJs = """
        (() => {
            const images = new Set();
            const details = new Set();
            const addImg = (u) => {
                if (!u || typeof u !== 'string') return;
                u = u.trim();
                if (!u || u.startsWith('data:') || u.startsWith('blob:') || u.startsWith('javascript:')) return;
                try {
                    const resolved = new URL(u, location.href).href;
                    if (resolved.startsWith('http://') || resolved.startsWith('https://')) images.add(resolved);
                } catch {}
            };

            document.querySelectorAll('img').forEach(img => {
                addImg(img.currentSrc);
                addImg(img.src);
                ['data-original','data-hi-res-src','data-full-src','data-full','data-large_image','data-large','data-zoom-image','data-image','data-lazy-src','data-lazy','data-src','data-url'].forEach(a => addImg(img.getAttribute(a)));
                const ss = img.getAttribute('data-srcset') || img.getAttribute('srcset');
                if (ss) {
                    let bestUrl = null, bestScore = -1;
                    ss.split(',').forEach(part => {
                        const toks = part.trim().split(/\s+/);
                        if (!toks[0]) return;
                        let s = 1;
                        if (toks[1]) {
                            const d = toks[1].toLowerCase();
                            if (d.endsWith('w')) s = parseFloat(d) || 1;
                            else if (d.endsWith('x')) s = (parseFloat(d) || 1) * 1000;
                        }
                        if (s > bestScore) { bestScore = s; bestUrl = toks[0]; }
                    });
                    if (bestUrl) addImg(bestUrl);
                }
            });

            document.querySelectorAll('picture source').forEach(src => {
                const ss = src.getAttribute('data-srcset') || src.getAttribute('srcset');
                if (ss) {
                    ss.split(',').forEach(part => {
                        const toks = part.trim().split(/\s+/);
                        if (toks[0]) addImg(toks[0]);
                    });
                }
            });

            document.querySelectorAll('a[href]').forEach(a => {
                const href = a.getAttribute('href');
                if (!href || href.startsWith('#') || href.startsWith('javascript:')) return;
                try {
                    const resolved = new URL(href, location.href);
                    if (resolved.protocol !== 'http:' && resolved.protocol !== 'https:') return;
                    const p = resolved.pathname.toLowerCase();
                    if (/\.(jpe?g|png|webp|bmp)$/.test(p)) {
                        images.add(resolved.href);
                    } else if (resolved.host === location.host && a.querySelector('img')) {
                        details.add(resolved.href);
                    }
                } catch {}
            });

            // Capture CSS background-image galleries (common on game official websites & SPAs)
            const allEls = document.querySelectorAll('div, section, figure, li, a, span');
            const maxScan = Math.min(allEls.length, 2500);
            for (let i = 0; i < maxScan; i++) {
                const el = allEls[i];
                const bg = getComputedStyle(el).backgroundImage;
                if (bg && bg !== 'none' && bg.includes('url(')) {
                    const m = bg.match(/url\(["']?([^"')]+)["']?\)/i);
                    if (m && m[1]) addImg(m[1]);
                }
            }

            return JSON.stringify({
                url: location.href,
                images: Array.from(images),
                details: Array.from(details)
            });
        })()
        """;

    private const string ClickReadMoreJs = """
        (() => {
            const isVisible = (el) => {
                if (!el) return false;
                const st = getComputedStyle(el);
                if (st.display === 'none' || st.visibility === 'hidden' || parseFloat(st.opacity) < 0.05) return false;
                const r = el.getBoundingClientRect();
                return r.width > 12 && r.height > 12;
            };

            const exactMoreRe = /^(read\s*more|load\s*more|show\s*more|view\s*more|see\s*more|older\s*posts?|more|more\s+wallpapers?|more\s+images?|more\s+photos?|load\s+next|next\s+page|next|查看更多|載入更多|加载更多|顯示更多|显示更多|展開更多|展开更多|更多壁紙|更多桌布|更多圖片|更多图片|更多|下一頁|下一页)$/i;
            const attrMoreRe = /(load[-_]?more|read[-_]?more|show[-_]?more|view[-_]?more|see[-_]?more|more[-_]?btn|btn[-_]?more|pagination[-_]?next|next[-_]?page|blog-pager-older-link|loadm)/i;
            const forbidRe = /(less|collapse|close|hide|login|sign\s*in|sign\s*up|register|subscribe|cookie|privacy|policy|terms|share|comment|reply|download\s+app|install|buy|cart|menu|search|filter|sort|about|contact)/i;

            const candidates = Array.from(document.querySelectorAll('#loadM a, a.blog-pager-older-link, button, a, [role="button"], div[class*="more"], span[class*="more"], div[class*="load"], li.next a, a[rel="next"]'));
            let best = null;
            let bestScore = -1;

            for (const el of candidates) {
                if (!isVisible(el)) continue;
                if (el.disabled || el.getAttribute('aria-disabled') === 'true') continue;
                if (el.closest('header, nav') && el.getAttribute('rel') !== 'next') continue;

                const rawTxt = (el.innerText || el.textContent || '').replace(/\s+/g, ' ').trim();
                // Strip decorative trailing/leading arrows (e.g. "Load More ↯", "Next »", "›", "→")
                const txt = rawTxt.replace(/^[‹«←\s]+|[›»→↓↯Ↄ▼▽▾\u21AF\u2193\u25BC\u25BE\s]+$/g, '').trim();
                const aria = (el.getAttribute('aria-label') || el.getAttribute('title') || '').trim();
                const cls = ((typeof el.className === 'string' ? el.className : '') + ' ' + (el.id || '') + ' ' + (el.parentElement ? el.parentElement.id || '' : '')).trim();
                const combinedLabel = txt || aria;

                if (combinedLabel.length > 40) continue;
                if (forbidRe.test(combinedLabel) || forbidRe.test(aria)) continue;

                let score = 0;
                if (el.id === 'loadM' || (el.parentElement && el.parentElement.id === 'loadM')) score += 120;
                if (el.classList && el.classList.contains('blog-pager-older-link')) score += 110;
                if (el.getAttribute('rel') === 'next') score += 100;
                if (exactMoreRe.test(txt)) score += 90;
                else if (exactMoreRe.test(aria)) score += 80;
                else if (attrMoreRe.test(cls) && txt.length <= 28) score += 65;

                if (score <= 0) continue;

                // Prefer buttons further down the page (actual gallery "Read More" at bottom)
                const rect = el.getBoundingClientRect();
                const pageY = rect.top + window.scrollY;
                score += Math.min(30, pageY / 200);

                // If <a> points to external host, skip
                if (el.tagName === 'A' && el.href) {
                    try {
                        const u = new URL(el.href, location.href);
                        if (u.host !== location.host) continue;
                    } catch { continue; }
                }

                if (score > bestScore) {
                    bestScore = score;
                    best = { el, label: combinedLabel || 'Read More' };
                }
            }

            if (!best) return JSON.stringify({ action: 'none' });

            const el = best.el;
            el.scrollIntoView({ block: 'center', behavior: 'instant' });

            // If it's a real pagination link to a different page URL, return navigate so C# tracks visited URLs
            if (el.tagName === 'A') {
                const rawHref = (el.getAttribute('href') || '').trim();
                if (rawHref && !rawHref.startsWith('#') && !rawHref.toLowerCase().startsWith('javascript:')) {
                    try {
                        const target = new URL(rawHref, location.href);
                        const curNoHash = location.href.split('#')[0];
                        const tgtNoHash = target.href.split('#')[0];
                        if (tgtNoHash !== curNoHash && target.host === location.host) {
                            return JSON.stringify({ action: 'navigate', label: best.label, href: target.href });
                        }
                    } catch {}
                }
            }

            el.click();
            return JSON.stringify({ action: 'clicked', label: best.label });
        })()
        """;
}
