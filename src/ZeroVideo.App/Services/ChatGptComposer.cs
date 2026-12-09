using Microsoft.Playwright;

namespace ZeroVideo.App.Services;

/// <summary>
/// Robust helpers for ChatGPT's React-driven composer. The composer can be replaced
/// while the home page initializes, so these helpers never keep a stale locator
/// across focus/fill/send operations.
/// </summary>
public static class ChatGptComposer
{
    public static async Task EnterPromptAsync(
        IPage page,
        IEnumerable<string> selectors,
        string text,
        CancellationToken ct)
    {
        var selectorList = selectors.Where(s => !string.IsNullOrWhiteSpace(s)).Distinct().ToArray();
        if (selectorList.Length == 0)
            throw new InvalidOperationException("No ChatGPT prompt selectors are configured.");

        if (IsImageGenerationPrompt(text))
        {
            var aspectRatio = text.Contains("vertical 9:16", StringComparison.OrdinalIgnoreCase) ? "9:16" : "16:9";
            await AttachBlankRoutingCanvasAsync(page, aspectRatio, ct);
            text = $"""
IMPORTANT IMAGE ROUTING NOTE:
- A completely blank white canvas is attached only so this long-running project chat can reliably enter image-generation/edit mode.
- The attached image contains NO reference content and must NOT influence the subject, composition, objects, people, or style.
- Replace 100% of the blank canvas with a brand-new image generated from the text instructions below.
- Do not preserve the blank canvas, do not ask for another upload, and do not describe the image instead of generating it.
- Produce the finished image now.

{text}
""";
        }

        var started = DateTime.UtcNow;
        Exception? lastError = null;

        while (!ct.IsCancellationRequested && DateTime.UtcNow - started < TimeSpan.FromSeconds(45))
        {
            try
            {
                // Focus the current live composer through the DOM instead of clicking a
                // locator that ChatGPT may replace during hydration/re-rendering.
                var focused = await page.EvaluateAsync<bool>("""
                    (selectors) => {
                      const visible = (el) => {
                        if (!el) return false;
                        const r = el.getBoundingClientRect();
                        const s = getComputedStyle(el);
                        return r.width > 0 && r.height > 0 && s.visibility !== 'hidden' && s.display !== 'none';
                      };
                      for (const selector of selectors) {
                        for (const el of document.querySelectorAll(selector)) {
                          if (!visible(el)) continue;
                          el.focus();
                          if (el instanceof HTMLTextAreaElement || el instanceof HTMLInputElement) {
                            const proto = el instanceof HTMLTextAreaElement ? HTMLTextAreaElement.prototype : HTMLInputElement.prototype;
                            const setter = Object.getOwnPropertyDescriptor(proto, 'value')?.set;
                            if (setter) setter.call(el, ''); else el.value = '';
                            el.dispatchEvent(new InputEvent('input', { bubbles: true, inputType: 'deleteContentBackward', data: null }));
                          } else if (el.isContentEditable) {
                            el.textContent = '';
                            el.dispatchEvent(new InputEvent('input', { bubbles: true, inputType: 'deleteContentBackward', data: null }));
                          }
                          return true;
                        }
                      }
                      return false;
                    }
                    """, selectorList);

                if (!focused)
                {
                    await Task.Delay(350, ct);
                    continue;
                }

                // Keyboard.InsertText talks to whichever composer is focused *now*, so
                // it is not tied to an element that may have just been detached.
                await page.Keyboard.InsertTextAsync(text);

                var hasText = await page.EvaluateAsync<bool>("""
                    (selectors) => {
                      const visible = (el) => {
                        if (!el) return false;
                        const r = el.getBoundingClientRect();
                        return r.width > 0 && r.height > 0;
                      };
                      for (const selector of selectors) {
                        for (const el of document.querySelectorAll(selector)) {
                          if (!visible(el)) continue;
                          const value = (el instanceof HTMLTextAreaElement || el instanceof HTMLInputElement)
                            ? el.value
                            : (el.textContent || '');
                          if (value.trim().length > 0) return true;
                        }
                      }
                      return false;
                    }
                    """, selectorList);

                if (hasText) return;
            }
            catch (Exception ex)
            {
                lastError = ex;
            }

            await Task.Delay(400, ct);
        }

        ct.ThrowIfCancellationRequested();
        throw new TimeoutException(
            $"ChatGPT prompt box kept changing before ZeroVideo could enter text. " +
            $"Refresh the visible ChatGPT page and try again.{(lastError is null ? "" : " Last error: " + lastError.Message)}");
    }

