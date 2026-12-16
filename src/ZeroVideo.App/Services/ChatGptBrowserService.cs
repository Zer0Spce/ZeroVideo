using System.Text.Json;
using Microsoft.Playwright;
using ZeroVideo.App.Models;

namespace ZeroVideo.App.Services;

public sealed class ChatGptBrowserService(BrowserSession browser, AutomationProfileService profiles)
{
    private bool _newChatRequested;

    /// <summary>
    /// One-shot request. The next ChatGPT operation starts a fresh conversation,
    /// then all later ZeroVideo work continues in that same conversation.
    /// </summary>
    public void RequestNewChat() => _newChatRequested = true;

    public const string SchedulerThumbnailThread = "https://chatgpt.com/c/6b1f990d-7e78-83ec-a27e-c2f2d89f9e6e";

    public static bool IsSchedulerThumbnailThread(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) &&
        uri.Scheme == Uri.UriSchemeHttps &&
        string.Equals(uri.Host, "chatgpt.com", StringComparison.OrdinalIgnoreCase) &&
        string.Equals(uri.AbsolutePath.TrimEnd('/'), "/c/6b1f990d-7e78-83ec-a27e-c2f2d89f9e6e", StringComparison.Ordinal);

    public static string BuildSchedulerThumbnailPrompt(string title)
    {
        if (string.IsNullOrWhiteSpace(title)) throw new ArgumentException("Video title is missing.");
        return "make me a thumbnail for \"" + title.Trim() + "\"";
    }

    private static void RequireSchedulerThumbnailThread(IPage page)
    {
        if (page.IsClosed || !IsSchedulerThumbnailThread(page.Url))
            throw new InvalidOperationException("The designated thumbnail conversation is unavailable or changed. No other chat will be used. Sign in and open the exact supplied conversation.");
    }

    // This path never calls GetProjectPageAsync, RequestNewChat, or the
    // generic image prompt routing helpers. Every selected video uses the
    // same user-provided thread, with the literal requested prompt only.
    public async Task<string> GenerateSchedulerThumbnailAsync(
        string title, ZeroVideoSettings settings, string destination, Action<string>? log, CancellationToken ct,
        bool recoverUnassigned = false)
    {
        var prompt = BuildSchedulerThumbnailPrompt(title);
        await browser.EnsureStartedAsync(settings);
        var page = browser.Context.Pages.FirstOrDefault(p => !p.IsClosed && IsSchedulerThumbnailThread(p.Url));
        if (page is null)
        {
            page = await browser.Context.NewPageAsync();
            await page.GotoAsync(SchedulerThumbnailThread, new() { WaitUntil = WaitUntilState.DOMContentLoaded, Timeout = 120000 });
        }
        RequireSchedulerThumbnailThread(page);
        await page.BringToFrontAsync();
        var profile = await profiles.LoadAsync(settings.AutomationProfilePath);
        await ChatGptComposer.WaitForTextIdleAsync(page, profile.ChatGpt.PromptInputs, profile.ChatGpt.StopButtons, log, ct);
        RequireSchedulerThumbnailThread(page);

        var users = page.Locator("[data-message-author-role='user']");
        var baselineCount = await users.CountAsync();
        var baselineIds = await users.EvaluateAllAsync<string[]>(
            "els => els.map(e=>e.getAttribute('data-message-id')||e.closest('[data-message-id]')?.getAttribute('data-message-id')||'').filter(Boolean)");
        var oldIds = baselineIds.ToHashSet(StringComparer.Ordinal);
        var assistantBaseline = await ChatGptImageResponseGuard.AssistantTurnCountAsync(page);
        var oldImageSources = (await page.Locator("img").EvaluateAllAsync<string[]>(
            "els => [...new Set(els.flatMap(e=>[e.currentSrc,e.src]).filter(Boolean))]")).ToHashSet(StringComparer.Ordinal);

        // If a previous run generated the exact latest requested thumbnail
        // but failed to save it, recover it instead of paying for a new image.
        // Replacement of an already assigned thumbnail still generates anew.
        var recovery = recoverUnassigned
            ? await FindSchedulerThumbnailCandidateAsync(page, prompt, baselineCount, oldIds, true)
            : null;
        var recovering = recovery is not null;
        if (recovering)
            log?.Invoke("Scheduler thumbnail: recovering the completed image from the latest matching prompt.");
        else
            await SendSchedulerThumbnailPromptAsync(page, prompt, profile.ChatGpt.PromptInputs,
                profile.ChatGpt.SendButtons, profile.ChatGpt.StopButtons, baselineCount, oldIds,
                () => RequireSchedulerThumbnailThread(page), log, ct);

        var deadline = DateTime.UtcNow.AddMinutes(10);
        string? lastSource = null;
        var stable = 0;
        var sawImage = false;
        var saveAttempts = 0;
        var reportedWaiting = false;
        while (DateTime.UtcNow < deadline)
        {
            ct.ThrowIfCancellationRequested();
            RequireSchedulerThumbnailThread(page);
            try
            {
                var candidate = await FindSchedulerThumbnailCandidateAsync(page, prompt, baselineCount, oldIds, recovering, oldImageSources);
                if (candidate is not null)
                {
                    var source = await candidate.EvaluateAsync<string>("el => el.currentSrc || el.src || ''");
                    if (!string.IsNullOrWhiteSpace(source))
                    {
                        if (!sawImage)
                            log?.Invoke("Scheduler thumbnail: generated image detected; waiting for it to settle before downloading.");
                        sawImage = true;
                        stable = string.Equals(source, lastSource, StringComparison.Ordinal) ? stable + 1 : 1;
                        lastSource = source;
                        // Use a narrow stop control check instead of a broad
                        // aria-label*=Stop selector that can match image UI.
                        var busy = await AnyVisibleAsync(page, new[] {
                            "[data-testid='stop-button']", "button[aria-label='Stop generating' i]",
                            "button[aria-label='Stop response' i]", "button[aria-label='Stop streaming' i]"
                        });
                        if (!busy && stable >= 2)
                        {
                            RequireSchedulerThumbnailThread(page);
                            log?.Invoke("Scheduler thumbnail: downloading the generated image (attempt " + (++saveAttempts) + ").");
                            if (await ChatGptImageAssetSaver.TrySaveSchedulerThumbnailAsync(
                                page, candidate, destination, log, ct, allowScreenshot: saveAttempts >= 2,
                                requireThread: () => RequireSchedulerThumbnailThread(page)))
                            {
                                RequireSchedulerThumbnailThread(page);
                                log?.Invoke("Scheduler thumbnail: image downloaded and ready to assign.");
                                return destination;
                            }
                            if (saveAttempts >= 4)
                                throw new IOException("Thumbnail was generated, but its image could not be downloaded or saved. Retry Add Thumbnails to recover the same image.");
                        }
                    }
                }
                else
                {
                    stable = 0;
                    lastSource = null;
                    if (!reportedWaiting)
                    {
                        log?.Invoke("Scheduler thumbnail: waiting for the image in the matching reply, not older images in the conversation.");
                        reportedWaiting = true;
                    }
                    if (!recovering && await ChatGptImageResponseGuard.NewTurnContainsRefusalAsync(page, assistantBaseline))
                        throw new ChatGptImageRefusedException("The designated thumbnail conversation declined this image.");
                }
            }
            catch (PlaywrightException ex)
            {
                log?.Invoke("Scheduler thumbnail: image element changed while loading: " + ex.Message.Split('\n')[0]);
            }
            await Task.Delay(1250, ct);
        }
        throw new TimeoutException(sawImage
            ? "The thumbnail appeared but did not finish downloading. Retry Add Thumbnails to recover it."
            : "No generated image could be located after the exact thumbnail prompt. No other conversation was used.");
    }

    public const string EverydaySecretsThumbnailThread = "https://chatgpt.com/c/6b2200a4-4a20-83ec-925d-583cd898bdcf";

    public static bool IsEverydaySecretsThumbnailThread(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) &&
        uri.Scheme == Uri.UriSchemeHttps &&
        string.Equals(uri.Host, "chatgpt.com", StringComparison.OrdinalIgnoreCase) &&
        string.Equals(uri.AbsolutePath.TrimEnd('/'), "/c/6b2200a4-4a20-83ec-925d-583cd898bdcf", StringComparison.Ordinal);

    private static void RequireEverydaySecretsThumbnailThread(IPage page)
    {
        if (page.IsClosed || !IsEverydaySecretsThumbnailThread(page.Url))
            throw new InvalidOperationException("The Everyday Secrets thumbnail conversation is unavailable or changed. No other chat will be used.");
    }

    public Task<string> GenerateChannelSchedulerThumbnailAsync(
        string title, ZeroVideoSettings settings, string destination, Action<string>? log, CancellationToken ct,
        bool recoverUnassigned, bool everydaySecrets, bool shorts) =>
        everydaySecrets
            ? GenerateEverydaySecretsThumbnailAsync(title, settings, destination, log, ct, recoverUnassigned, shorts)
            : shorts
                ? GenerateShortsSchedulerThumbnailAsync(title, settings, destination, log, ct, recoverUnassigned)
                : GenerateSchedulerThumbnailAsync(title, settings, destination, log, ct, recoverUnassigned);

