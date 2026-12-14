using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Playwright;
using ZeroVideo.App.Models;

namespace ZeroVideo.App.Services;

/// <summary>Fixed Philippine posting cadence, independent of the computer's calendar.</summary>
public static class YouTubeFlowSchedulePolicy
{
    public static readonly TimeSpan Offset = TimeSpan.FromHours(8);

    public static DateTimeOffset NextSlot(DateTimeOffset now, DateTimeOffset? latest)
    {
        var floor = now.AddMinutes(20);
        if (latest.HasValue && latest.Value > floor) floor = latest.Value;
        var local = floor.ToOffset(Offset);
        var day = local.Date;
        foreach (var date in new[] { day.AddHours(7), day.AddHours(23), day.AddDays(1).AddHours(7) })
        {
            var slot = new DateTimeOffset(date, Offset);
            if (slot > floor) return slot;
        }
        throw new InvalidOperationException("Unable to calculate the next posting slot.");
    }

    private const string DatePattern = @"\b(?:Jan(?:uary)?|Feb(?:ruary)?|Mar(?:ch)?|Apr(?:il)?|May|Jun(?:e)?|Jul(?:y)?|Aug(?:ust)?|Sep(?:tember)?|Oct(?:ober)?|Nov(?:ember)?|Dec(?:ember)?)\s+\d{1,2},?\s+\d{4}\b|\b\d{1,2}\s+(?:Jan(?:uary)?|Feb(?:ruary)?|Mar(?:ch)?|Apr(?:il)?|May|Jun(?:e)?|Jul(?:y)?|Aug(?:ust)?|Sep(?:tember)?|Oct(?:ober)?|Nov(?:ember)?|Dec(?:ember)?)\s+\d{4}\b|\b\d{4}-\d{2}-\d{2}\b|\b\d{1,2}/\d{1,2}/\d{4}\b";
    private const string ZonePattern = @"\b(?:GMT|UTC)\s*[+-]\s*\d{1,2}(?::?\d{2})?\b";
    private static string Normalize(string text) => Regex.Replace(text ?? "", @"\s+", " ").Trim();

    public static bool TryReadStudioDateTime(string text, out DateTimeOffset slot)
    {
        slot = default;
        text = Normalize(text);
        var zones = Regex.Matches(text, ZonePattern, RegexOptions.IgnoreCase);
        if (zones.Cast<Match>().Any(z => !IsPhilippineTimeZone(z.Value))) return false;
        var date = Regex.Match(text, DatePattern, RegexOptions.IgnoreCase);
        // Strip timezone offsets so e.g. GMT+08:00 cannot be mistaken
        // for an actual scheduled time.
        var time = Regex.Match(Regex.Replace(text, ZonePattern, "", RegexOptions.IgnoreCase),
            @"\b\d{1,2}:\d{2}\s*(?:AM|PM)\b|\b\d{1,2}:\d{2}\b", RegexOptions.IgnoreCase);
        if (!date.Success || !time.Success) return false;
        var culture = CultureInfo.GetCultureInfo("en-US");
        if (!DateTime.TryParse(date.Value, culture, DateTimeStyles.None, out var d) ||
            !DateTime.TryParse(time.Value, culture, DateTimeStyles.None, out var t)) return false;
        slot = new DateTimeOffset(d.Date.Add(t.TimeOfDay), Offset);
        return true;
    }

    public static bool TryReadScheduledTooltip(string tooltip, string rowDate, out DateTimeOffset slot)
    {
        // A full tooltip is authoritative. The Date column may supplement
        // a time-only tooltip but must never supply an invented time.
        if (TryReadStudioDateTime(tooltip, out slot)) return true;
        if (Regex.IsMatch(Normalize(tooltip), DatePattern, RegexOptions.IgnoreCase)) return false;
        var date = Regex.Match(Normalize(rowDate), DatePattern, RegexOptions.IgnoreCase);
        return date.Success && TryReadStudioDateTime(date.Value + " " + tooltip, out slot);
    }

    public static bool IsKnownVisibility(string value) =>
        Regex.IsMatch(Normalize(value), @"^(?:Scheduled|Public|Private|Unlisted|Draft|Drafts|Members only|Members-only|Premiered|Premiere|Upcoming|Processing|Uploading|Failed|Blocked|Removed)(?:\b|$)", RegexOptions.IgnoreCase);