    public static async Task SendAsync(
        IPage page,
        IEnumerable<string> sendButtonSelectors,
        CancellationToken ct)
    {
        var selectors = sendButtonSelectors.Where(s => !string.IsNullOrWhiteSpace(s)).Distinct().ToArray();
        var started = DateTime.UtcNow;

        while (!ct.IsCancellationRequested && DateTime.UtcNow - started < TimeSpan.FromSeconds(12))
        {
            try
            {
                var sent = await page.EvaluateAsync<bool>("""
                    (selectors) => {
                      const visible = (el) => {
                        if (!el) return false;
                        const r = el.getBoundingClientRect();
                        const s = getComputedStyle(el);
                        return r.width > 0 && r.height > 0 && s.visibility !== 'hidden' && s.display !== 'none';
                      };
                      for (const selector of selectors) {
                        for (const el of document.querySelectorAll(selector)) {
                          if (!visible(el)) continue;
                          if (el.disabled || el.getAttribute('aria-disabled') === 'true') continue;
                          el.click();
                          return true;
                        }
                      }
                      return false;
                    }
                    """, selectors);

                if (sent) return;
            }
            catch
            {
                // ChatGPT may have re-rendered between DOM lookup and click; retry.
            }

            await Task.Delay(250, ct);
        }

        // Last fallback: the prompt composer is normally still focused and Enter sends.
        await page.Keyboard.PressAsync("Enter");
    }

    private static string[] TextInputs(IEnumerable<string> configured) =>
        new[]{"#prompt-textarea","textarea[data-testid='prompt-textarea']"}
            .Concat(configured).Where(x=>!string.IsNullOrWhiteSpace(x)).Distinct().ToArray();

    private static string[] StopControls(IEnumerable<string>? configured) =>
        new[]{"[data-testid='stop-button']","button[aria-label='Stop generating' i]",
            "button[aria-label='Stop response' i]","button[aria-label='Stop streaming' i]",
            "button[aria-label='Stop generating response' i]"}
            .Concat(configured??Array.Empty<string>()).Where(x=>!string.IsNullOrWhiteSpace(x)).Distinct().ToArray();

    // Choose the first live composer by selector priority, not every matching
    // contenteditable on the page (which may include a stale React clone).
    // A collapsed user bubble may hide its request ID; raw textContent helps,
    // but completed request-tagged assistant JSON is the definitive fallback.
    private static Task<int> ReadTextStateAsync(IPage page,string[] inputs,string[] stops,string id) =>
        page.EvaluateAsync<int>("""
            ({inputs,stops,id}) => {
              const visible=e=>{
                const r=e.getBoundingClientRect(),s=getComputedStyle(e);
                return r.width>0 && r.height>0 && s.visibility!=='hidden' && s.display!=='none';
              };
              const matches=s=>{try{return Array.from(document.querySelectorAll(s));}catch{return [];}};
              const editor=inputs.flatMap(matches).find(e=>visible(e) &&
                (e.isContentEditable || e instanceof HTMLTextAreaElement || e instanceof HTMLInputElement));
              const value=editor?('value' in editor?editor.value:editor.innerText||editor.textContent||''):'';
              const draft=!!id && value.includes(id);
              const user=!!id && Array.from(document.querySelectorAll(
                "[data-message-author-role='user'],[data-role='user'],[data-testid='user-message'],[data-testid*='conversation-turn-user']"))
                .some(e=>(!editor || !e.contains(editor)) && (e.textContent||'').includes(id));
              const busy=stops.flatMap(matches).some(visible);
              const ready=!!editor && !editor.disabled && !editor.readOnly &&
                editor.getAttribute('aria-disabled')!=='true';
              return (draft?1:0)|(user?2:0)|(busy?4:0)|(ready?8:0)|
                (ready && value.trim().length===0?16:0);
            }
            """,new{inputs,stops,id});