    public async Task<string> GenerateEverydaySecretsThumbnailAsync(
        string title, ZeroVideoSettings settings, string destination, Action<string>? log, CancellationToken ct,
        bool recoverUnassigned, bool shorts)
    {
        var prompt = shorts ? BuildShortsSchedulerThumbnailPrompt(title) : BuildSchedulerThumbnailPrompt(title);
        await browser.EnsureStartedAsync(settings);
        var page = browser.Context.Pages.FirstOrDefault(p => !p.IsClosed && IsEverydaySecretsThumbnailThread(p.Url));
        if (page is null)
        {
            page = await browser.Context.NewPageAsync();
            await page.GotoAsync(EverydaySecretsThumbnailThread, new() { WaitUntil = WaitUntilState.DOMContentLoaded, Timeout = 120000 });
        }
        RequireEverydaySecretsThumbnailThread(page);
        await page.BringToFrontAsync();
        var profile = await profiles.LoadAsync(settings.AutomationProfilePath);
        await ChatGptComposer.WaitForTextIdleAsync(page, profile.ChatGpt.PromptInputs, profile.ChatGpt.StopButtons, log, ct);
        RequireEverydaySecretsThumbnailThread(page);

        var users = page.Locator("[data-message-author-role='user']");
        var baselineCount = await users.CountAsync();
        var baselineIds = await users.EvaluateAllAsync<string[]>(
            "els => els.map(e=>e.getAttribute('data-message-id')||e.closest('[data-message-id]')?.getAttribute('data-message-id')||'').filter(Boolean)");
        var oldIds = baselineIds.ToHashSet(StringComparer.Ordinal);
        var assistantBaseline = await ChatGptImageResponseGuard.AssistantTurnCountAsync(page);
        var oldImageSources = (await page.Locator("img").EvaluateAllAsync<string[]>(
            "els => [...new Set(els.flatMap(e=>[e.currentSrc,e.src]).filter(Boolean))]")).ToHashSet(StringComparer.Ordinal);

        // If a previous run generated the exact latest requested thumbnail
        // but failed to save it, recover it instead of paying for a new image.
        // Replacement of an already assigned thumbnail still generates anew.
        var recovery = recoverUnassigned
            ? await FindSchedulerThumbnailCandidateAsync(page, prompt, baselineCount, oldIds, true)
            : null;
        var recovering = recovery is not null;
        if (recovering)
            log?.Invoke("Scheduler thumbnail: recovering the completed image from the latest matching prompt.");
        else
            await SendSchedulerThumbnailPromptAsync(page, prompt, profile.ChatGpt.PromptInputs,
                profile.ChatGpt.SendButtons, profile.ChatGpt.StopButtons, baselineCount, oldIds,
                () => RequireEverydaySecretsThumbnailThread(page), log, ct);

        var deadline = DateTime.UtcNow.AddMinutes(10);
        string? lastSource = null;
        var stable = 0;
        var sawImage = false;
        var saveAttempts = 0;
        var reportedWaiting = false;
        while (DateTime.UtcNow < deadline)
        {
            ct.ThrowIfCancellationRequested();
            RequireEverydaySecretsThumbnailThread(page);
            try
            {
                var candidate = await FindSchedulerThumbnailCandidateAsync(page, prompt, baselineCount, oldIds, recovering, oldImageSources);
                if (candidate is not null)
                {
                    var source = await candidate.EvaluateAsync<string>("el => el.currentSrc || el.src || ''");
                    if (!string.IsNullOrWhiteSpace(source))
                    {
                        if (!sawImage)
                            log?.Invoke("Scheduler thumbnail: generated image detected; waiting for it to settle before downloading.");
                        sawImage = true;
                        stable = string.Equals(source, lastSource, StringComparison.Ordinal) ? stable + 1 : 1;
                        lastSource = source;
                        // Use a narrow stop control check instead of a broad
                        // aria-label*=Stop selector that can match image UI.
                        var busy = await AnyVisibleAsync(page, new[] {
                            "[data-testid='stop-button']", "button[aria-label='Stop generating' i]",
                            "button[aria-label='Stop response' i]", "button[aria-label='Stop streaming' i]"
                        });
                        if (!busy && stable >= 2)
                        {
                            RequireEverydaySecretsThumbnailThread(page);
                            log?.Invoke("Scheduler thumbnail: downloading the generated image (attempt " + (++saveAttempts) + ").");
                            if (await ChatGptImageAssetSaver.TrySaveSchedulerThumbnailAsync(
                                page, candidate, destination, log, ct, allowScreenshot: saveAttempts >= 2,
                                requireThread: () => RequireEverydaySecretsThumbnailThread(page)))
                            {
                                RequireEverydaySecretsThumbnailThread(page);
                                log?.Invoke("Scheduler thumbnail: image downloaded and ready to assign.");
                                return destination;
                            }
                            if (saveAttempts >= 4)
                                throw new IOException("Thumbnail was generated, but its image could not be downloaded or saved. Retry Add Thumbnails to recover the same image.");
                        }
                    }
                }
                else
                {
                    stable = 0;
                    lastSource = null;
                    if (!reportedWaiting)
                    {
                        log?.Invoke("Scheduler thumbnail: waiting for the image in the matching reply, not older images in the conversation.");
                        reportedWaiting = true;
                    }
                    if (!recovering && await ChatGptImageResponseGuard.NewTurnContainsRefusalAsync(page, assistantBaseline))
                        throw new ChatGptImageRefusedException("The designated thumbnail conversation declined this image.");
                }
            }
            catch (PlaywrightException ex)
            {
                log?.Invoke("Scheduler thumbnail: image element changed while loading: " + ex.Message.Split('\n')[0]);
            }
            await Task.Delay(1250, ct);
        }
        throw new TimeoutException(sawImage
            ? "The thumbnail appeared but did not finish downloading. Retry Add Thumbnails to recover it."
            : "No generated image could be located after the exact thumbnail prompt. No other conversation was used.");
    }

    public const string ShortsSchedulerThumbnailThread = "https://chatgpt.com/c/6b209bc2-1314-83ec-8b58-966af0858d50";

    public static bool IsShortsSchedulerThumbnailThread(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) &&
        uri.Scheme == Uri.UriSchemeHttps &&
        string.Equals(uri.Host, "chatgpt.com", StringComparison.OrdinalIgnoreCase) &&
        string.Equals(uri.AbsolutePath.TrimEnd('/'), "/c/6b209bc2-1314-83ec-8b58-966af0858d50", StringComparison.Ordinal);

    public static string BuildShortsSchedulerThumbnailPrompt(string title)
    {
        if (string.IsNullOrWhiteSpace(title)) throw new ArgumentException("Video title is missing.");
        return "make me a shorts thumbnail for \"" + title.Trim() + "\"";
    }

    private static void RequireShortsSchedulerThumbnailThread(IPage page)
    {
        if (page.IsClosed || !IsShortsSchedulerThumbnailThread(page.Url))
            throw new InvalidOperationException("The designated thumbnail conversation is unavailable or changed. No other chat will be used. Sign in and open the exact supplied conversation.");
    }

    // This path never calls GetProjectPageAsync, RequestNewChat, or the
    // generic image prompt routing helpers. Every selected video uses the
    // same user-provided thread, with the literal requested prompt only.
    public async Task<string> GenerateShortsSchedulerThumbnailAsync(
        string title, ZeroVideoSettings settings, string destination, Action<string>? log, CancellationToken ct,
        bool recoverUnassigned = false)
    {
        var prompt = BuildShortsSchedulerThumbnailPrompt(title);
        await browser.EnsureStartedAsync(settings);
        var page = browser.Context.Pages.FirstOrDefault(p => !p.IsClosed && IsShortsSchedulerThumbnailThread(p.Url));
        if (page is null)
        {
            page = await browser.Context.NewPageAsync();
            await page.GotoAsync(ShortsSchedulerThumbnailThread, new() { WaitUntil = WaitUntilState.DOMContentLoaded, Timeout = 120000 });
        }
        RequireShortsSchedulerThumbnailThread(page);
        await page.BringToFrontAsync();
        var profile = await profiles.LoadAsync(settings.AutomationProfilePath);
        await ChatGptComposer.WaitForTextIdleAsync(page, profile.ChatGpt.PromptInputs, profile.ChatGpt.StopButtons, log, ct);
        RequireShortsSchedulerThumbnailThread(page);

        var users = page.Locator("[data-message-author-role='user']");
        var baselineCount = await users.CountAsync();
        var baselineIds = await users.EvaluateAllAsync<string[]>(
            "els => els.map(e=>e.getAttribute('data-message-id')||e.closest('[data-message-id]')?.getAttribute('data-message-id')||'').filter(Boolean)");
        var oldIds = baselineIds.ToHashSet(StringComparer.Ordinal);
        var assistantBaseline = await ChatGptImageResponseGuard.AssistantTurnCountAsync(page);
        var oldImageSources = (await page.Locator("img").EvaluateAllAsync<string[]>(
            "els => [...new Set(els.flatMap(e=>[e.currentSrc,e.src]).filter(Boolean))]")).ToHashSet(StringComparer.Ordinal);

        // If a previous run generated the exact latest requested thumbnail
        // but failed to save it, recover it instead of paying for a new image.
        // Replacement of an already assigned thumbnail still generates anew.
        var recovery = recoverUnassigned
            ? await FindSchedulerThumbnailCandidateAsync(page, prompt, baselineCount, oldIds, true)
            : null;
        var recovering = recovery is not null;
        if (recovering)
            log?.Invoke("Scheduler thumbnail: recovering the completed image from the latest matching prompt.");
        else
            await SendSchedulerThumbnailPromptAsync(page, prompt, profile.ChatGpt.PromptInputs,
                profile.ChatGpt.SendButtons, profile.ChatGpt.StopButtons, baselineCount, oldIds,
                () => RequireShortsSchedulerThumbnailThread(page), log, ct);

        var deadline = DateTime.UtcNow.AddMinutes(10);
        string? lastSource = null;
        var stable = 0;
        var sawImage = false;
        var saveAttempts = 0;
        var reportedWaiting = false;
        while (DateTime.UtcNow < deadline)
        {
            ct.ThrowIfCancellationRequested();
            RequireShortsSchedulerThumbnailThread(page);
            try
            {
                var candidate = await FindSchedulerThumbnailCandidateAsync(page, prompt, baselineCount, oldIds, recovering, oldImageSources);
                if (candidate is not null)
                {
                    var source = await candidate.EvaluateAsync<string>("el => el.currentSrc || el.src || ''");
                    if (!string.IsNullOrWhiteSpace(source))
                    {
                        if (!sawImage)
                            log?.Invoke("Scheduler thumbnail: generated image detected; waiting for it to settle before downloading.");
                        sawImage = true;
                        stable = string.Equals(source, lastSource, StringComparison.Ordinal) ? stable + 1 : 1;
                        lastSource = source;
                        // Use a narrow stop control check instead of a broad
                        // aria-label*=Stop selector that can match image UI.
                        var busy = await AnyVisibleAsync(page, new[] {
                            "[data-testid='stop-button']", "button[aria-label='Stop generating' i]",
                            "button[aria-label='Stop response' i]", "button[aria-label='Stop streaming' i]"
                        });
                        if (!busy && stable >= 2)
                        {
                            RequireShortsSchedulerThumbnailThread(page);
                            log?.Invoke("Scheduler thumbnail: downloading the generated image (attempt " + (++saveAttempts) + ").");
                            if (await ChatGptImageAssetSaver.TrySaveSchedulerThumbnailAsync(
                                page, candidate, destination, log, ct, allowScreenshot: saveAttempts >= 2,
                                requireThread: () => RequireShortsSchedulerThumbnailThread(page)))
                            {
                                RequireShortsSchedulerThumbnailThread(page);
                                log?.Invoke("Scheduler thumbnail: image downloaded and ready to assign.");
                                return destination;
                            }
                            if (saveAttempts >= 4)
                                throw new IOException("Thumbnail was generated, but its image could not be downloaded or saved. Retry Add Thumbnails to recover the same image.");
                        }
                    }
                }
                else
                {
                    stable = 0;
                    lastSource = null;
                    if (!reportedWaiting)
                    {
                        log?.Invoke("Scheduler thumbnail: waiting for the image in the matching reply, not older images in the conversation.");
                        reportedWaiting = true;
                    }
                    if (!recovering && await ChatGptImageResponseGuard.NewTurnContainsRefusalAsync(page, assistantBaseline))
                        throw new ChatGptImageRefusedException("The designated thumbnail conversation declined this image.");
                }
            }
            catch (PlaywrightException ex)
            {
                log?.Invoke("Scheduler thumbnail: image element changed while loading: " + ex.Message.Split('\n')[0]);
            }
            await Task.Delay(1250, ct);
        }
        throw new TimeoutException(sawImage
            ? "The thumbnail appeared but did not finish downloading. Retry Add Thumbnails to recover it."
            : "No generated image could be located after the exact thumbnail prompt. No other conversation was used.");
    }

