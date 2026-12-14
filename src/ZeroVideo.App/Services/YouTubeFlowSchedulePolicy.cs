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

    public static bool TryReadStudioDateTime(string text, out DateTimeOffset slot)
    {
        slot = default;
        var date = Regex.Match(text, @"\b(?:Jan(?:uary)?|Feb(?:ruary)?|Mar(?:ch)?|Apr(?:il)?|May|Jun(?:e)?|Jul(?:y)?|Aug(?:ust)?|Sep(?:tember)?|Oct(?:ober)?|Nov(?:ember)?|Dec(?:ember)?)\s+\d{1,2},?\s+\d{4}\b|\b\d{4}-\d{2}-\d{2}\b|\b\d{1,2}/\d{1,2}/\d{4}\b", RegexOptions.IgnoreCase);
        var time = Regex.Match(text, @"\b\d{1,2}:\d{2}\s*(?:AM|PM)\b|\b\d{1,2}:\d{2}\b", RegexOptions.IgnoreCase);
        if (!date.Success || !time.Success) return false;
        var culture = CultureInfo.GetCultureInfo("en-US");
        if (!DateTime.TryParse(date.Value, culture, DateTimeStyles.None, out var d) ||
            !DateTime.TryParse(time.Value, culture, DateTimeStyles.None, out var t)) return false;
        slot = new DateTimeOffset(d.Date.Add(t.TimeOfDay), Offset);
        return true;
    }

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
                    var rows = await ReadRowsAsync(page, ct);
                    if (ChannelFromUrl(page.Url) != channel)
                        throw new InvalidOperationException("Studio switched channels during the schedule scan.");
                    if (rows.Length == 0) break;
                    var signature = string.Join("|", rows.Select(r => r.Href));
                    if (!seen.Add(signature))
                        throw new InvalidOperationException("Studio pagination repeated a page; the schedule could not be read completely.");
                    foreach (var row in rows)
                    {
                        ct.ThrowIfCancellationRequested();
                        if (!row.Visibility.Trim().Equals("Scheduled", StringComparison.OrdinalIgnoreCase) &&
                            !Regex.IsMatch(row.Visibility, @"\bScheduled\b", RegexOptions.IgnoreCase)) continue;
                        if (string.IsNullOrWhiteSpace(row.Title) || string.IsNullOrWhiteSpace(row.Href))
                            throw new InvalidOperationException("A scheduled Studio row had no readable title or video link.");
                        // The content list often shows only a date. Read the exact
                        // schedule from the existing video's visibility panel.
                        var slot = await ReadScheduledVideoAsync(page, row.Href, channel, ct);
                        videos.Add(new(row.Title, slot));
                    }
                    var next = page.Locator("#navigate-after:visible");
                    if (await next.CountAsync() != 1)
                        throw new InvalidOperationException("Studio pagination control was not readable; cannot verify the complete schedule.");
                    var disabled = await next.EvaluateAsync<bool>("el => el.disabled === true || el.hasAttribute('disabled') || el.getAttribute('aria-disabled') === 'true' || !!el.querySelector('button:disabled')");
                    if (disabled) break;
                    await next.ClickAsync(new() { Timeout = 10000 });
                    var changed = false;
                    for (var i = 0; i < 60; i++)
                    {
                        ct.ThrowIfCancellationRequested();
                        await Task.Delay(250, ct);
                        var candidate = await SnapshotRowsAsync(page);
                        if (candidate.Length > 0 && string.Join("|", candidate.Select(r => r.Href)) != signature)
                        { changed = true; break; }
                    }
                    if (!changed) throw new InvalidOperationException("Studio did not advance to its next content page.");
                    if (pageNumber == 999) throw new InvalidOperationException("Studio content scan reached its safety limit.");
                }
            }
            log?.Invoke("YouTube Flow Scheduler: channel " + channel + "; " + videos.Count + " scheduled video(s) found.");
            return new(channel, videos.ToArray());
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

    private sealed record StudioRow(string Title, string Visibility, string Href);
    private static async Task<StudioRow[]> SnapshotRowsAsync(IPage page)
    {
        var json = await page.Locator("ytcp-video-row").EvaluateAllAsync<string>(
            """
            rows => JSON.stringify(rows.map(r => {
                const a = r.querySelector('a#video-title, #video-title a, a[href*="/video/"][href*="/edit"]');
                const v = r.querySelector('#visibility, .visibility');
                return {Title:(a?.innerText||a?.getAttribute('title')||'').trim(),
                        Visibility:(v?.innerText||v?.getAttribute('aria-label')||'').trim(),
                        Href:a?.href||''};
            }))
            """);
        return JsonSerializer.Deserialize<StudioRow[]>(json) ?? [];
    }

    private static async Task<bool> HasEmptyListAsync(IPage page)
    {
        var empty = page.GetByText(new Regex(@"^\s*(No videos|No Shorts|No content|No videos found|No results found|No videos to show)(?: yet)?[.!]?\s*$", RegexOptions.IgnoreCase));
        for (var i = 0; i < await empty.CountAsync(); i++)
            if (await empty.Nth(i).IsVisibleAsync()) return true;
        return false;
    }

    private static async Task<StudioRow[]> ReadRowsAsync(IPage page, CancellationToken ct)
    {
        for (var i = 0; i < 100; i++)
        {
            ct.ThrowIfCancellationRequested();
            var rows = await SnapshotRowsAsync(page);
            if (rows.Length > 0 && rows.All(r => r.Href.Length > 0 && r.Visibility.Length > 0)) return rows;
            if (rows.Length == 0 && await HasEmptyListAsync(page)) return [];
            await Task.Delay(250, ct);
        }
        throw new InvalidOperationException("Studio content rows or visibility labels did not load. No upload was attempted.");
    }

    private async Task<DateTimeOffset> ReadScheduledVideoAsync(IPage list, string href, string channel, CancellationToken ct)
    {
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