    public static bool IsPhilippineTimeZone(string text) =>
        Regex.IsMatch(text, @"(?:GMT|UTC)\s*\+\s*(?:08:00|0800|8:00|08|8)(?![\d:])|Philippine(?:s)?(?: Standard)? Time|Asia/Manila", RegexOptions.IgnoreCase);

    public static string Format(DateTimeOffset slot) =>
        slot.ToOffset(Offset).ToString("yyyy-MM-dd hh:mm tt", CultureInfo.InvariantCulture) + " PHT";
}

public sealed record YouTubeFlowScheduledVideo(string Title, DateTimeOffset Slot);
public sealed record YouTubeFlowChannelSchedule(string ChannelId, YouTubeFlowScheduledVideo[] Videos)
{
    public DateTimeOffset? Latest => Videos.Length == 0 ? null : Videos.Max(v => v.Slot);
    public string[] ScheduledTitles => Videos.Select(v => v.Title).ToArray();
}

/// <summary>Reads Studio in the existing signed-in dedicated browser. No content is changed.</summary>
public sealed class YouTubeFlowChannelReader(BrowserSession browser)
{
    public async Task<YouTubeFlowChannelSchedule> ReadAsync(ZeroVideoSettings settings, Action<string>? log, CancellationToken ct, string? readToken = null)
    {
        await browser.EnsureStartedAsync(settings);
        var page = await browser.Context.NewPageAsync();
        try
        {
            await page.GotoAsync("https://studio.youtube.com/", new() { WaitUntil = WaitUntilState.DOMContentLoaded, Timeout = 90000 });
            var channel = "";
            for (var i = 0; i < 100; i++)
            {
                ct.ThrowIfCancellationRequested();
                channel = ChannelFromUrl(page.Url);
                if (channel.Length > 0) break;
                await Task.Delay(250, ct);
            }
            if (channel.Length == 0)
                throw new InvalidOperationException("The signed-in YouTube Studio channel could not be identified. Sign in to the dedicated browser.");
            var browserOffset = await page.EvaluateAsync<int>("() => new Date().getTimezoneOffset()");
            if (browserOffset != -480 || TimeZoneInfo.Local.GetUtcOffset(DateTimeOffset.Now) != YouTubeFlowSchedulePolicy.Offset)
                throw new InvalidOperationException("Set Windows and the dedicated browser to Philippine time (UTC+08:00) before scheduling.");

            if (!string.IsNullOrWhiteSpace(readToken))
                return await ReadUsingApiAsync(channel, readToken.Trim(), log, ct);
            // The normal path uses the signed-in browser only, with no API token.
            var videos = new List<YouTubeFlowScheduledVideo>();
            var contentUrl = "https://studio.youtube.com/channel/" + channel + "/videos/upload";
            await page.GotoAsync(contentUrl, new() { WaitUntil = WaitUntilState.DOMContentLoaded, Timeout = 90000 });
            var tabs = await FindContentTabsAsync(page, ct);
            foreach (var url in tabs)
            {
                if (ChannelFromUrl(url) != channel) throw new InvalidOperationException("A Studio content tab points to another channel.");
                await page.GotoAsync(url, new() { WaitUntil = WaitUntilState.DOMContentLoaded, Timeout = 90000 });
                var seen = new HashSet<string>(StringComparer.Ordinal);
                for (var pageNumber = 0; pageNumber < 1000; pageNumber++)
                {
                    ct.ThrowIfCancellationRequested();
                    var rows = await ReadRowsAsync(page, log, ct);
                    if (ChannelFromUrl(page.Url) != channel)
                        throw new InvalidOperationException("Studio switched channels during the schedule scan.");
                    if (rows.Length == 0) break;
                    var signature = RowSignature(rows);
                    if (!seen.Add(signature))
                        throw new InvalidOperationException("Studio pagination repeated a page; the schedule could not be read completely.");
                    foreach (var row in rows)
                    {
                        ct.ThrowIfCancellationRequested();
                        if (!Regex.IsMatch(row.Visibility, @"^(Scheduled|Upcoming)\b", RegexOptions.IgnoreCase)) continue;
                        if (string.IsNullOrWhiteSpace(row.Title))
                            throw new InvalidOperationException("A scheduled Studio row had no readable title.");
                        // The exact date/time is exposed by the Scheduled
                        // visibility label on hover, not just the Date column.
                        var hovered = await ReadScheduledHoverAsync(page, row, log, ct);
                        var slot = hovered ?? await ReadScheduledVideoAsync(page, row.Href, channel, ct);
                        log?.Invoke("YouTube Flow: scheduled upload detected — " + row.Title + " — " + YouTubeFlowSchedulePolicy.Format(slot));
                        videos.Add(new(row.Title, slot));
                    }
                    var next = await FindNextPageAsync(page);
                    if (next is null)
                        throw new InvalidOperationException("Studio pagination control was not readable; cannot verify the complete schedule.");
                    var disabled = await next.EvaluateAsync<bool>("el => el.disabled === true || el.hasAttribute('disabled') || el.getAttribute('aria-disabled') === 'true' || !!el.querySelector('button:disabled, [aria-disabled=true]')");
                    if (disabled) break;
                    await next.ClickAsync(new() { Timeout = 10000 });
                    var changed = false;
                    for (var i = 0; i < 60; i++)
                    {
                        ct.ThrowIfCancellationRequested();
                        await Task.Delay(250, ct);
                        var candidate = await SnapshotRowsAsync(page);
                        if (candidate.Length > 0 && RowSignature(candidate) != signature)
                        { changed = true; break; }
                    }
                    if (!changed) throw new InvalidOperationException("Studio did not advance to its next content page.");
                    if (pageNumber == 999) throw new InvalidOperationException("Studio content scan reached its safety limit.");
                }
            }
            log?.Invoke("YouTube Flow Scheduler: channel " + channel + "; " + videos.Count + " scheduled video(s) found.");
            return new(channel, videos.ToArray());
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            await SaveReaderDiagnosticAsync(page, log);
            throw;
        }
        finally { try { await page.CloseAsync(); } catch (PlaywrightException) { } }
    }