    // Generated image blocks can be siblings of the assistant text wrapper,
    // not descendants of [data-message-author-role=assistant]. Bind the
    // image to the latest exact user prompt using DOM order and turn
    // boundaries, then choose the largest loaded image in that reply.
    internal static async Task<ILocator?> FindSchedulerThumbnailCandidateAsync(IPage page, string prompt,
        int baselineCount, HashSet<string> oldIds, bool allowLatestExisting = false, HashSet<string>? oldImageSources = null)
    {
        // Include generated-image portals outside main/article as well.
        var images = page.Locator("img");
        var index = await images.EvaluateAllAsync<int>(
            """
            (images, args) => {
                const norm=s=>(s||'').replace(/[\u200b\u200e\u200f]/g,'').replace(/[“”]/g,'"').replace(/\s+/g,' ').trim();
                const matches=e=>[e.innerText,e.textContent].some(t=>norm(t)===norm(args.prompt));
                const visible=e=>{const r=e.getBoundingClientRect(),s=getComputedStyle(e);return r.width>0&&r.height>0&&s.visibility!=='hidden'&&s.display!=='none';};
                const primary="[data-message-author-role='user']";
                const userSelector=document.querySelector(primary)?primary:"[data-role='user'],[data-testid='user-message'],[data-testid='conversation-turn-user'],[data-turn='user']";
                const users=[...document.querySelectorAll(userSelector)].filter(u=>!u.parentElement?.closest(userSelector));
                let latest=users.at(-1);
                let anchor=latest&&(matches(latest)?latest:[...latest.querySelectorAll('p,div,span')].find(matches));
                // Some versions put copy/edit labels in the user wrapper or
                // omit its author-role attribute. Match the exact visible
                // prompt bubble rather than the surrounding toolbar text.
                if(!anchor){
                    const exact=[...document.querySelectorAll('main p,main div,main span,article p,article div,article span')]
                        .filter(e=>visible(e)&&matches(e)&&!e.closest('form,aside,nav,[contenteditable=true],#prompt-textarea,[data-message-author-role="assistant"]'))
                        .filter(e=>![...e.children].some(matches));
                    const found=exact.at(-1);
                    if(found&&(!latest||latest.contains(found)||
                        (latest.compareDocumentPosition(found)&Node.DOCUMENT_POSITION_FOLLOWING))){
                        anchor=found;
                        latest=found.closest(userSelector)||found;
                    }
                }
                if(!anchor||!latest)return -1;
                const id=latest.getAttribute('data-message-id')||latest.closest('[data-message-id]')?.getAttribute('data-message-id')||'';
                const isNew=(id&&!args.oldIds.includes(id))||users.length>args.baselineCount;
                // For DOMs without recognizable message IDs, the pre-send
                // image baseline plus an exact prompt anchor is mandatory.
                if(!args.allowLatestExisting&&!isNew&&!args.hasImageBaseline)return -1;
                const userTurn=anchor.closest("article,[data-testid^='conversation-turn-'],[data-turn='user']")||latest;
                let best=-1,area=0;
                for(let i=0;i<images.length;i++){
                    const img=images[i], rect=img.getBoundingClientRect(), style=getComputedStyle(img);
                    if(!img.complete||!img.naturalWidth||!img.naturalHeight||rect.width<100||rect.height<60||
                        style.visibility==='hidden'||style.display==='none')continue;
                    if(img.closest(userSelector)||userTurn.contains(img))continue;
                    if(!(userTurn.compareDocumentPosition(img)&Node.DOCUMENT_POSITION_FOLLOWING))continue;
                    // Exclude composer/sidebar/avatar icons and tiny assets.
                    if(img.closest('form,aside,nav,[contenteditable=true],#prompt-textarea')||
                       img.naturalWidth<320||img.naturalHeight<180)continue;
                    const src=img.currentSrc||img.src||'';
                    if(!src)continue;
                    if(!args.allowLatestExisting&&args.oldImageSources.includes(src))continue;
                    if(!args.allowLatestExisting&&!isNew&&!args.hasImageBaseline)continue;
                    const size=img.naturalWidth*img.naturalHeight;
                    if(size>area){area=size;best=i;}
                }
                return best;
            }
            """, new { prompt, baselineCount, oldIds = oldIds.ToArray(), allowLatestExisting,
                hasImageBaseline = oldImageSources is not null, oldImageSources = oldImageSources?.ToArray() ?? Array.Empty<string>() });
        return index >= 0 ? images.Nth(index) : null;
    }

    // A separate exact-text handoff: no JSON request marker, image routing
    // canvas or new-chat behavior. Confirm that React actually accepted Send.
    internal static async Task SendSchedulerThumbnailPromptAsync(IPage page, string prompt,
        IEnumerable<string> configuredInputs, IEnumerable<string> configuredSend,
        IEnumerable<string> configuredStops, int baselineCount, HashSet<string> oldIds,
        Action requireThread, Action<string>? log, CancellationToken ct)
    {
        var inputs = new[] { "#prompt-textarea", "textarea[data-testid='prompt-textarea']" }
            .Concat(configuredInputs).Where(x => !string.IsNullOrWhiteSpace(x)).Distinct().ToArray();
        var buttons = new[] { "[data-testid='send-button']", "button[aria-label='Send prompt' i]",
            "button[aria-label='Send message' i]", "button[aria-label='Send' i]" }
            .Concat(configuredSend).Where(x => !string.IsNullOrWhiteSpace(x)).Distinct().ToArray();
        var stops = new[] { "[data-testid='stop-button']", "button[aria-label='Stop generating' i]",
            "button[aria-label='Stop response' i]" }.Concat(configuredStops).Distinct().ToArray();
        async Task<ILocator?> FindEditorAsync()
        {
            foreach (var css in inputs)
            {
                var matches = page.Locator(css);
                for (var i = 0; i < await matches.CountAsync(); i++)
                {
                    var candidate = matches.Nth(i);
                    if (await candidate.IsVisibleAsync() && await candidate.IsEditableAsync()) return candidate;
                }
            }
            return null;
        }
        static async Task<string> ReadDraftAsync(ILocator editor) =>
            (await editor.EvaluateAsync<string>("el => typeof el.value==='string'?el.value:(el.innerText||el.textContent||'')")).Trim();
        async Task<bool> HasNewUserTurnAsync()
        {
            var turns = page.Locator("[data-message-author-role='user']");
            var count = await turns.CountAsync();
            for (var i = 0; i < count; i++)
            {
                var turn = turns.Nth(i);
                var id = await turn.EvaluateAsync<string>("e=>e.getAttribute('data-message-id')||e.closest('[data-message-id]')?.getAttribute('data-message-id')||''");
                if ((id.Length > 0 && !oldIds.Contains(id) || i >= baselineCount) &&
                    string.Equals((await turn.InnerTextAsync()).Trim(), prompt, StringComparison.Ordinal)) return true;
            }
            return false;
        }
        requireThread();
        await ChatGptComposer.WaitForTextIdleAsync(page, inputs, stops, log, ct);
        var editor = await FindEditorAsync() ?? throw new InvalidOperationException("The designated conversation's prompt box was not found.");
        var draft = await ReadDraftAsync(editor);
        if (draft.Length > 0 && !string.Equals(draft, prompt, StringComparison.Ordinal))
            throw new InvalidOperationException("The designated thumbnail conversation contains a different unsent draft. Clear it before Add Thumbnails.");
        requireThread();
        if (draft.Length == 0)
        {
            // Real keyboard insertion updates ProseMirror's state reliably,
            // whereas a DOM-only fill can leave the Send arrow disabled.
            await editor.ClickAsync(new() { Timeout = 10000 });
            await page.Keyboard.InsertTextAsync(prompt);
        }
        for (var poll = 0; poll < 20; poll++)
        {
            ct.ThrowIfCancellationRequested();
            requireThread();
            if (await HasNewUserTurnAsync() || await AnyVisibleAsync(page, stops)) return;
            editor = await FindEditorAsync();
            if (editor is not null && string.Equals(await ReadDraftAsync(editor), prompt, StringComparison.Ordinal)) break;
            if (poll == 19) throw new InvalidOperationException("ChatGPT did not retain the exact thumbnail prompt in its live composer.");
            await Task.Delay(250, ct);
        }
        var attempts = 0;
        var nextClick = DateTime.UtcNow;
        var deadline = DateTime.UtcNow.AddSeconds(75);
        var emptySamples = 0;
        while (DateTime.UtcNow < deadline)
        {
            ct.ThrowIfCancellationRequested();
            requireThread();
            if (await HasNewUserTurnAsync() || await AnyVisibleAsync(page, stops))
            {
                log?.Invoke("Scheduler thumbnail: prompt accepted; waiting for its new image.");
                return;
            }
            editor = await FindEditorAsync();
            if (editor is null) { await Task.Delay(350, ct); continue; }
            draft = await ReadDraftAsync(editor);
            if (draft.Length == 0)
            {
                // A cleared draft after a Send click is a handoff. Never
                // reinsert it or click again while the response is loading.
                if (attempts > 0 && ++emptySamples >= 3) return;
                await Task.Delay(350, ct);
                continue;
            }
            emptySamples = 0;
            if (!string.Equals(draft, prompt, StringComparison.Ordinal))
                throw new InvalidOperationException("The live thumbnail draft changed; no additional Send click attempted.");
            if (DateTime.UtcNow >= nextClick && attempts < 4)
            {
                ILocator? send = null;
                foreach (var css in buttons)
                {
                    var candidates = page.Locator(css);
                    for (var i = 0; i < await candidates.CountAsync(); i++)
                    {
                        var candidate = candidates.Nth(i);
                        if (!await candidate.IsVisibleAsync() || !await candidate.IsEnabledAsync() ||
                            string.Equals(await candidate.GetAttributeAsync("aria-disabled"), "true", StringComparison.OrdinalIgnoreCase)) continue;
                        var testId = await candidate.GetAttributeAsync("data-testid") ?? "";
                        var label = await candidate.GetAttributeAsync("aria-label") ?? "";
                        if (testId == "send-button" || label.Equals("Send", StringComparison.OrdinalIgnoreCase) ||
                            label.Equals("Send prompt", StringComparison.OrdinalIgnoreCase) ||
                            label.Equals("Send message", StringComparison.OrdinalIgnoreCase))
                        { send = candidate; break; }
                    }
                    if (send is not null) break;
                }
                requireThread();
                if (await HasNewUserTurnAsync() || await AnyVisibleAsync(page, stops)) return;
                if (!string.Equals(await ReadDraftAsync(editor), prompt, StringComparison.Ordinal)) continue;
                if (send is not null)
                {
                    attempts++;
                    nextClick = DateTime.UtcNow.AddSeconds(4);
                    try { await send.ClickAsync(new() { Timeout = 3000 }); }
                    catch (PlaywrightException ex) { log?.Invoke("Scheduler thumbnail: Send control changed: " + ex.Message.Split('\n')[0]); }
                    log?.Invoke("Scheduler thumbnail: Send attempt " + attempts + "; checking whether ChatGPT accepted the exact prompt.");
                }
                else if (attempts == 0 && deadline - DateTime.UtcNow < TimeSpan.FromSeconds(55))
                {
                    // If the send arrow cannot be located but the verified
                    // composer is ready, Enter is the normal keyboard action.
                    attempts++;
                    nextClick = DateTime.UtcNow.AddSeconds(4);
                    await editor.PressAsync("Enter", new() { Timeout = 5000 });
                    log?.Invoke("Scheduler thumbnail: used Enter in the exact prompt composer.");
                }
            }
            if (attempts >= 4 && DateTime.UtcNow >= nextClick) break;
            await Task.Delay(350, ct);
        }
        throw new TimeoutException("ChatGPT did not accept the thumbnail prompt. The exact draft was retained; no other conversation was used.");
    }