    // A response can be recovered while its Stop control is still visible.
    // Preserve that response; block only the NEXT text request until the
    // composer is truly idle. An empty idle composer need not show Send.
    public static async Task WaitForTextIdleAsync(IPage page,
        IEnumerable<string> promptSelectors,IEnumerable<string> stopSelectors,
        Action<string>? log,CancellationToken ct)
    {
        var inputs=TextInputs(promptSelectors);
        var stops=StopControls(stopSelectors);
        var deadline=DateTime.UtcNow.AddMinutes(12);
        var idle=0;
        var reported=false;
        while(DateTime.UtcNow<deadline)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var state=await ReadTextStateAsync(page,inputs,stops,"");
                idle=(state&4)==0 && (state&8)!=0?idle+1:0;
                if(idle>=3)return;
                if(!reported && (state&4)!=0)
                {
                    reported=true;
                    log?.Invoke("ChatGPT: previous turn still active; waiting for the composer to become idle before pasting the next script.");
                }
            }
            catch(PlaywrightException){idle=0;}
            await Task.Delay(500,ct);
        }
        throw new TimeoutException("ChatGPT is still busy or its composer is unavailable. Saved script checkpoints are preserved; use Resume Unfinished after the browser becomes idle.");
    }

    public static async Task EnterTextPromptAsync(IPage page,
        IEnumerable<string> promptSelectors,IEnumerable<string> stopSelectors,
        string text,string requestId,Action<string>? log,CancellationToken ct)
    {
        var inputs=TextInputs(promptSelectors);
        var stops=StopControls(stopSelectors);
        await WaitForTextIdleAsync(page,inputs,stops,log,ct);
        var deadline=DateTime.UtcNow.AddSeconds(45);
        Exception? lastError=null;
        while(DateTime.UtcNow<deadline)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var state=await ReadTextStateAsync(page,inputs,stops,requestId);
                if((state&3)!=0)return;
                if((state&4)!=0)
                {
                    // A prior turn can briefly reappear during hydration.
                    // Do not claim the new request was pasted in that case.
                    await WaitForTextIdleAsync(page,inputs,stops,log,ct);
                    deadline=DateTime.UtcNow.AddSeconds(45);
                    continue;
                }
                foreach(var selector in inputs)
                {
                    var editors=page.Locator(selector);
                    var filled=false;
                    for(var i=0;i<await editors.CountAsync();i++)
                    {
                        var editor=editors.Nth(i);
                        if(!await editor.IsVisibleAsync() || !await editor.IsEditableAsync())continue;
                        // Playwright fill uses the live editable control and
                        // replaces its contents, rather than DOM textContent
                        // mutations followed by an unscoped keyboard insert.
                        await editor.FillAsync(text,new(){Timeout=2500});
                        filled=true;
                        state=await ReadTextStateAsync(page,inputs,stops,requestId);
                        if((state&7)!=0)return;
                        break;
                    }
                    // Re-read the preferred composer after a React re-render.
                    if(filled)break;
                }
            }
            catch(PlaywrightException ex){lastError=ex;}
            await Task.Delay(400,ct);
        }
        throw new TimeoutException("ChatGPT did not retain the new text prompt."+
            (lastError is null?"":" "+lastError.Message));
    }

    // Confirm submission without depending on a collapsed user bubble
    // exposing its entire prompt. A new generation after an idle handoff is
    // sufficient to begin the existing strict response-recovery loop, even
    // if React temporarily leaves a duplicate-looking draft in the composer.
    // Never click again after evidence of submission or a cleared draft.
    public static async Task SendTextAndConfirmAsync(
        IPage page,IEnumerable<string> promptSelectors,IEnumerable<string> sendSelectors,
        string requestId,Action<string>? log,CancellationToken ct,
        IEnumerable<string>? stopSelectors=null,
        Func<Task<bool>>? responseAlreadyAvailable=null,
        bool idleBeforePaste=false)
    {
        var inputs=TextInputs(promptSelectors);
        var stops=StopControls(stopSelectors);
        var buttons=new[]{"button[data-testid='send-button']","button[aria-label='Send prompt' i]",
            "button[aria-label='Send message' i]"}
            .Concat(sendSelectors).Where(x=>!string.IsNullOrWhiteSpace(x)).Distinct().ToArray();
        var until=DateTime.UtcNow.AddMinutes(12);
        var nextAttempt=DateTime.MinValue;
        var attempts=0;
        var emptyAfterClick=0;
        var idle=0;
        var reportedBusy=false;
        Exception? lastError=null;
        while(DateTime.UtcNow<until)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                // Exact request-tagged assistant JSON is stronger evidence
                // than any composer state and may arrive before UI changes.
                if(responseAlreadyAvailable is not null && await responseAlreadyAvailable())
                {
                    log?.Invoke("ChatGPT: exact request response already present; continuing without resending.");
                    return;
                }
                var state=await ReadTextStateAsync(page,inputs,stops,requestId);
                var draft=(state&1)!=0;
                var busy=(state&4)!=0;
                var ready=(state&8)!=0;
                emptyAfterClick=attempts>0 && (state&16)!=0?emptyAfterClick+1:0;
                if((state&2)!=0 || (busy && (attempts>0 || idleBeforePaste)) ||
                    emptyAfterClick>=3)
                {
                    log?.Invoke("ChatGPT: text request handed off to response verification; no further Send clicks.");
                    return;
                }
                idle=!busy && ready?idle+1:0;
                if(busy && !reportedBusy)
                {
                    reportedBusy=true;
                    log?.Invoke("ChatGPT: draft retained; waiting for the previous generation to finish.");
                }
                if(draft && idle>=3 && attempts<5 && DateTime.UtcNow>=nextAttempt)
                {
                    bool clicked=false;
                    foreach(var selector in buttons)
                    {
                        var loc=page.Locator(selector);
                        for(var i=0;i<await loc.CountAsync();i++)
                        {
                            var button=loc.Nth(i);
                            if(!await button.IsVisibleAsync() || !await button.IsEnabledAsync())continue;
                            if(string.Equals(await button.GetAttributeAsync("aria-disabled"),"true",StringComparison.OrdinalIgnoreCase))continue;
                            var testId=await button.GetAttributeAsync("data-testid")??"";
                            var label=await button.GetAttributeAsync("aria-label")??"";
                            if(!testId.Equals("send-button",StringComparison.OrdinalIgnoreCase) &&
                                !label.Contains("Send",StringComparison.OrdinalIgnoreCase))continue;
                            // Last-moment guard against a Stop control appearing
                            // or the draft being accepted during selector lookup.
                            var current=await ReadTextStateAsync(page,inputs,stops,requestId);
                            if((current&7)!=1)break;
                            attempts++;
                            nextAttempt=DateTime.UtcNow.AddSeconds(4);
                            await button.ClickAsync(new(){Timeout=2000});
                            clicked=true;
                            break;
                        }
                        if(clicked)break;
                    }
                    if(clicked)log?.Invoke($"ChatGPT: clicked Send (attempt {attempts}); watching for the new response.");
                }
                // Five genuinely ignored clicks with the same idle draft is
                // a real failure, not a reason to wait another twelve minutes.
                if(draft && !busy && attempts>=5 && DateTime.UtcNow>=nextAttempt)
                    break;
            }
            catch(Exception ex) when(ex is not OperationCanceledException)
            {lastError=ex;}
            await Task.Delay(400,ct);
        }
        ct.ThrowIfCancellationRequested();
        throw new TimeoutException("ChatGPT did not accept the current text draft. "+
            "Saved script checkpoints are preserved. ZeroVideo did not resend a cleared draft."+
            (lastError is null?"":" Last error: "+lastError.Message));
    }

    public static bool IsImageGenerationPrompt(string text)
        => text.Contains("still image for this exact video scene", StringComparison.OrdinalIgnoreCase)
           || ((text.StartsWith("Create ONE original", StringComparison.OrdinalIgnoreCase) ||
                text.StartsWith("Create exactly ONE original", StringComparison.OrdinalIgnoreCase) ||
                text.StartsWith("Create exactly ONE finished", StringComparison.OrdinalIgnoreCase)) &&
               (text.Contains("image", StringComparison.OrdinalIgnoreCase) ||
                text.Contains("illustration", StringComparison.OrdinalIgnoreCase) ||
                text.Contains("thumbnail", StringComparison.OrdinalIgnoreCase)));

    private static async Task AttachBlankRoutingCanvasAsync(IPage page, string aspectRatio, CancellationToken ct)
    {
        var path = ChatGptBlankCanvas.Ensure(aspectRatio);
        Exception? lastError = null;

        // ChatGPT normally keeps one or more hidden file inputs in the composer DOM.
        // Playwright can set a hidden file input directly, so no brittle menu click is needed.
        for (var pass = 0; pass < 3; pass++)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var inputs = page.Locator("input[type='file']");
                var count = await inputs.CountAsync();
                for (var i = count - 1; i >= 0; i--)
                {
                    var input = inputs.Nth(i);
                    try
                    {
                        var accept = (await input.GetAttributeAsync("accept")) ?? "";
                        if (accept.Length > 0 &&
                            !accept.Contains("image", StringComparison.OrdinalIgnoreCase) &&
                            !accept.Contains("png", StringComparison.OrdinalIgnoreCase))
                            continue;

                        await input.SetInputFilesAsync(path, new() { Timeout = 5000 });
                        await Task.Delay(700, ct);
                        return;
                    }
                    catch (Exception ex)
                    {
                        lastError = ex;
                    }
                }

                // Some ChatGPT builds only mount the file input after opening the composer + menu.
                // Click only highly specific composer attachment controls, then rescan inputs.
                var plusSelectors = new[]
                {
                    "button[data-testid='composer-plus-btn']",
                    "button[aria-label*='Add files' i]",
                    "button[aria-label*='Attach' i]",
                    "button[aria-label*='Add photos' i]",
                    "button[aria-label*='Upload' i]"
                };

                foreach (var selector in plusSelectors)
                {
                    var buttons = page.Locator(selector);
                    var buttonCount = await buttons.CountAsync();
                    for (var i = buttonCount - 1; i >= 0; i--)
                    {
                        var button = buttons.Nth(i);
                        if (!await button.IsVisibleAsync()) continue;
                        await button.ClickAsync(new() { Timeout = 3000 });
                        await Task.Delay(400, ct);
                        break;
                    }
                }
            }
            catch (Exception ex)
            {
                lastError = ex;
            }

            await Task.Delay(350, ct);
        }

        throw new InvalidOperationException(
            "ZeroVideo could not attach its automatic blank image-routing canvas to ChatGPT. " +
            "The project chat was left unchanged." +
            (lastError is null ? "" : " Last error: " + lastError.Message));
    }
}