    private static readonly HttpClient ReadHttp = new() { Timeout = TimeSpan.FromSeconds(90) };

    // Optional, explicit read-only OAuth path. No token is stored or logged.
    // The uploads playlist and videos.list status.publishAt provide exact UTC
    // timestamps. Check the authenticated owner against the Studio channel.
    private static async Task<YouTubeFlowChannelSchedule> ReadUsingApiAsync(string expectedChannel,
        string token, Action<string>? log, CancellationToken ct)
    {
        async Task<JsonDocument> GetAsync(string resource)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get,
                "https://www.googleapis.com/youtube/v3/" + resource);
            request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
            using var response = await ReadHttp.SendAsync(request, ct);
            if (!response.IsSuccessStatusCode)
                throw new InvalidOperationException("YouTube schedule read failed (HTTP " + (int)response.StatusCode +
                    "). Supply a valid OAuth token with youtube.readonly or broader read access, or clear the token to use Studio.");
            return JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
        }
        using var channels = await GetAsync("channels?part=contentDetails&mine=true&maxResults=50");
        var match = channels.RootElement.GetProperty("items").EnumerateArray()
            .FirstOrDefault(c => c.GetProperty("id").GetString() == expectedChannel);
        if (match.ValueKind != JsonValueKind.Object)
            throw new InvalidOperationException("OAuth token is not authorized for the signed-in Studio channel.");
        var uploads = match.GetProperty("contentDetails").GetProperty("relatedPlaylists").GetProperty("uploads").GetString();
        if (string.IsNullOrWhiteSpace(uploads))
            throw new InvalidOperationException("YouTube did not return the current channel's uploads playlist.");
        var result = new List<YouTubeFlowScheduledVideo>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        string? pageToken = null;
        var pages = new HashSet<string>(StringComparer.Ordinal);
        do
        {
            ct.ThrowIfCancellationRequested();
            if (!pages.Add(pageToken ?? "")) throw new InvalidOperationException("YouTube API pagination repeated.");
            using var playlist = await GetAsync("playlistItems?part=contentDetails&maxResults=50&playlistId=" +
                Uri.EscapeDataString(uploads) + (string.IsNullOrEmpty(pageToken) ? "" : "&pageToken=" + Uri.EscapeDataString(pageToken)));
            var ids = playlist.RootElement.GetProperty("items").EnumerateArray()
                .Select(x => x.GetProperty("contentDetails").GetProperty("videoId").GetString())
                .Where(x => !string.IsNullOrWhiteSpace(x)).Select(x => x!).Where(seen.Add).ToArray();
            if (ids.Length > 0)
            {
                using var data = await GetAsync("videos?part=snippet,status&id=" + Uri.EscapeDataString(string.Join(",", ids)));
                foreach (var item in data.RootElement.GetProperty("items").EnumerateArray())
                {
                    var snippet = item.GetProperty("snippet");
                    if (snippet.GetProperty("channelId").GetString() != expectedChannel)
                        throw new InvalidOperationException("Unexpected channel in YouTube API response.");
                    var status = item.GetProperty("status");
                    if (status.GetProperty("privacyStatus").GetString() != "private" ||
                        !status.TryGetProperty("publishAt", out var time)) continue;
                    if (!DateTimeOffset.TryParse(time.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.None, out var slot))
                        throw new InvalidOperationException("A scheduled video returned an invalid publishAt timestamp.");
                    if (slot > DateTimeOffset.Now)
                        result.Add(new(snippet.GetProperty("title").GetString() ?? "", slot.ToOffset(YouTubeFlowSchedulePolicy.Offset)));
                }
            }
            pageToken = playlist.RootElement.TryGetProperty("nextPageToken", out var next) ? next.GetString() : null;
        } while (!string.IsNullOrEmpty(pageToken));
        log?.Invoke("YouTube Flow Scheduler: exact schedule read through owner-authorized YouTube Data API; " + result.Count + " scheduled video(s).");
        return new(expectedChannel, result.ToArray());
    }

    public static string ChannelFromUrl(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Host != "studio.youtube.com") return "";
        var match = Regex.Match(uri.AbsolutePath, @"^/channel/(UC[A-Za-z0-9_-]+)(?:/|$)");
        return match.Success ? match.Groups[1].Value : "";
    }

    private static async Task<string[]> FindContentTabsAsync(IPage page, CancellationToken ct)
    {
        // Studio uses /videos/upload and /videos/short for the Videos/Shorts tabs.
        // Inspect the actual tab links instead of guessing which ones exist.
        for (var i = 0; i < 100; i++)
        {
            ct.ThrowIfCancellationRequested();
            var urls = await page.EvaluateAsync<string[]>("() => [...new Set([...document.querySelectorAll('a[href]')].map(a=>a.href).filter(h=>/\\/channel\\/UC[\\w-]+\\/videos\\/(upload|short)(?:[?#]|$)/.test(h)).map(h=>h.split('?')[0].split('#')[0]))]");
            if (urls.Any(u => u.EndsWith("/videos/upload", StringComparison.Ordinal)))
            {
                // Shorts may not appear on channels with no Shorts. If the
                // visible tab exists but is not a link, resolve its known route.
                var shortTab = page.GetByRole(AriaRole.Tab, new() { Name = "Shorts", Exact = true });
                if (!urls.Any(u => u.EndsWith("/videos/short", StringComparison.Ordinal)) &&
                    await shortTab.CountAsync() > 0)
                    urls = urls.Append(urls.First(u => u.EndsWith("/videos/upload", StringComparison.Ordinal)).Replace("/videos/upload", "/videos/short")).ToArray();
                return urls;
            }
            var rows = await SnapshotRowsAsync(page);
            if (rows.Length > 0 || await HasEmptyListAsync(page))
            {
                var root = new Uri(page.Url).GetLeftPart(UriPartial.Authority) + "/channel/" + ChannelFromUrl(page.Url) + "/videos/";
                var shorts = page.GetByText("Shorts", new() { Exact = true });
                return await shorts.CountAsync() > 0 ? [root + "upload", root + "short"] : [root + "upload"];
            }
            await Task.Delay(250, ct);
        }
        throw new InvalidOperationException("Studio content tabs did not load.");
    }

    private sealed record StudioRow(int Index, string Title, string Visibility, string Href, string DateText);
    private static string RowSignature(StudioRow[] rows) =>
        string.Join("|", rows.Select(r => r.Href.Length > 0 ? r.Href : r.Title + ":" + r.DateText));

    private static async Task<ILocator> RowLocatorAsync(IPage page)
    {
        var standard = page.Locator("ytcp-video-row:visible");
        if (await standard.CountAsync() > 0) return standard;
        var alternate = page.Locator("ytcp-video-list-row:visible, ytcp-video-list-item:visible");
        if (await alternate.CountAsync() > 0) return alternate;
        return page.Locator("[role=row]:visible").Filter(new() { Has = page.Locator("a[href*='/video/']") });
    }

    private static async Task<StudioRow[]> SnapshotRowsAsync(IPage page)
    {
        var locator = await RowLocatorAsync(page);
        var json = await locator.EvaluateAllAsync<string>(
            """
            rows => JSON.stringify(rows.map((r, index) => {
                // Studio cell implementations can use light DOM, open shadow
                // roots or slotted content. Search all of those, not only the
                // old #visibility/.visibility selector.
                const all = [];
                const walk = el => {
                    for (const child of el.children || []) {
                        all.push(child); walk(child);
                        if (child.shadowRoot) walk(child.shadowRoot);
                    }
                };
                walk(r); if (r.shadowRoot) walk(r.shadowRoot);
                const find = sel => all.filter(e => e.matches(sel));
                const text = e => (e?.innerText || e?.textContent || e?.getAttribute('aria-label') || '').trim();
                const clean = s => s.replace(/\s+/g,' ').trim();
                const links = find('a[href*="/video/"]');
                const link = links.find(e => /\/video\/[\w-]+\/edit(?:[/?#]|$)/.test(e.href) && (text(e)||e.getAttribute('title'))) ||
                    links.find(e => /\/video\/[\w-]+\/edit(?:[/?#]|$)/.test(e.href));
                const titles = find('#video-title, a#video-title, #video-title-text, ytcp-video-list-cell-video #title');
                const title = titles.map(e => clean(text(e)||e.getAttribute('title')||'')).find(Boolean) ||
                    clean(text(link)||link?.getAttribute('title')||'');
                const state = /^(Scheduled|Public|Private|Unlisted|Drafts?|Members only|Members-only|Premiered|Premiere|Upcoming|Processing|Uploading|Failed|Blocked|Removed)$/i;
                const cells = find('ytcp-video-list-cell-visibility, ytcp-video-visibility, #visibility, #visibility-text, #visibility-label, .visibility, [id*="visibility"], [class*="visibility"]');
                const isShown = e => {
                    const rect=e.getBoundingClientRect();
                    return rect.width>0 && rect.height>0 && getComputedStyle(e).visibility!=='hidden' && getComputedStyle(e).display!=='none';
                };
                let labels = [...cells, ...all.filter(e => cells.some(c => c.contains(e)))].filter(isShown)
                    .flatMap(e => [clean(text(e)), clean(e.getAttribute('aria-label')||''), clean(e.getAttribute('title')||'')]);
                // Exact visible status text is a fallback when a new Studio
                // build renamed the visibility cell. Avoid matching a title.
                if (!labels.some(x => state.test(x)))
                    labels = [...labels, ...all.filter(e => isShown(e) && !titles.includes(e) &&
                        !links.some(a => a === e || a.contains(e)) && e.children.length === 0)
                        .map(e => clean(text(e)))];
                const visibility = labels.find(x => state.test(x)) ||
                    labels.find(x => /^(Scheduled|Public|Private|Unlisted|Drafts?|Members only|Members-only|Premiered|Premiere|Upcoming|Processing|Uploading|Failed|Blocked|Removed)\b/i.test(x)) || '';
                const dates = find('ytcp-video-list-cell-date, #date, #date-text, #video-date, .date');
                const dateText = dates.map(text).filter(Boolean).join(' | ');
                return {Index:index, Title:title, Visibility:visibility, Href:link?.href||'', DateText:dateText};
            }))
            """);
        return JsonSerializer.Deserialize<StudioRow[]>(json) ?? [];
    }

    private static async Task<ILocator?> FindNextPageAsync(IPage page)
    {
        foreach (var selector in new[] { "#navigate-after:visible", "ytcp-button[aria-label='Next page']:visible",
            "button[aria-label='Next page']:visible", "[aria-label='Next page']:visible" })
        {
            var next = page.Locator(selector);
            if (await next.CountAsync() == 1) return next;
        }
        return null;
    }

    private static async Task<string[]> VisibleTooltipTextsAsync(IPage page)
    {
        return await page.Locator("tp-yt-paper-tooltip:visible, ytcp-tooltip:visible, yt-tooltip:visible, [role=tooltip]:visible, #tooltip:visible")
            .EvaluateAllAsync<string[]>(
                """
                nodes => [...new Set(nodes.filter(el => {
                    const r=el.getBoundingClientRect(), s=getComputedStyle(el);
                    return r.width>0 && r.height>0 && s.visibility!=='hidden' && s.opacity!=='0' &&
                        !el.hidden && el.getAttribute('aria-hidden')!=='true' &&
                        !el.classList.contains('hidden');
                }).map(el => (el.innerText||el.textContent||'').replace(/\s+/g,' ').trim()).filter(Boolean))]
                """);
    }

    private static async Task<DateTimeOffset?> ReadScheduledHoverAsync(IPage page, StudioRow row, Action<string>? log, CancellationToken ct)
    {
        var rows = await RowLocatorAsync(page);
        if (await rows.CountAsync() <= row.Index) return null;
        var element = rows.Nth(row.Index);
        // Scope hover to the same video row; never hover unrelated global
        // Scheduled labels. Prefer the precise visible label, then its cell.
        var exact = element.GetByText(new Regex(@"^\s*(Scheduled|Upcoming)\s*$", RegexOptions.IgnoreCase));
        var targets = new List<ILocator>();
        for (var i = 0; i < await exact.CountAsync(); i++)
            if (await exact.Nth(i).IsVisibleAsync()) targets.Add(exact.Nth(i));
        foreach (var selector in new[] { "#visibility-text", "#visibility-label", "ytcp-video-list-cell-visibility", "#visibility", ".visibility" })
        {
            var candidate = element.Locator(selector + ":visible");
            if (await candidate.CountAsync() == 1) targets.Add(candidate);
        }
        foreach (var target in targets)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                // Dismiss the previous row's tooltip first, then only accept
                // newly exposed tooltip content or a row-scoped accessibility label.
                await page.Mouse.MoveAsync(1, 1);
                await Task.Delay(400, ct);
                var before = (await VisibleTooltipTextsAsync(page)).ToHashSet(StringComparer.Ordinal);
                await target.ScrollIntoViewIfNeededAsync(new() { Timeout = 5000 });
                await target.HoverAsync(new() { Timeout = 6000 });
                log?.Invoke("YouTube Flow: hovering Scheduled visibility for " + row.Title);
                for (var poll = 0; poll < 24; poll++)
                {
                    ct.ThrowIfCancellationRequested();
                    var own = await target.EvaluateAsync<string[]>(
                        """
                        el => {
                            const out=[];
                            for (const n of [el, el.parentElement, el.closest('ytcp-video-list-cell-visibility')]) {
                                if(!n)continue;
                                for(const key of ['title','aria-label','data-tooltip','tooltip-text']) {
                                    const t=n.getAttribute(key); if(t)out.push(t);
                                }
                                const root=n.getRootNode();
                                for(const id of (n.getAttribute('aria-describedby')||'').split(/\s+/).filter(Boolean)) {
                                    const desc=root.getElementById?.(id)||document.getElementById(id);
                                    if(desc)out.push(desc.innerText||desc.textContent||'');
                                }
                            }
                            return out.filter(Boolean);
                        }
                        """);
                    var candidates = own.Concat((await VisibleTooltipTextsAsync(page)).Where(x => !before.Contains(x)));
                    foreach (var candidate in candidates.Distinct(StringComparer.Ordinal))
                    {
                        if (YouTubeFlowSchedulePolicy.TryReadScheduledTooltip(candidate, row.DateText, out var slot))
                        {
                            log?.Invoke("YouTube Flow: exact scheduled time read from hover tooltip: " + YouTubeFlowSchedulePolicy.Format(slot));
                            await page.Mouse.MoveAsync(1, 1);
                            return slot;
                        }
                    }
                    await Task.Delay(250, ct);
                }
            }
            catch (PlaywrightException ex)
            {
                log?.Invoke("YouTube Flow: scheduled tooltip target changed: " + ex.Message.Split('\n')[0]);
            }
        }
        log?.Invoke("YouTube Flow: hover tooltip did not expose an exact date/time; checking the video's read-only visibility panel.");
        return null;
    }

    private static async Task SaveReaderDiagnosticAsync(IPage page, Action<string>? log)
    {
        try
        {
            var folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ZeroVideo", "PublishingDiagnostics");
            Directory.CreateDirectory(folder);
            var stem = Path.Combine(folder, "YouTube-Schedule-Read-" + DateTime.Now.ToString("yyyyMMdd-HHmmss-fff"));
            var rows = await SnapshotRowsAsync(page);
            await File.WriteAllTextAsync(stem + ".json", JsonSerializer.Serialize(new {
                Url = page.Url, RowCount = rows.Length,
                Rows = rows.Select(r => new { r.Index, r.Visibility, HasTitle = r.Title.Length > 0, HasLink = r.Href.Length > 0, r.DateText }),
                Tooltips = await VisibleTooltipTextsAsync(page)
            }, new JsonSerializerOptions { WriteIndented = true }));
            await page.ScreenshotAsync(new() { Path = stem + ".png", Timeout = 10000, FullPage = true });
            log?.Invoke("YouTube Flow: schedule-reading diagnostics saved locally: " + stem);
        }
        catch (Exception ex) { log?.Invoke("YouTube Flow: diagnostic capture unavailable: " + ex.Message); }
    }

    private static async Task<bool> HasEmptyListAsync(IPage page)
    {
        var empty = page.GetByText(new Regex(@"^\s*(No videos|No Shorts|No content|No videos found|No results found|No videos to show)(?: yet)?[.!]?\s*$", RegexOptions.IgnoreCase));
        for (var i = 0; i < await empty.CountAsync(); i++)
            if (await empty.Nth(i).IsVisibleAsync()) return true;
        return false;
    }

    private static async Task<StudioRow[]> ReadRowsAsync(IPage page, Action<string>? log, CancellationToken ct)
    {
        for (var i = 0; i < 100; i++)
        {
            ct.ThrowIfCancellationRequested();
            var rows = await SnapshotRowsAsync(page);
            if (rows.Length > 0 && rows.All(r => r.Title.Length > 0 && YouTubeFlowSchedulePolicy.IsKnownVisibility(r.Visibility)))
            {
                log?.Invoke("YouTube Flow: " + rows.Length + " content rows loaded; " +
                    rows.Count(r => Regex.IsMatch(r.Visibility, @"^(Scheduled|Upcoming)\b", RegexOptions.IgnoreCase)) + " scheduled rows.");
                return rows;
            }
            if (rows.Length == 0 && await HasEmptyListAsync(page)) return [];
            await Task.Delay(250, ct);
        }
        throw new InvalidOperationException("Studio content rows or visibility labels did not load. No upload was attempted.");
    }

    private async Task<DateTimeOffset> ReadScheduledVideoAsync(IPage list, string href, string channel, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(href))
            throw new InvalidOperationException("Scheduled tooltip did not expose an exact time and its video details link was unavailable.");
        var uri = new Uri(new Uri(list.Url), href);
        if (uri.Host != "studio.youtube.com" || !Regex.IsMatch(uri.AbsolutePath, @"^/video/[A-Za-z0-9_-]+/edit/?$"))
            throw new InvalidOperationException("Unexpected Studio video details link.");
        var page = await browser.Context.NewPageAsync();
        try
        {
            await page.GotoAsync(uri.AbsoluteUri, new() { WaitUntil = WaitUntilState.DOMContentLoaded, Timeout = 90000 });
            for (var i = 0; i < 60; i++)
            {
                ct.ThrowIfCancellationRequested();
                var date = page.Locator("#datepicker-trigger:visible");
                var time = page.Locator("#time-of-day-trigger:visible");
                if (await date.CountAsync() == 1 && await time.CountAsync() == 1)
                {
                    var dateText = await date.InnerTextAsync();
                    var timeText = await time.InnerTextAsync();
                    var panel = page.Locator("ytcp-video-visibility-select:visible");
                    if (await panel.CountAsync() == 1 &&
                        YouTubeFlowSchedulePolicy.IsPhilippineTimeZone(await panel.InnerTextAsync()) &&
                        YouTubeFlowSchedulePolicy.TryReadStudioDateTime(dateText + " " + timeText, out var slot))
                        return slot;
                }
                if (i == 10)
                {
                    // Opening the visibility panel is read-only; never click Save.
                    foreach (var selector in new[] { "#visibility-button:visible", "ytcp-video-visibility-select:visible", "ytcp-video-visibility-select #select-button:visible" })
                    {
                        var control = page.Locator(selector);
                        if (await control.CountAsync() != 1) continue;
                        await control.ClickAsync(new() { Timeout = 5000 });
                        break;
                    }
                }
                await Task.Delay(250, ct);
            }
            throw new InvalidOperationException("Could not read the exact scheduled date, time and UTC+08:00 timezone for " + uri.AbsolutePath + ". No upload was attempted.");
        }
        finally { try { await page.CloseAsync(); } catch (PlaywrightException) { } }
    }
}