    public async Task<VideoProject> GenerateOutlineAsync(VideoProject seed, ZeroVideoSettings settings, string prompt, Action<string>? log = null, CancellationToken ct = default)
    {
        for (var attempt = 1; attempt <= 2; attempt++)
        {
            var raw = await GenerateTextAsync(seed, settings, prompt, log, ct);
            try
            {
                var project = ParseOutline(raw, seed);
                log?.Invoke($"Outline received: {project.Chapters.Count} chapters.");
                return project;
            }
            catch (Exception ex) when (attempt == 1)
            {
                log?.Invoke($"Outline JSON was invalid ({ex.Message}). Retrying in the same project chat.");
                prompt += "\nIMPORTANT: Your previous response could not be parsed. Return one complete valid JSON object inside a fenced json code block, with no text outside the block.";
            }
        }
        throw new InvalidDataException("ChatGPT did not return a valid outline after two attempts.");
    }

    public async Task<ProjectChapter> GenerateChapterAsync(VideoProject project, ProjectChapter metadata, ZeroVideoSettings settings, string prompt, Action<string>? log = null, CancellationToken ct = default)
    {
        for (var attempt = 1; attempt <= 2; attempt++)
        {
            var raw = await GenerateTextAsync(project, settings, prompt, log, ct);
            try
            {
                var json = ExtractJson(raw);
                var chapter = JsonSerializer.Deserialize<ProjectChapter>(json, new JsonSerializerOptions { PropertyNameCaseInsensitive = true }) ?? throw new InvalidDataException("Chapter JSON was empty.");
                if (chapter.Scenes.Count == 0) throw new InvalidDataException("Chapter has no scenes.");
                chapter.Number = metadata.Number;
                chapter.Title = string.IsNullOrWhiteSpace(chapter.Title) ? metadata.Title : chapter.Title;
                chapter.Purpose = string.IsNullOrWhiteSpace(chapter.Purpose) ? metadata.Purpose : chapter.Purpose;
                chapter.TargetSeconds = chapter.TargetSeconds <= 0 ? metadata.TargetSeconds : chapter.TargetSeconds;
                chapter.Narration = string.Join(" ", chapter.Scenes.Select(s => s.Narration.Trim()).Where(s => s.Length > 0));
                if (string.IsNullOrWhiteSpace(chapter.Narration)) throw new InvalidDataException("Chapter narration was empty.");
                log?.Invoke($"Chapter {chapter.Number}: {chapter.Scenes.Count} scenes / {chapter.Narration.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length} words.");
                return chapter;
            }
            catch (Exception ex) when (attempt == 1)
            {
                log?.Invoke($"Chapter {metadata.Number} JSON was invalid ({ex.Message}). Retrying in the same project chat.");
                prompt += "\nIMPORTANT: Your previous response could not be parsed. Return one complete valid JSON object inside a fenced json code block, with all scenes included and no text outside the block.";
            }
        }
        throw new InvalidDataException($"ChatGPT did not return valid JSON for chapter {metadata.Number} after two attempts.");
    }

    public async Task<string> GenerateSceneImageAsync(VideoProject project, ProjectChapter chapter, ProjectScene scene, ZeroVideoSettings settings, Action<string>? log = null, CancellationToken ct = default)
    {
        var profile = await profiles.LoadAsync(settings.AutomationProfilePath);
        var page = await GetProjectPageAsync(project, settings, log, ct);
        var baseline = await CaptureImageBaselineAsync(page, profile.ChatGpt.GeneratedImages);
        var ratioWords = project.AspectRatio == "9:16" ? "vertical 9:16" : "widescreen 16:9";
        var styleRules = VisualStylePresets.GetPrompt(project.Style);
        var sceneIndex = chapter.Scenes.FindIndex(s => ReferenceEquals(s, scene) || s.Number == scene.Number);
        var previousNarration = sceneIndex > 0 ? chapter.Scenes[sceneIndex - 1].Narration : "none — this is the first scene in the chapter";
        var nextNarration = sceneIndex >= 0 && sceneIndex + 1 < chapter.Scenes.Count ? chapter.Scenes[sceneIndex + 1].Narration : "none — this is the final scene in the chapter";
        var prompt = $"""
Create ONE original {ratioWords} still image for this exact video scene.
VIDEO TITLE: {project.Title}
VIDEO TOPIC: {project.Topic}
CHAPTER: {chapter.Number}. {chapter.Title}
CHAPTER PURPOSE: {chapter.Purpose}
SCENE ROLE: {scene.Role}
CURRENT SCENE NARRATION: {scene.Narration}
PLANNED VISUAL DIRECTION: {scene.ImagePrompt}
SEARCH/REFERENCE IDEA: {scene.VisualQuery}
PREVIOUS SCENE NARRATION: {previousNarration}
NEXT SCENE NARRATION: {nextNarration}
VIDEO STYLE: {project.Style}
STYLE RULES: {styleRules}

VISUAL RELEVANCE RULES:
- The CURRENT SCENE NARRATION is the source of truth. The image must directly illustrate what is being said in this scene, not merely the overall theme of the video.
- Make the concrete subject, action, location, object, clue, document, vehicle, person, institution, or event named in the current narration the primary visual focus whenever visually appropriate.
- Use the previous and next scene only for continuity. Do not replace the current scene with a generic transition image.
- Prefer concrete explanatory imagery over generic symbolism. Do NOT default to random puzzle pieces, question marks, anonymous investigators, generic evidence boards, random mountains, or unrelated silhouettes unless the current narration specifically calls for them.
- If the narration is abstract, build the metaphor from topic-specific objects already established in this video so the frame still unmistakably belongs to this story.
- Preserve recurring subjects, props, clothing, locations, shapes, and era across adjacent scenes unless the narration intentionally changes them.
- If PLANNED VISUAL DIRECTION conflicts with CURRENT SCENE NARRATION, follow the narration and correct the visual.

QUALITY REQUIREMENTS:
- Generate the actual finished artwork at high resolution suitable for a 1080p YouTube video.
- Fill the composition cleanly for {ratioWords}; do not create a screenshot, browser mockup, framed webpage, UI panel, or image-within-an-interface.
- One single image only; no multi-panel layout.
- No captions, no readable text, no logos, no watermark, and no UI.
- Keep the subject and era accurate to the scene.
- Do not add unrelated people or objects.
- Follow the STYLE RULES exactly and keep the visual style consistent with the project.
- If this is Stickman explainer, ALL people and characters must be stickmen; realistic humans are forbidden.
- If this is Cartoon, Hand-drawn, or Whiteboard explainer, do not drift into photorealistic human imagery.
""";

        await ChatGptComposer.EnterPromptAsync(page, profile.ChatGpt.PromptInputs, prompt, ct);
        await ChatGptComposer.SendAsync(page, profile.ChatGpt.SendButtons, ct);
        log?.Invoke($"Scene {chapter.Number}.{scene.Number}: waiting for a scene-specific ChatGPT visual...");

        var destination = ProjectMedia.GeneratedImagePath(project, chapter, scene);
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        await WaitForGeneratedImageAndSaveAsync(
            page,
            profile.ChatGpt.GeneratedImages,
            profile.ChatGpt.StopButtons,
            baseline,
            destination,
            $"Scene {chapter.Number}.{scene.Number}",
            log,
            ct);

        RememberConversation(project, page);
        scene.MediaPath = destination;
        log?.Invoke($"Scene {chapter.Number}.{scene.Number}: full-resolution visual saved.");
        return destination;
    }

    /// <summary>
    /// Generate one contextual documentary illustration for a missing or
    /// visually generic stock shot. It is not archival footage or a real
    /// photograph. Uses the already-proven browser image saving pipeline.
    /// </summary>
    public async Task<string> GenerateYouTubeFlowIllustrationAsync(
        VideoProject project, PixabayFootageScene scene,
        ZeroVideoSettings settings, string destination,
        Action<string>? log = null, CancellationToken ct = default)
    {
        if (scene.SceneNumber < 1 || string.IsNullOrWhiteSpace(scene.NarrationExcerpt) ||
            string.IsNullOrWhiteSpace(scene.SearchQuery))
            throw new ArgumentException("Storyboard scene is missing required context.");
        if (File.Exists(destination) && new FileInfo(destination).Length >= 24 * 1024)
        {
            log?.Invoke($"ChatGPT: reusing previously saved illustration for scene {scene.SceneNumber}.");
            return destination;
        }

        var profile = await profiles.LoadAsync(settings.AutomationProfilePath);
        var page = await GetProjectPageAsync(project, settings, log, ct);
        var baseline = await CaptureImageBaselineAsync(
            page, profile.ChatGpt.GeneratedImages);
        var prompt = YouTubeFlowVisualPromptService.BuildScenePrompt(
            project.Title, scene, project.AspectRatio == "9:16" ? "9:16" : "16:9");
        var responseBaseline = await ChatGptImageResponseGuard.AssistantTurnCountAsync(page);
        await ChatGptComposer.EnterPromptAsync(
            page, profile.ChatGpt.PromptInputs, prompt, ct);
        await ChatGptComposer.SendAsync(page, profile.ChatGpt.SendButtons, ct);
        log?.Invoke($"ChatGPT: generating scene {scene.SceneNumber} original documentary illustration...");
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        try
        {
            await WaitForGeneratedImageAndSaveAsync(
                page, profile.ChatGpt.GeneratedImages,
                profile.ChatGpt.StopButtons, baseline, destination,
                $"YouTube Flow illustration scene {scene.SceneNumber}", log, ct,
                responseBaseline, TimeSpan.FromSeconds(150));
            if (!File.Exists(destination) || new FileInfo(destination).Length < 24 * 1024)
                throw new InvalidDataException("ChatGPT scene illustration was not saved at usable resolution.");
            RememberConversation(project, page);
            return destination;
        }
        catch
        {
            try { if (File.Exists(destination)) File.Delete(destination); }
            catch (IOException) { }
            throw;
        }
    }

    public async Task<string> GenerateYouTubeFlowThumbnailAsync(
        VideoProject project, string narration, string style, string headline,
        ZeroVideoSettings settings, string destination,
        Action<string>? log = null, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(project.Title) ||
            string.IsNullOrWhiteSpace(narration))
            throw new InvalidOperationException("Enter a YouTube title and script before generating a thumbnail.");
        var profile = await profiles.LoadAsync(settings.AutomationProfilePath);
        var page = await GetProjectPageAsync(project, settings, log, ct);
        var baseline = await CaptureImageBaselineAsync(page, profile.ChatGpt.GeneratedImages);
        var prompt = YouTubeFlowVisualPromptService.BuildThumbnailPrompt(
            project.Title, narration, style, headline);
        var responseBaseline = await ChatGptImageResponseGuard.AssistantTurnCountAsync(page);
        await ChatGptComposer.EnterPromptAsync(page, profile.ChatGpt.PromptInputs, prompt, ct);
        await ChatGptComposer.SendAsync(page, profile.ChatGpt.SendButtons, ct);
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        await WaitForGeneratedImageAndSaveAsync(
            page, profile.ChatGpt.GeneratedImages, profile.ChatGpt.StopButtons,
            baseline, destination, "YouTube Flow thumbnail", log, ct,
            responseBaseline, TimeSpan.FromSeconds(150));
        if (!File.Exists(destination) || new FileInfo(destination).Length < 24 * 1024)
            throw new InvalidDataException("ChatGPT did not save a usable thumbnail image.");
        RememberConversation(project, page);
        return destination;
    }

    /// <summary>
    /// Generate ONE isolated, clearly labeled AI-approximate portrait in the
    /// user's existing ChatGPT automation chat. Capture the actual original
    /// PNG via the same proven image saver used for scene images; no webpage
    /// screenshot, silent web photo scraping or fabricated celebrity photo.
    /// </summary>
    public async Task<string> GenerateIdentityReferenceAsync(
        VideoProject project, string personName, int variation,
        ZeroVideoSettings settings, Action<string>? log,
        CancellationToken ct, string? outputDirectory = null)
    {
        if (string.IsNullOrWhiteSpace(personName) || personName.Length > 90 ||
            variation is < 1 or > 3)
            throw new ArgumentOutOfRangeException(nameof(personName));
        var profile = await profiles.LoadAsync(settings.AutomationProfilePath);
        var page = await GetProjectPageAsync(project, settings, log, ct);
        var baseline = await CaptureImageBaselineAsync(
            page, profile.ChatGpt.GeneratedImages);
        var styleRules = VisualStylePresets.GetPrompt(project.Style);
        var angle = variation % 2 == 1
            ? "straight-on frontal head-and-shoulders, neutral expression"
            : "natural three-quarter head-and-shoulders, neutral expression";
        var prompt = $"""
Create EXACTLY ONE brand-new SQUARE 1:1 portrait illustration.
SUBJECT: {personName}
PROJECT VISUAL STYLE: {project.Style}
STYLE RULES: {styleRules}
COMPOSITION: {angle}.

This is a local ZeroVideo AI-generated identity *guide*, NOT a verified
historical photograph or a claim that the face exactly matches the subject.
Depict a respectful, recognizable stylized likeness of the named real adult
public figure using your available visual knowledge. Do not invent props or
historical facts. If likeness is uncertain, preserve the broad defining
features without pretending you verified a real photograph.

IMPORTANT: isolate a SINGLE face, hair and upper shoulders. Center them
with adequate headroom, high-detail eyes, face, hairline and facial hair.
Use a plain mid-gray backdrop with no scenery, no full-body action, no
dramatic colored rim lights, no text, no logos, no captions, no composites.
One portrait only, not two poses in the same frame, not a screenshot.
The portrait must retain the selected comic/digital-illustration style.
This is a REFERENCE ONLY and must not copy a film still or specific
copyrighted photograph.
""";
        await ChatGptComposer.EnterPromptAsync(
            page, profile.ChatGpt.PromptInputs, prompt, ct);
        await ChatGptComposer.SendAsync(
            page, profile.ChatGpt.SendButtons, ct);
        log?.Invoke($"ChatGPT: generating {personName} approximate identity guide "+
            $"{variation} ({project.Style}); waiting for original image...");
        var folder = outputDirectory ??
            RealPersonIdentityService.ReferenceFolder(project);
        Directory.CreateDirectory(folder);
        var slug = System.Text.RegularExpressions.Regex.Replace(
            personName.Trim(), "[^A-Za-z0-9_-]", "_");
        var destination = Path.Combine(folder,
            "AI-APPROXIMATE-" + slug + "-v" + variation + "-" +
            Guid.NewGuid().ToString("N")[..8] + ".png");
        try
        {
            await WaitForGeneratedImageAndSaveAsync(
                page, profile.ChatGpt.GeneratedImages,
                profile.ChatGpt.StopButtons, baseline, destination,
                $"Identity reference {personName} #{variation}", log, ct);
            RememberConversation(project,page);
            log?.Invoke("ChatGPT: saved actual full-resolution generated "+
                "portrait: "+destination);
            return destination;
        }
        catch
        {
            // A failed/partial image must never be added to a profile.
            try { if (File.Exists(destination)) File.Delete(destination); }
            catch (IOException) { }
            throw;
        }
    }

    public async Task<string> GenerateVideoIdeasAsync(string niche, int count, ZeroVideoSettings settings, Action<string>? log = null, CancellationToken ct = default, string? additionalContext = null)
    {
        var history = new VideoIdeaHistory(AppPaths.DataDirectory);
        var recycle = settings.AllowRecycledIdeas;
        var accepted = new List<VideoIdeaHistory.Entry>();
        var project = new VideoProject { Title = $"Ideas: {niche}", Topic = niche };
        for (var attempt = 0; attempt < 4 && accepted.Count < count; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            var remaining = count - accepted.Count;
            var previous = recycle ? Array.Empty<VideoIdeaHistory.Entry>() : history.ForNiche(niche);
            var prompt = $"Generate exactly {remaining} distinct, factual and compelling video ideas for the niche: {niche}. " +
                "Use curiosity-driven YouTube/TikTok titles and specific opening hooks that deliver on the title. " +
                "Explore lesser-known documented examples, different entities, events, countries, eras and specific incidents. " +
                "Only choose topics you can support factually; do not invent facts, bans, censorship or guarantees of views. " +
                (recycle ? "Previously generated topics may be revisited, but every idea in this batch must have a distinct subject. " :
                "Do not recycle the same incident, episode, controversy or premise with a changed title or hook. ") +
                "Use the following ideas only as an EXCLUSION LIST, not as inspiration to rephrase. " +
                "Do not repeat their underlying subjects. If researching cartoons, distinguish actual bans from edits, withdrawals and rumors.\n" +
                JsonSerializer.Serialize(previous.Concat(accepted).Distinct().Select(x => new { x.Title, x.Hook })) +
                "\n" + (additionalContext ?? "") +
                "\nReturn ONLY one valid JSON object inside a fenced json code block, with no other commentary. " +
                "Required schema: {\"response_type\":\"zerovideo_ideas_v1\",\"niche\":\"the requested niche\",\"ideas\":[{\"title\":\"Specific video title\",\"hook\":\"Compelling opening hook\"}]}. " +
                $"The ideas array must contain exactly {remaining} entries. Every title and hook must be nonempty.";
            log?.Invoke($"Ideas: attempt {attempt + 1}, recycling {(recycle ? "allowed" : "disabled")}, excluding {previous.Count} historical and {accepted.Count} accepted batch topics.");
            var raw = await GenerateTextAsync(project, settings, prompt, log, ct);
            using var doc = JsonDocument.Parse(raw);
            var root = doc.RootElement;
            if (!root.TryGetProperty("response_type", out var type) || type.GetString() != "zerovideo_ideas_v1" ||
                !root.TryGetProperty("ideas", out var ideas) || ideas.ValueKind != JsonValueKind.Array)
                throw new InvalidDataException("Invalid video idea response.");
            foreach (var item in ideas.EnumerateArray())
            {
                if (accepted.Count >= count) break;
                if (item.ValueKind != JsonValueKind.Object ||
                    !item.TryGetProperty("title", out var t) || t.ValueKind != JsonValueKind.String ||
                    !item.TryGetProperty("hook", out var h) || h.ValueKind != JsonValueKind.String) continue;
                var title = t.GetString()?.Trim() ?? "";
                var hook = h.GetString()?.Trim() ?? "";
                if (title.Length == 0 || hook.Length == 0) continue;
                var entry = new VideoIdeaHistory.Entry(niche, title, hook);
                if (!history.CanAccept(entry,recycle,accepted)) { log?.Invoke("Rejected repeated topic: " + title); continue; }
                history.Add(entry);
                accepted.Add(entry);
            }
            history.Save();
        }
        if (accepted.Count == 0)
            throw new InvalidDataException("No eligible distinct factual topics were returned after four attempts. Try a narrower or different niche, or explicitly enable recycling.");
        if (accepted.Count < count)
            log?.Invoke($"Only {accepted.Count}/{count} distinct ideas passed the history filter; no duplicates were added.");
        return JsonSerializer.Serialize(new { response_type = "zerovideo_ideas_v1", niche,
            ideas = accepted.Select(x => new { title = x.Title, hook = x.Hook }) });
    }

    public Task OpenAsync(ZeroVideoSettings settings)
        => browser.OpenManualAsync(settings, settings.ChatGptUrl);

    public async Task<string> GenerateTextAsync(VideoProject project, ZeroVideoSettings settings, string prompt, Action<string>? log, CancellationToken ct)
    {
        var profile = await profiles.LoadAsync(settings.AutomationProfilePath);
        var page = await GetProjectPageAsync(project, settings, log, ct);

        var requestId = "ZV_" + Guid.NewGuid().ToString("N");
        var markedPrompt = prompt + ChatGptResponseRecovery.BuildStrictJsonInstruction(requestId);
        log?.Invoke("ChatGPT: waiting for the previous turn and live composer to become idle...");
        await ChatGptComposer.WaitForTextIdleAsync(page,profile.ChatGpt.PromptInputs,
            profile.ChatGpt.StopButtons,log,ct);

        // Record the assistant output BEFORE sending, so old chapter JSON
        // cannot be mistaken for the result of this request.
        var baselineCandidates = await ReadAssistantCandidatesAsync(page);
        var baselineCount = baselineCandidates.Length;
        var baseline = baselineCandidates.Select(ChatGptResponseRecovery.ExtractLastValidJsonObject)
            .LastOrDefault(value => value is not null) ?? "";
        var baselineAssistant = baselineCandidates.LastOrDefault() ?? "";
        // The latest ChatGPT UI sometimes has ZERO assistant-role/markdown
        // nodes. Its visible main text still contains the actual reply.
        var baselineMainText = await ReadMainConversationTextAsync(page);
        // Snapshot the old response BEFORE entering the new draft. This also
        // handles a composer that submits immediately during text entry.
        await ChatGptComposer.EnterTextPromptAsync(page,profile.ChatGpt.PromptInputs,
            profile.ChatGpt.StopButtons,markedPrompt,requestId,log,ct);
        await ChatGptComposer.SendTextAndConfirmAsync(page,profile.ChatGpt.PromptInputs,
            profile.ChatGpt.SendButtons,requestId,log,ct,profile.ChatGpt.StopButtons,
            async () => ChatGptResponseRecovery.FindJsonInCodeBlock(
                await ReadLatestJsonCodeBlockAsync(page,requestId),requestId) is not null ||
                ChatGptResponseRecovery.FindJsonForRequest(
                    await ReadMainConversationTextAsync(page),requestId) is not null,
            idleBeforePaste:true);
        log?.Invoke("ChatGPT: submission handed off; waiting for the finished response...");

        var response = await WaitForCompletedResponseAsync(
            page,
            profile.ChatGpt.AssistantMessages,
            profile.ChatGpt.StopButtons,
            baselineCount,
            baseline,
            baselineAssistant,
            baselineMainText,
            markedPrompt,
            requestId,
            log,
            ct);

        RememberConversation(project, page);
        var taggedJson = ChatGptResponseRecovery.FindJsonForRequest(response, requestId);
        if (taggedJson is not null)
        {
            await SaveVerifiedJsonAsync(project, requestId, taggedJson, log, ct);
            log?.Invoke("ChatGPT: exact request ID and JSON end marker verified.");
            response = taggedJson;
        }
        else
        {
            // Compatibility: do not discard a valid untagged reply. Existing
            // outline/chapter validators still decide whether it is usable.
            var plainJson = ChatGptResponseRecovery.ExtractLastValidJsonObject(response);
            if (plainJson is not null)
            {
                await SaveVerifiedJsonAsync(project, requestId, plainJson, log, ct);
                response = plainJson;
                log?.Invoke("ChatGPT: strict markers missing; validated JSON recovered.");
            }
        }
        log?.Invoke("ChatGPT: finished response detected.");
        return response;
    }

    private static async Task SaveVerifiedJsonAsync(
        VideoProject project, string requestId, string json,
        Action<string>? log, CancellationToken ct)
    {
        try
        {
            using var _ = JsonDocument.Parse(json);
            var root = !string.IsNullOrWhiteSpace(project.ProjectDirectory)
                ? project.ProjectDirectory
                : AppPaths.DataDirectory;
            var folder = Path.Combine(root, "chatgpt-json");
            Directory.CreateDirectory(folder);
            var destination = Path.Combine(folder, requestId + ".json");
            var temporary = destination + ".tmp";
            await File.WriteAllTextAsync(temporary, json, ct);
            File.Move(temporary, destination, overwrite: true);
            log?.Invoke("ChatGPT: verified JSON saved to " + destination);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            // A response is already valid; a disk permission failure must
            // not cause generation to repeat or lose the completed chapter.
            log?.Invoke("ChatGPT: could not save optional JSON copy: " + ex.Message);
        }
    }

    private async Task<IPage> GetProjectPageAsync(VideoProject project, ZeroVideoSettings settings, Action<string>? log, CancellationToken ct)
    {
        await browser.EnsureStartedAsync(settings);
        var page = await browser.GetOrCreatePageAsync("chatgpt.com");

        if (_newChatRequested)
        {
            _newChatRequested = false;
            project.ChatGptConversationUrl = null;
            log?.Invoke("ChatGPT: starting a new project chat. All following ChatGPT work will reuse it.");
            await page.GotoAsync(settings.ChatGptUrl, new() { WaitUntil = WaitUntilState.DOMContentLoaded, Timeout = 120000 });
        }
        else if (!string.IsNullOrWhiteSpace(project.ChatGptConversationUrl))
        {
            if (!UrlsMatch(page.Url, project.ChatGptConversationUrl))
            {
                log?.Invoke("ChatGPT: reopening the saved project chat.");
                await page.GotoAsync(project.ChatGptConversationUrl, new() { WaitUntil = WaitUntilState.DOMContentLoaded, Timeout = 120000 });
            }
            else
            {
                log?.Invoke("ChatGPT: continuing the same project chat.");
            }
        }
        else
        {
            if (page.Url.Contains("/c/", StringComparison.OrdinalIgnoreCase) ||
                !page.Url.Contains("chatgpt.com", StringComparison.OrdinalIgnoreCase))
            {
                await page.GotoAsync(settings.ChatGptUrl, new() { WaitUntil = WaitUntilState.DOMContentLoaded, Timeout = 120000 });
            }
            log?.Invoke("ChatGPT: creating the single chat for this project.");
        }

        ct.ThrowIfCancellationRequested();
        return page;
    }

    private static bool UrlsMatch(string current, string saved)
    {
        if (string.IsNullOrWhiteSpace(current) || string.IsNullOrWhiteSpace(saved)) return false;
        return string.Equals(current.TrimEnd('/'), saved.TrimEnd('/'), StringComparison.OrdinalIgnoreCase);
    }

    private static void RememberConversation(VideoProject project, IPage page)
    {
        var url = page.Url;
        if (url.Contains("chatgpt.com", StringComparison.OrdinalIgnoreCase) &&
            url.Contains("/c/", StringComparison.OrdinalIgnoreCase))
        {
            project.ChatGptConversationUrl = url;
        }
    }

    private static async Task<ImageBaseline> CaptureImageBaselineAsync(IPage page, IEnumerable<string> configuredSelectors)
    {
        var candidates = await GetLargeImageCandidatesAsync(page, configuredSelectors);
        return new ImageBaseline(
            candidates.Select(x => x.Fingerprint).ToHashSet(StringComparer.Ordinal),
            candidates.Count);
    }

    private static async Task WaitForGeneratedImageAndSaveAsync(
        IPage page,
        IEnumerable<string> configuredImageSelectors,
        IEnumerable<string> stopSelectors,
        ImageBaseline baseline,
        string destination,
        string sceneLabel,
        Action<string>? log,
        CancellationToken ct,
        int assistantTurnBaseline = -1,
        TimeSpan? maxWait = null)
    {
        var started = DateTime.UtcNow;
        var limit = maxWait ?? TimeSpan.FromMinutes(10);
        var sawGeneration = false;
        string? lastFingerprint = null;
        var stableSamples = 0;
        ImageCandidate? lastFresh = null;

        while (!ct.IsCancellationRequested && DateTime.UtcNow - started < limit)
        {
            ct.ThrowIfCancellationRequested();
            if (await ChatGptImageResponseGuard.NewTurnContainsRefusalAsync(
                    page, assistantTurnBaseline))
            {
                log?.Invoke($"{sceneLabel}: ChatGPT refused the requested image. " +
                    "Skipping this image and using the next permitted media source.");
                throw new ChatGptImageRefusedException(
                    "ChatGPT declined to create the image due to its image-content safeguards.");
            }
            var isGenerating = await AnyVisibleAsync(page, stopSelectors);
            sawGeneration |= isGenerating;
            var candidates = await GetLargeImageCandidatesAsync(page, configuredImageSelectors);

            var fresh = candidates
                .Where(x => !baseline.Fingerprints.Contains(x.Fingerprint))
                .OrderByDescending(x => x.Area)
                .FirstOrDefault();
            if (fresh is null && candidates.Count > baseline.CandidateCount)
                fresh = candidates.OrderByDescending(x => x.Area).FirstOrDefault();

            if (fresh is not null)
            {
                lastFresh = fresh;
                if (string.Equals(lastFingerprint, fresh.Fingerprint, StringComparison.Ordinal))
                    stableSamples++;
                else
                {
                    lastFingerprint = fresh.Fingerprint;
                    stableSamples = 0;
                }

                if (!isGenerating && stableSamples >= 1)
                {
                    if (await TrySaveImageCandidateAsync(fresh, destination, sceneLabel, log))
                    {
                        log?.Invoke($"{sceneLabel}: full-resolution generated image detected and saved.");
                        return;
                    }
                    stableSamples = 0;
                }
            }

            if (sawGeneration && !isGenerating)
            {
                await Task.Delay(900, ct);
                var finalCandidates = await GetLargeImageCandidatesAsync(page, configuredImageSelectors);
                var finalFresh = finalCandidates
                    .Where(x => !baseline.Fingerprints.Contains(x.Fingerprint))
                    .OrderByDescending(x => x.Area)
                    .FirstOrDefault();
                if (finalFresh is null && finalCandidates.Count > baseline.CandidateCount)
                    finalFresh = finalCandidates.OrderByDescending(x => x.Area).FirstOrDefault();

                if (finalFresh is not null && await TrySaveImageCandidateAsync(finalFresh, destination, sceneLabel, log))
                {
                    log?.Invoke($"{sceneLabel}: image generation finished; saved the original full-resolution visual.");
                    return;
                }
            }

            await Task.Delay(1200, ct);
        }

        ct.ThrowIfCancellationRequested();
        if (await ChatGptImageResponseGuard.NewTurnContainsRefusalAsync(page, assistantTurnBaseline))
            throw new ChatGptImageRefusedException(
                "ChatGPT declined to create the requested image.");
        if (lastFresh is not null && await TrySaveImageCandidateAsync(lastFresh, destination, sceneLabel, log))
        {
            log?.Invoke($"{sceneLabel}: generation controls were inconclusive, but the original full-resolution image asset was available and saved.");
            return;
        }

        throw new TimeoutException(
            $"ChatGPT did not deliver a usable image within {Math.Ceiling(limit.TotalSeconds)} seconds. " +
            "Continuing to the next media source instead of waiting indefinitely.");
    }

    private static async Task<List<ImageCandidate>> GetLargeImageCandidatesAsync(IPage page, IEnumerable<string> configuredSelectors)
    {
        var selectors = new[]
        {
            "main img",
            "main figure img",
            "main article img",
            "main [data-testid^='conversation-turn-'] img",
            "[data-message-author-role='assistant'] img"
        }
        .Concat(configuredSelectors)
        .Where(s => !string.IsNullOrWhiteSpace(s))
        .Distinct()
        .ToList();

        var result = new List<ImageCandidate>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        foreach (var selector in selectors)
        {
            try
            {
                var items = page.Locator(selector);
                var count = await items.CountAsync();
                for (var i = 0; i < count; i++)
                {
                    try
                    {
                        var item = items.Nth(i);
                        if (!await item.IsVisibleAsync()) continue;
                        var box = await item.BoundingBoxAsync();
                        if (box is null || box.Width < 180 || box.Height < 120 || box.Width * box.Height < 30000) continue;

                        var naturalWidth = await item.EvaluateAsync<int>("el => el.naturalWidth || 0");
                        var naturalHeight = await item.EvaluateAsync<int>("el => el.naturalHeight || 0");
                        if (naturalWidth < 256 || naturalHeight < 128) continue;

                        var src = await item.EvaluateAsync<string>("el => el.currentSrc || el.src || ''");
                        var alt = await item.GetAttributeAsync("alt") ?? "";
                        var sourceKey = src.Length > 320
                            ? $"{src.Length}:{src.GetHashCode(StringComparison.Ordinal)}"
                            : src;
                        var fingerprint = !string.IsNullOrWhiteSpace(sourceKey)
                            ? $"src:{sourceKey}|alt:{alt}|native:{naturalWidth}x{naturalHeight}"
                            : $"nosrc:{alt}|{naturalWidth}x{naturalHeight}|{i}";

                        if (!seen.Add(fingerprint)) continue;
                        result.Add(new ImageCandidate(item, fingerprint, (double)naturalWidth * naturalHeight));
                    }
                    catch
                    {
                        // ChatGPT may replace image nodes while generation finishes.
                    }
                }
            }
            catch
            {
                // Continue with the other selectors when ChatGPT changes one DOM path.
            }
        }

        return result;
    }

    private static Task<bool> TrySaveImageCandidateAsync(ImageCandidate candidate, string destination, string sceneLabel, Action<string>? log)
        => ChatGptImageAssetSaver.TrySaveFullResolutionPngAsync(candidate.Locator, destination, sceneLabel, log);

    private static async Task<string> WaitForCompletedResponseAsync(
        IPage page,
        IEnumerable<string> configuredResponseSelectors,
        IEnumerable<string> stopSelectors,
        int baselineCount,
        string baseline,
        string baselineAssistant,
        string baselineMainText,
        string sentPrompt,
        string requestId,
        Action<string>? log,
        CancellationToken ct)
    {
        string lastJson = "", lastRaw = "";
        var reportedPlainTextFallback = false;
        int stableJson = 0, stableRaw = 0;
        var started = DateTime.UtcNow;
        var lastHeartbeat = started;
        var lastVisibleMainText = "";
        var unchangedMainSince = started;

        while (!ct.IsCancellationRequested && DateTime.UtcNow - started < TimeSpan.FromMinutes(12))
        {
            ct.ThrowIfCancellationRequested();
            var generating = await AnyVisibleAsync(page, stopSelectors);
            var candidates = await ReadAssistantCandidatesAsync(page);
            var visibleMain = await ReadMainConversationTextAsync(page);
            var codeBlock = await ReadLatestJsonCodeBlockAsync(page, requestId);
            if (!string.Equals(visibleMain, lastVisibleMainText, StringComparison.Ordinal))
            {
                lastVisibleMainText = visibleMain;
                unchangedMainSince = DateTime.UtcNow;
            }
            // Prefer the actual visible Copy-code-block contents. The request
            // ID is unique, so older code blocks cannot be mistaken for it.
            var freshJson = ChatGptResponseRecovery.FindJsonInCodeBlock(
                codeBlock, requestId)
                ?? ChatGptResponseRecovery.FindJsonForRequest(visibleMain, requestId);
            // Some code-block UIs omit the optional request markers despite
            // returning the correct typed response. Accept only a new, complete,
            // schema-matching code block which is absent from the prompt and
            // pre-send conversation; never accept an old response or example.
            if (freshJson is null && !string.IsNullOrWhiteSpace(codeBlock))
            {
                var candidate = ChatGptResponseRecovery.ExtractLastValidJsonObject(codeBlock);
                if (candidate is not null &&
                    !baselineMainText.Contains(candidate, StringComparison.Ordinal) &&
                    !sentPrompt.Contains(candidate, StringComparison.Ordinal) &&
                    ChatGptResponseRecovery.MatchesRequestedSchema(candidate, sentPrompt))
                    freshJson = candidate;
            }
            if (freshJson is null)
                freshJson = ChatGptResponseRecovery.FindFreshJson(
                    candidates, baselineCount, baselineAssistant, baseline);

            // A new ChatGPT renderer can expose no identifiable assistant
            // nodes at all. The attached diagnostics confirm main.innerText
            // contains the completed JSON even when ALL selectors match zero.
            // Validate against BOTH the pre-send page and the user's prompt.
            if (freshJson is not null &&
                (baselineMainText.Contains(freshJson, StringComparison.Ordinal) ||
                 sentPrompt.Contains(freshJson, StringComparison.Ordinal)))
                freshJson = null;
            if (freshJson is null)
            {
                freshJson = ChatGptResponseRecovery.FindFreshJsonInMainText(
                    visibleMain, baselineMainText, sentPrompt);
                if (freshJson is not null && !reportedPlainTextFallback)
                {
                    reportedPlainTextFallback = true;
                    log?.Invoke("ChatGPT: response found in visible conversation text; assistant DOM selectors unavailable.");
                }
            }

            if (freshJson is not null)
            {
                stableJson = string.Equals(freshJson, lastJson, StringComparison.Ordinal)
                    ? stableJson + 1 : 0;
                lastJson = freshJson;
                if (ChatGptResponseRecovery.CanAcceptStableJson(
                    generating,
                    stableJson,
                    DateTime.UtcNow - unchangedMainSince,
                    (!string.IsNullOrWhiteSpace(codeBlock) &&
                        string.Equals(ChatGptResponseRecovery.FindJsonInCodeBlock(
                            codeBlock, requestId), freshJson, StringComparison.Ordinal)) ||
                    (!string.IsNullOrWhiteSpace(visibleMain) &&
                        visibleMain.Contains(freshJson, StringComparison.Ordinal))))
                {
                    if (generating)
                        log?.Invoke("ChatGPT: Stop control still visible, but completed JSON and full conversation text remained unchanged for 12 seconds; recovering reply.");
                    else
                        log?.Invoke("ChatGPT: newest assistant JSON detected and stable.");
                    return freshJson;
                }
            }
            else { lastJson = ""; stableJson = 0; }

            // If ChatGPT rendered the full code block but the JSON inside
            // does NOT parse, do not spin for 12 minutes. Pass the exact
            // malformed block to the existing one-time JSON correction step.
            var malformedResponse = ChatGptResponseRecovery.HasEndMarker(codeBlock, requestId)
                ? codeBlock
                : ChatGptResponseRecovery.FindTaggedCandidateForRepair(visibleMain, requestId);
            if (!generating && freshJson is null &&
                !string.IsNullOrWhiteSpace(malformedResponse) &&
                DateTime.UtcNow - unchangedMainSince >= TimeSpan.FromSeconds(8))
            {
                log?.Invoke("ChatGPT: completed tagged JSON is not parseable; requesting one JSON correction instead of waiting for timeout.");
                await SaveChatGptResponseDiagnosticAsync(page,
                    "Invalid-Tagged-Json", malformedResponse, log);
                return malformedResponse;
            }

            // If ChatGPT produced non-JSON prose, hand that NEW response to
            // existing validation + retry, not an earlier completed chapter.
            if (!generating && DateTime.UtcNow - started > TimeSpan.FromSeconds(30))
            {
                var freshText = candidates.Length > baselineCount
                    ? string.Join("\n", candidates.Skip(baselineCount))
                    : candidates.Length > 0 &&
                      !string.Equals(candidates[^1], baselineAssistant, StringComparison.Ordinal)
                        ? candidates[^1] : null;

                if (!string.IsNullOrWhiteSpace(freshText))
                {
                    stableRaw = string.Equals(freshText, lastRaw, StringComparison.Ordinal)
                        ? stableRaw + 1 : 0;
                    lastRaw = freshText;
                    if (stableRaw >= 10)
                    {
                        var json = ChatGptResponseRecovery.ExtractLastValidJsonObject(freshText);
                        if (json is not null &&
                            (candidates.Length > baselineCount || json != baseline))
                        {
                            log?.Invoke("ChatGPT: completed answer recovered from fallback text.");
                            return json;
                        }

                        await SaveChatGptResponseDiagnosticAsync(page,
                            "Completed-NonJson", freshText, log);
                        log?.Invoke("ChatGPT: response is not valid JSON; requesting repair.");
                        return freshText;
                    }
                }
            }

            if (DateTime.UtcNow - lastHeartbeat >= TimeSpan.FromSeconds(20))
            {
                lastHeartbeat = DateTime.UtcNow;
                log?.Invoke($"ChatGPT: awaiting response — visible characters: {visibleMain.Length}, " +
                    $"JSON code block: {!string.IsNullOrWhiteSpace(codeBlock)}, " +
                    $"complete new JSON: {freshJson is not null}, Stop control visible: {generating}, " +
                    $"stable JSON polls: {stableJson}.");
            }
            await Task.Delay(1200, ct);
        }

        ct.ThrowIfCancellationRequested();
        var finalCandidates = await ReadAssistantCandidatesAsync(page);
        var finalCodeBlock = await ReadLatestJsonCodeBlockAsync(page, requestId);
        var recovered = ChatGptResponseRecovery.FindJsonInCodeBlock(finalCodeBlock, requestId)
            ?? ChatGptResponseRecovery.FindJsonForRequest(
            await ReadMainConversationTextAsync(page), requestId)
            ?? ChatGptResponseRecovery.FindFreshJson(
                finalCandidates, baselineCount, baselineAssistant, baseline);
        if (recovered is null ||
            baselineMainText.Contains(recovered, StringComparison.Ordinal) ||
            sentPrompt.Contains(recovered, StringComparison.Ordinal))
        {
            recovered = ChatGptResponseRecovery.FindFreshJsonInMainText(
                await ReadMainConversationTextAsync(page), baselineMainText, sentPrompt);
        }
        if (recovered is not null && !await AnyVisibleAsync(page, stopSelectors))
        {
            log?.Invoke("ChatGPT: finished JSON recovered on final check.");
            return recovered;
        }

        await SaveChatGptResponseDiagnosticAsync(page,
            "Json-NotFound", finalCandidates.LastOrDefault() ?? "", log);
        throw new TimeoutException(
            "ZeroVideo could not locate a NEW completed ChatGPT assistant reply. " +
            "Diagnostics were saved in %LOCALAPPDATA%\\ZeroVideo\\diagnostics. " +
            "Your saved conversation and completed video work are preserved; " +
            "retry with Resume Unfinished once the browser is ready.");
    }

    // The ChatGPT page can have new assistant markdown without stable role
    // attributes. Read all visible output blocks in DOM order, excluding
    // user turns. Never favor an older JSON just because it matches a selector.
    /// <summary>
    /// Copy from the rendered ChatGPT JSON code block itself, rather than
    /// scraping the full conversation or assuming assistant role attributes.
    /// The assistant's unique request ID identifies only its current block.
    /// </summary>
    private static async Task<string?> ReadLatestJsonCodeBlockAsync(IPage page, string requestId)
    {
        // ChatGPT's newer code-block component is not always placed under <main>
        // or rendered with the old 'pre code' hierarchy. Read visible code
        // surfaces from the document itself and ignore any code in user turns.
        const string script = """
            (requestId) => {
              const roots=[document.querySelector('main'),
                document.querySelector('[role="main"]'),document.body].filter(Boolean);
              const selectors=[
                'pre code','pre','[data-language="json"]',
                '[data-testid*="code-block"]','[data-testid*="codeblock"]',
                '[class*="code-block"] code','[class*="codeblock"] code'
              ];
              const seen=new Set(),hits=[];
              const user=n=>!!n.closest('[data-message-author-role="user"],' +
                '[data-role="user"],[data-testid*="conversation-turn-user"]');
              for(const root of roots) for(const selector of selectors) {
                for(const n of root.querySelectorAll(selector)){
                  if(seen.has(n)||user(n))continue;
                  seen.add(n);
                  const style=getComputedStyle(n);
                  if(style.display==='none'||style.visibility==='hidden')continue;
                  const value=(n.innerText||n.textContent||'').trim();
                  if(!value || value.length>500000)continue;
                  // Keep the entire latest block, including an untagged
                  // MovieClipper response. C# validates freshness and JSON.
                  if(value.includes(requestId) ||
                     (value.includes('"movies"') &&
                      value.includes('"response_type"')) ||
                     value.includes('"zerovideo_end_marker"'))
                    hits.push({n,value});
                }
              }
              hits.sort((a,b)=>{
                const pos=a.n.compareDocumentPosition(b.n);
                return pos&Node.DOCUMENT_POSITION_FOLLOWING?-1:
                  pos&Node.DOCUMENT_POSITION_PRECEDING?1:0;
              });
              return hits.length?hits[hits.length-1].value:null;
            }
            """;
        foreach (var frame in page.Frames)
        {
            try
            {
                if (frame != page.MainFrame &&
                    !frame.Url.Contains("chatgpt.com", StringComparison.OrdinalIgnoreCase))
                    continue;
                var value = await frame.EvaluateAsync<string?>(script, requestId);
                if (!string.IsNullOrWhiteSpace(value)) return value;
            }
            catch (PlaywrightException) { /* Retry after the next UI poll. */ }
        }
        return null;
    }

    private static async Task<string> ReadMainConversationTextAsync(IPage page)
    {
        foreach (var frame in page.Frames)
        {
            try
            {
                if (frame != page.MainFrame &&
                    !frame.Url.Contains("chatgpt.com", StringComparison.OrdinalIgnoreCase))
                    continue;

                // Do NOT depend on role, article, markdown or test-id markers:
                // several recent UI deployments have none of them.
                var text = await frame.EvaluateAsync<string?>(@"
() => {
  const main=document.querySelector('main') || document.querySelector('[role=""main""]');
  return main ? (main.innerText || main.textContent || '') : '';
}");
                if (!string.IsNullOrWhiteSpace(text)) return text;
            }
            catch (PlaywrightException) { /* ChatGPT may replace the tree mid-read. */ }
        }
        return "";
    }

    private static async Task<string[]> ReadAssistantCandidatesAsync(IPage page)
    {
        const string script = """
            () => {
              const main=document.querySelector('main') ||
                document.querySelector('[role="main"]');
              if(!main)return [];
              const assistant='[data-message-author-role="assistant"],' +
                '[data-testid="conversation-turn-assistant"],' +
                '[data-testid*="assistant-response"],[data-role="assistant"]';
              const blocks='.markdown,[class*="markdown"],pre';
              const user=n=>!!n.closest(
                '[data-message-author-role="user"],[data-role="user"],' +
                '[data-testid*="conversation-turn-user"]');
              const visible=n=>{const st=getComputedStyle(n);
                return st.display!=='none' && st.visibility!=='hidden';};
              const roots=[...main.querySelectorAll(assistant)].filter(n=>!user(n));
              const records=[],seen=new Set();
              const add=n=>{
                if(seen.has(n)||user(n)||!visible(n))return;
                const text=(n.innerText||n.textContent||'').trim();
                if(!text)return; seen.add(n);
                records.push({n,text:text.slice(0,500000)});
              };
              roots.forEach(n=>{
                if(!roots.some(p=>p!==n&&p.contains(n)))add(n);
              });
              for(const n of main.querySelectorAll(blocks)){
                if(roots.some(p=>p.contains(n)))continue;
                if(n.matches('pre')&&n.closest('.markdown,[class*="markdown"]'))continue;
                if(n.matches('.markdown,[class*="markdown"]') &&
                   n.parentElement?.closest('.markdown,[class*="markdown"]'))continue;
                add(n);
              }
              for(const n of main.querySelectorAll('[data-testid^="conversation-turn-"]')){
                if(user(n)||roots.some(p=>p.contains(n)))continue;
                const id=(n.getAttribute('data-testid')||'').toLowerCase();
                if(id.includes('assistant')||n.querySelector(blocks))add(n);
              }
              records.sort((a,b)=>{
                const pos=a.n.compareDocumentPosition(b.n);
                return pos&Node.DOCUMENT_POSITION_FOLLOWING?-1:
                  pos&Node.DOCUMENT_POSITION_PRECEDING?1:0;
              });
              // Deduplicate outer assistant turn + nested content nodes.
              return records.filter((e,i)=>
                !records.some((p,j)=>i!==j&&p.n.contains(e.n))
              ).map(e=>e.text);
            }
            """;
        foreach (var frame in page.Frames)
        {
            try
            {
                if (frame != page.MainFrame &&
                    !frame.Url.Contains("chatgpt.com", StringComparison.OrdinalIgnoreCase))
                    continue;
                var values = await frame.EvaluateAsync<string[]?>(script);
                if (values is { Length: > 0 }) return values;
            }
            catch (PlaywrightException) { /* retry after DOM rerender */ }
        }
        return [];
    }

    private static async Task SaveChatGptResponseDiagnosticAsync(
        IPage page, string reason, string assistantText, Action<string>? log)
    {
        try
        {
            Directory.CreateDirectory(AppPaths.DiagnosticsDirectory);
            var stamp=DateTime.Now.ToString("yyyyMMdd-HHmmss");
            var file=Path.Combine(AppPaths.DiagnosticsDirectory,
                "ChatGPT-JSON-"+reason+"-"+stamp+".txt");
            // Local-only evidence for an actual DOM detection failure.
            // Does not upload the browser page or private conversations.
            var summary=await page.EvaluateAsync<string>(@"
() => {
  const selectors=[
    'main','[data-message-author-role=""user""]',
    '[data-message-author-role=""assistant""]',
    '[data-testid^=""conversation-turn-""]',
    '[data-testid*=""assistant""]','main .markdown',
    'main pre','main code','main article',
    '[data-testid=""send-button""]',
    'button[aria-label*=""Stop""]'
  ];
  const lines=['Page title: '+document.title,
    'Document state: '+document.readyState,
    'URL path: '+location.pathname,
    'Visible main text length: '+(document.querySelector('main')?.innerText||'').length,
    'Focused element: '+(document.activeElement?.tagName||'(none)')];
  for(const selector of selectors) {
    try {
      const items=[...document.querySelectorAll(selector)];
      lines.push(selector+': '+items.length);
    }catch(e){lines.push(selector+': selector failed '+e.message)}
  }
  const turns=[...document.querySelectorAll(
    '[data-testid^=""conversation-turn-""], [data-message-author-role]')];
  lines.push('Last conversation nodes (role, testid, length, preview):');
  for(const e of turns.slice(-12)) {
    const txt=(e.innerText||e.textContent||'').trim();
    lines.push('role='+(e.getAttribute('data-message-author-role')||'?')+
      ' testid='+(e.getAttribute('data-testid')||'?')+
      ' length='+txt.length+' preview='+txt.slice(0,200).replace(/\s+/g,' '));
  }
  const main=document.querySelector('main');
  if(main) {
    const end=(main.innerText||'').slice(-1800);
    lines.push('Last 1800 visible main characters (may include prompt): '+end);
  }
  return lines.join('\n');
}");
            var detail="URL: "+page.Url+Environment.NewLine+
                "Assistant response length: "+assistantText.Length+Environment.NewLine+
                "Frames: "+string.Join(" | ",page.Frames.Select(fr=>fr.Url))+Environment.NewLine+
                "DOM snapshot:"+Environment.NewLine+summary+Environment.NewLine+
                "Captured assistant text (first 20000 chars):"+Environment.NewLine+
                assistantText[..Math.Min(assistantText.Length,20000)];
            await File.WriteAllTextAsync(file,detail);
            // Keep a local full-text snapshot, not only the last 1800 chars.
            // This allows debugging future UI changes where role selectors fail.
            var fullMainText = await ReadMainConversationTextAsync(page);
            if (!string.IsNullOrWhiteSpace(fullMainText))
            {
                var fullTextPath = Path.Combine(AppPaths.DiagnosticsDirectory,
                    "ChatGPT-JSON-"+reason+"-"+stamp+".main.txt");
                await File.WriteAllTextAsync(fullTextPath,
                    fullMainText[..Math.Min(fullMainText.Length, 500000)]);
                log?.Invoke("ChatGPT: full visible conversation diagnostic: "+fullTextPath);
            }
            log?.Invoke("ChatGPT: local DOM diagnostic saved: "+file);
            try
            {
                var screenshot=Path.Combine(AppPaths.DiagnosticsDirectory,
                    "ChatGPT-JSON-"+reason+"-"+stamp+".png");
                await page.ScreenshotAsync(new(){Path=screenshot,FullPage=false,Timeout=10000});
                log?.Invoke("ChatGPT: diagnostic screenshot: "+screenshot);
            }
            catch (PlaywrightException ex)
            {
                log?.Invoke("ChatGPT: screenshot diagnostic unavailable: "+ex.Message);
            }
        }
        catch (Exception ex)
        {
            log?.Invoke("ChatGPT: could not save response diagnostic: "+ex.Message);
        }
    }

    private static async Task<bool> AnyVisibleAsync(IPage page, IEnumerable<string> selectors)
    {
        foreach (var selector in selectors.Where(s => !string.IsNullOrWhiteSpace(s)))
        {
            try
            {
                var items = page.Locator(selector);
                var count = await items.CountAsync();
                for (var i = count - 1; i >= 0; i--)
                {
                    if (await items.Nth(i).IsVisibleAsync()) return true;
                }
            }
            catch { }
        }
        return false;
    }

    private static string? TryExtractLastValidJsonObject(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;

        string? lastValid = null;
        var depth = 0;
        var start = -1;
        var inString = false;
        var escaped = false;

        for (var i = 0; i < text.Length; i++)
        {
            var ch = text[i];

            if (inString)
            {
                if (escaped)
                {
                    escaped = false;
                    continue;
                }
                if (ch == '\\')
                {
                    escaped = true;
                    continue;
                }
                if (ch == '"') inString = false;
                continue;
            }

            if (ch == '"')
            {
                if (depth > 0) inString = true;
                continue;
            }

            if (ch == '{')
            {
                if (depth == 0) start = i;
                depth++;
                continue;
            }

            if (ch != '}' || depth <= 0) continue;

            depth--;
            if (depth != 0 || start < 0) continue;

            var candidate = text[start..(i + 1)].Trim();
            try
            {
                using var doc = JsonDocument.Parse(candidate);
                if (doc.RootElement.ValueKind == JsonValueKind.Object)
                    lastValid = candidate;
            }
            catch
            {
                // Not valid JSON; continue scanning for a later object.
            }

            start = -1;
            inString = false;
            escaped = false;
        }

        return lastValid;
    }

    private static VideoProject ParseOutline(string raw, VideoProject seed)
    {
        var json = ExtractJson(raw);
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        seed.Title = root.TryGetProperty("title", out var title) ? title.GetString() ?? seed.Topic : seed.Topic;
        seed.Sources = root.TryGetProperty("sources", out var sources) ? sources.EnumerateArray().Select(x => x.GetString() ?? "").Where(x => x.Length > 0).ToList() : [];
        seed.Chapters = JsonSerializer.Deserialize<List<ProjectChapter>>(root.GetProperty("chapters").GetRawText(), new JsonSerializerOptions { PropertyNameCaseInsensitive = true }) ?? [];
        if (seed.Chapters.Count == 0) throw new InvalidDataException("Outline contained no chapters.");
        for (var i = 0; i < seed.Chapters.Count; i++)
        {
            seed.Chapters[i].Number = i + 1;
            seed.Chapters[i].Scenes = [];
            seed.Chapters[i].Narration = "";
        }
        return seed;
    }

    private static string ExtractJson(string raw)
    {
        var json = TryExtractLastValidJsonObject(raw);
        if (json is null) throw new InvalidDataException("ChatGPT did not return a valid JSON object.");
        return json;
    }

    private sealed record ImageCandidate(ILocator Locator, string Fingerprint, double Area);
    private sealed record ImageBaseline(HashSet<string> Fingerprints, int CandidateCount);
}
