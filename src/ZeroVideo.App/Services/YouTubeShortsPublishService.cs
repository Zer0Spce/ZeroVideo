using System.Text.RegularExpressions;
using Microsoft.Playwright;
using ZeroVideo.App.Models;

namespace ZeroVideo.App.Services;

/// <summary>
/// Browser-based YouTube Shorts uploader using the dedicated signed-in Edge
/// profile. Never touches TikTok's proven uploader. An uncertain final click
/// is never repeated; missing/ambiguous controls stop before submission.
/// </summary>
public sealed class YouTubeShortsPublishService(BrowserSession browser)
{
    private static readonly Regex CreateName = new(
        @"^\s*Create\s*$", RegexOptions.IgnoreCase);
    private static readonly Regex UploadName = new(
        @"^\s*Upload videos\s*$", RegexOptions.IgnoreCase);


    private static async Task<string> SaveEvidenceAsync(
        IPage page, string step, Action<string>? log)
    {
        var dir=Path.Combine(Environment.GetFolderPath(
            Environment.SpecialFolder.LocalApplicationData),
            "ZeroVideo","PublishingDiagnostics");
        Directory.CreateDirectory(dir);
        var path=Path.Combine(dir,"YouTube-Shorts-"+step+"-"+
            DateTime.Now.ToString("yyyyMMdd-HHmmss-fff")+".png");
        try
        {
            await page.ScreenshotAsync(new() {
                Path=path,Timeout=10000,FullPage=true
            });
            log?.Invoke("YouTube Shorts: diagnostic screenshot saved: "+path);
            return path;
        }
        catch (PlaywrightException ex)
        {
            log?.Invoke("YouTube Shorts: screenshot unavailable: "+
                ex.Message.Split((char)10)[0]);
            return "(unavailable)";
        }
    }

    private static async Task SaveCreateControlsDiagnosticAsync(
        IPage page, string stage, Action<string>? log)
    {
        try
        {
            const string script = """
                () => {
                  const selectors = [
                    'ytcp-button#create-icon', '#create-icon',
                    "ytcp-button[aria-label='Create']",
                    "button[aria-label='Create']",
                    "[aria-label='Create']",
                    "tp-yt-paper-item[test-id='upload-beta']",
                    "tp-yt-paper-item[aria-label='Upload videos']"
                  ];
                  const entries=[];
                  for(const sel of selectors) {
                    for(const el of [...document.querySelectorAll(sel)].slice(0,4)){
                      const rect=el.getBoundingClientRect();
                      entries.push({selector:sel, tag:el.tagName,
                        text:(el.innerText||'').trim().slice(0,100),
                        visible:rect.width>0&&rect.height>0,
                        html:el.outerHTML.slice(0,850)});
                    }
                  }
                  return JSON.stringify({
                    pathname:location.pathname,readyState:document.readyState,
                    controls:entries
                  },null,2);
                }
                """;
            var content=await page.EvaluateAsync<string>(script);
            var dir=Path.Combine(Environment.GetFolderPath(
                Environment.SpecialFolder.LocalApplicationData),
                "ZeroVideo","PublishingDiagnostics");
            Directory.CreateDirectory(dir);
            var file=Path.Combine(dir,
                "YouTube-Shorts-Create-Controls-"+stage+"-"+
                DateTime.Now.ToString("yyyyMMdd-HHmmss-fff")+".txt");
            await File.WriteAllTextAsync(file,content);
            log?.Invoke("YouTube Shorts: scoped Create-control diagnostic: "+file);
        }
        catch(Exception ex) when(ex is PlaywrightException or IOException or
                                   UnauthorizedAccessException)
        {
            log?.Invoke("YouTube Shorts: Create-control diagnostic unavailable: "+
                ex.Message.Split((char)10)[0]);
        }
    }

    private static async Task<bool> OpenCreateMenuAsync(
        IPage page, Action<string>? log, CancellationToken ct)
    {
        // Navigation's DOMContentLoaded event precedes the Polymer dashboard
        // controls being mounted. Poll for the actual button for up to 25s.
        for(var poll=0;poll<100;poll++)
        {
            ct.ThrowIfCancellationRequested();
            foreach(var css in YouTubeStudioControlPolicy.CreateSelectors)
            {
                var button=page.Locator(css);
                if(await button.CountAsync()!=1 ||
                   !await button.IsVisibleAsync() ||
                   !await button.IsEnabledAsync())
                    continue;
                log?.Invoke("YouTube Shorts: Create button found using '"+css+"'.");
                try
                {
                    await button.ClickAsync(new(){Timeout=8000});
                    return true;
                }
                catch(PlaywrightException ex)
                {
                    log?.Invoke("YouTube Shorts: Create rerendered before click: "+
                        ex.Message.Split((char)10)[0]);
                    // Do not report the user as signed out; try again only
                    // while still safely before any upload or submission.
                }
            }

            // Older YouTube Studio renderings expose the button by ARIA,
            // but this is strictly a fallback, never the only lookup.
            var role=page.GetByRole(AriaRole.Button,
                new(){NameRegex=CreateName});
            if(await role.CountAsync()==1 && await role.IsVisibleAsync() &&
               await role.IsEnabledAsync())
            {
                try
                {
                    await role.ClickAsync(new(){Timeout=8000});
                    log?.Invoke("YouTube Shorts: Create menu opened by ARIA fallback.");
                    return true;
                }
                catch(PlaywrightException) { /* Dashboard is rerendering. */ }
            }
            if(poll<99)await Task.Delay(250,ct);
        }
        await SaveCreateControlsDiagnosticAsync(page,"Not-Found",log);
        await SaveEvidenceAsync(page,"Create-Missing",log);
        log?.Invoke("YouTube Shorts: Create control not detected after 25s. " +
            "Studio sign-in is NOT assumed to be missing.");
        return false;
    }

    private static async Task<bool> OpenUploadVideosAsync(
        IPage page, Action<string>? log, CancellationToken ct)
    {
        // The custom Studio menu item has a stable test-id. Avoid clicking
        // text somewhere unrelated to the opened Create menu.
        for(var poll=0;poll<60;poll++)
        {
            ct.ThrowIfCancellationRequested();
            foreach(var css in YouTubeStudioControlPolicy.UploadMenuSelectors)
            {
                var button=page.Locator(css);
                if(await button.CountAsync()!=1 ||
                   !await button.IsVisibleAsync() ||
                   !await button.IsEnabledAsync())
                    continue;
                log?.Invoke("YouTube Shorts: Upload videos found via '"+css+"'.");
                try
                {
                    await button.ClickAsync(new(){Timeout=8000});
                    return true;
                }
                catch(PlaywrightException)
                {
                    log?.Invoke("YouTube Shorts: Upload menu rerendered; retrying.");
                }
            }
            var menuItem=page.GetByRole(AriaRole.Menuitem,
                new(){NameRegex=UploadName});
            if(await menuItem.CountAsync()==1 && await menuItem.IsVisibleAsync())
            {
                await menuItem.ClickAsync(new(){Timeout=8000});
                log?.Invoke("YouTube Shorts: Upload videos selected via menu item.");
                return true;
            }
            if(poll<59)await Task.Delay(250,ct);
        }
        await SaveCreateControlsDiagnosticAsync(page,"Upload-Menu-Missing",log);
        await SaveEvidenceAsync(page,"Upload-Menu-Missing",log);
        return false;
    }

    /// <summary>
    /// YouTube's "Upload videos" window may be fully visible while its
    /// ytcp-uploads-dialog custom-element host still reports hidden.
    /// Wait for what the user actually sees: the Select files prompt.
    /// </summary>
    private static async Task<bool> WaitForUploadPickerAsync(
        IPage page, Action<string>? log, CancellationToken ct)
    {
        var selectFiles=page.GetByText(new Regex(
            @"^\s*Select files\s*$",RegexOptions.IgnoreCase));
        var dropHint=page.GetByText(new Regex(
            @"Drag and drop video files to upload",RegexOptions.IgnoreCase));
        for(var poll=0;poll<80;poll++)
        {
            ct.ThrowIfCancellationRequested();
            foreach(var locator in new[]{selectFiles,dropHint})
            {
                var count=Math.Min(await locator.CountAsync(),8);
                for(var i=0;i<count;i++)
                {
                    if(await locator.Nth(i).IsVisibleAsync())
                    {
                        log?.Invoke("YouTube Shorts: Upload videos picker is visibly " +
                            "open (Select files / drag-and-drop prompt detected).");
                        return true;
                    }
                }
            }
            if(poll<79) await Task.Delay(250,ct);
        }
        log?.Invoke("YouTube Shorts: upload picker did not show Select files " +
            "after 20 seconds, even though the Create menu was opened.");
        await SaveUploadStageDiagnosticAsync(page,"Picker-Not-Visible",log);
        await SaveEvidenceAsync(page,"Picker-Not-Visible",log);
        return false;
    }

    /// <summary>
    /// Capture the relevant upload dialog/inputs as TXT. The earlier .txt
    /// diagnostic only covered the Create button; this covers every later
    /// upload failure without including the page's private video metadata.
    /// </summary>
    private static async Task SaveUploadStageDiagnosticAsync(
        IPage page, string stage, Action<string>? log)
    {
        try
        {
            const string script = """
                () => {
                  const roots=[document], inputs=[], dialogs=[];
                  let shadowRoots=0;
                  for(let p=0;p<roots.length && p<150;p++){
                    const root=roots[p];
                    for(const n of root.querySelectorAll('input[type="file"]')){
                      const accept=n.getAttribute('accept')||'';
                      inputs.push({
                        accept,disabled:n.disabled,tag:n.tagName,
                        html:n.outerHTML.slice(0,550),
                        host:n.getRootNode()?.host?.tagName||null
                      });
                    }
                    for(const el of root.querySelectorAll('ytcp-uploads-dialog')){
                      const r=el.getBoundingClientRect();
                      dialogs.push({tag:el.tagName,visible:r.width>0&&r.height>0});
                    }
                    for(const el of root.querySelectorAll('*')){
                      if(el.shadowRoot){roots.push(el.shadowRoot);shadowRoots++;}
                    }
                  }
                  const signal=(text) => {
                    const walk=[document];
                    for(let i=0;i<walk.length&&i<150;i++){
                      const root=walk[i];
                      for(const el of root.querySelectorAll(
                        'button,ytcp-button,span,yt-formatted-string')){
                        if((el.innerText||'').trim()===text){
                          const r=el.getBoundingClientRect();
                          if(r.width>0&&r.height>0)return true;
                        }
                      }
                      for(const e of root.querySelectorAll('*'))
                        if(e.shadowRoot)walk.push(e.shadowRoot);
                    }
                    return false;
                  };
                  return JSON.stringify({
                    readyState:document.readyState,
                    dialogHosts:dialogs,shadowRoots,
                    selectFilesVisible:signal('Select files'),
                    fileInputCount:inputs.length,fileInputs:inputs.slice(0,20)
                  },null,2);
                }
                """;
            var details=await page.EvaluateAsync<string>(script);
            var dir=Path.Combine(Environment.GetFolderPath(
                Environment.SpecialFolder.LocalApplicationData),
                "ZeroVideo","PublishingDiagnostics");
            Directory.CreateDirectory(dir);
            var filepath=Path.Combine(dir,
                "YouTube-Shorts-Upload-"+stage+"-"+
                DateTime.Now.ToString("yyyyMMdd-HHmmss-fff")+".txt");
            await File.WriteAllTextAsync(filepath,details);
            log?.Invoke("YouTube Shorts: upload-stage TXT diagnostic saved: "+filepath);
        }
        catch(Exception ex) when(ex is PlaywrightException or IOException or
            UnauthorizedAccessException or InvalidOperationException)
        {
            log?.Invoke("YouTube Shorts: upload-stage TXT diagnostic failed: "+
                ex.Message.Split((char)10)[0]);
        }
    }

    private static async Task<bool> AttachVideoAsync(
        IPage page,string path,Action<string>? log,CancellationToken ct)
    {
        // Playwright's SetInputFiles may transfer the entire MP4 via its
        // protocol. For large videos, attach a LOCAL path directly through
        // Chrome DevTools (DOM.setFileInputFiles with a remote objectId).
        // Unlike DOM.querySelectorAll(document), Runtime.evaluate can find
        // a file input INSIDE nested YouTube Studio shadow roots.
        const string fileInputExpression = """
            (() => {
              const roots=[document], candidates=[];
              for(let p=0;p<roots.length && p<150;p++){
                const root=roots[p];
                for(const input of root.querySelectorAll('input[type="file"]'))
                  candidates.push(input);
                for(const el of root.querySelectorAll('*'))
                  if(el.shadowRoot)roots.push(el.shadowRoot);
              }
              const insideUploadDialog = input => {
                for(let el=input;el;){
                  if(el.tagName?.toLowerCase()==='ytcp-uploads-dialog')
                    return true;
                  const root=el.getRootNode();
                  el=el.parentElement||(root && root.host)||null;
                }
                return false;
              };
              const isVideoInput = input => {
                const accept=(input.getAttribute('accept')||'').toLowerCase();
                return accept.includes('video') || accept.includes('.mp4');
              };
              const eligible=candidates.filter(input=>{
                const accept=(input.getAttribute('accept')||'').toLowerCase();
                const imageOnly=accept.includes('image')&&!isVideoInput(input);
                return !input.disabled && !imageOnly &&
                  (insideUploadDialog(input)||isVideoInput(input));
              });
              // No arbitrary first match; ambiguous file inputs must not
              // attach a video to a thumbnail/caption picker.
              return eligible.length===1?eligible[0]:null;
            })()
            """;
        var cdp=await page.Context.NewCDPSessionAsync(page);
        try
        {
            var lastLog="";
            for(var poll=0;poll<50;poll++)
            {
                ct.ThrowIfCancellationRequested();
                System.Text.Json.JsonElement? remote=null;
                try
                {
                    remote=await cdp.SendAsync("Runtime.evaluate",
                        new Dictionary<string,object>{
                            {"expression",fileInputExpression},
                            {"returnByValue",false},
                            {"objectGroup","zerovideo-shorts-filepicker"}
                        });
                    if(remote is null ||
                        !remote.Value.TryGetProperty("result",out var result) ||
                        !result.TryGetProperty("objectId",out var objectId))
                    {
                        if(poll==0||poll==24||poll==49)
                            log?.Invoke("YouTube Shorts: upload dialog visible, " +
                                "waiting for an unambiguous MP4 file input.");
                        await Task.Delay(350,ct);
                        continue;
                    }
                    var remoteId=objectId.GetString();
                    if(string.IsNullOrWhiteSpace(remoteId))
                        throw new InvalidOperationException(
                            "YouTube file input did not have an element object ID.");

                    // ONE attachment command. If the browser fails at this
                    // point, do not automatically retry an uncertain upload.
                    log?.Invoke("YouTube Shorts: located MP4 input (including " +
                        "nested Studio components); assigning local file once.");
                    await cdp.SendAsync("DOM.setFileInputFiles",
                        new Dictionary<string,object>{
                            {"files",new[]{path}},{"objectId",remoteId}
                        });
                    log?.Invoke("YouTube Shorts: MP4 selected via local " +
                        "Edge DevTools; waiting for Studio metadata fields.");
                    return true;
                }
                catch(PlaywrightException ex)
                {
                    lastLog=ex.Message.Split((char)10)[0];
                    log?.Invoke("YouTube Shorts: local file selection failed: "+
                        lastLog+". Do not retry an uncertain attachment.");
                    break;
                }
                catch(InvalidOperationException ex)
                {
                    lastLog=ex.Message;
                    log?.Invoke("YouTube Shorts: "+lastLog);
                    break;
                }
            }
            await SaveUploadStageDiagnosticAsync(page,"File-Input-Not-Selected",log);
            return false;
        }
        finally
        {
            try { await cdp.DetachAsync(); }
            catch(PlaywrightException) { /* Session may already be closed. */ }
        }
    }

    private static async Task<bool> FillMetadataAsync(
        IPage page,string title,string description,Action<string>? log,
        CancellationToken ct)
    {
        var dialog=page.Locator("ytcp-uploads-dialog");
        var editors=dialog.Locator("ytcp-social-suggestions-textbox #textbox");
        for(var poll=0;poll<60;poll++)
        {
            ct.ThrowIfCancellationRequested();
            if(await editors.CountAsync()>=2 &&
               await editors.Nth(0).IsVisibleAsync() &&
               await editors.Nth(1).IsVisibleAsync())
            {
                await editors.Nth(0).FillAsync(title,new(){Timeout=10000});
                await editors.Nth(1).FillAsync(description,new(){Timeout=10000});
                var actualTitle=(await editors.Nth(0).InnerTextAsync()).Trim();
                if(!string.Equals(actualTitle,title,StringComparison.Ordinal))
                {
                    log?.Invoke("YouTube Shorts: title did not read back exactly. Not submitting.");
                    return false;
                }
                log?.Invoke($"YouTube Shorts: title verified ({title.Length}/100 characters); description entered.");
                return true;
            }
            await Task.Delay(500,ct);
        }
        log?.Invoke("YouTube Shorts: title/description editors not visible.");
        await SaveEvidenceAsync(page,"Metadata-Fields-Missing",log);
        return false;
    }

    private static async Task<bool> ChooseNotMadeForKidsAsync(
        IPage page,Action<string>? log)
    {
        var dialog=page.Locator("ytcp-uploads-dialog");
        var choice=dialog.GetByText(
            new Regex(@"No,?\s+it'?s\s+not\s+made\s+for\s+kids",
                RegexOptions.IgnoreCase)).First;
        if(await choice.CountAsync()!=1 || !await choice.IsVisibleAsync())
        {
            log?.Invoke("YouTube Shorts: audience 'not made for kids' option missing.");
            await SaveEvidenceAsync(page,"Audience-Missing",log);
            return false;
        }
        await choice.ClickAsync(new(){Timeout=8000});
        log?.Invoke("YouTube Shorts: user-authorized audience selected: not made for kids.");
        return true;
    }

    private static async Task<bool> OpenVisibilityAsync(
        IPage page,Action<string>? log,CancellationToken ct)
    {
        var dialog=page.Locator("ytcp-uploads-dialog");
        var visibility=dialog.Locator("ytcp-video-visibility-select");
        for(var step=0;step<4;step++)
        {
            ct.ThrowIfCancellationRequested();
            if(await visibility.CountAsync()==1 && await visibility.IsVisibleAsync())
            {
                log?.Invoke("YouTube Shorts: reached Visibility step.");
                return true;
            }
            var next=dialog.Locator("#next-button").First;
            if(await next.CountAsync()!=1 || !await next.IsVisibleAsync() ||
               !await next.IsEnabledAsync())
            {
                log?.Invoke("YouTube Shorts: Next is not available. " +
                    "Review required YouTube Studio checks; no post submitted.");
                await SaveEvidenceAsync(page,"Wizard-Next-Blocked",log);
                return false;
            }
            await next.ClickAsync(new(){Timeout=10000});
            await Task.Delay(550,ct);
            log?.Invoke("YouTube Shorts: advanced upload wizard step "+(step+1)+".");
        }
        if(await visibility.CountAsync()==1 && await visibility.IsVisibleAsync())
            return true;
        await SaveEvidenceAsync(page,"Visibility-Missing",log);
        return false;
    }

    private static async Task<bool> ChoosePublicAsync(
        IPage page,Action<string>? log)
    {
        var visibility=page.Locator("ytcp-uploads-dialog ytcp-video-visibility-select");
        var radio=visibility.Locator(
            "tp-yt-paper-radio-button[name='PUBLIC'], " +
            "[role='radio'][name='PUBLIC']").First;
        if(await radio.CountAsync()!=1 || !await radio.IsVisibleAsync())
        {
            log?.Invoke("YouTube Shorts: the Public visibility radio was not found.");
            await SaveEvidenceAsync(page,"Public-Option-Missing",log);
            return false;
        }
        await radio.ClickAsync(new(){Timeout=7000});
        if((await radio.GetAttributeAsync("aria-checked"))!="true" &&
           (await radio.GetAttributeAsync("checked")) is null &&
           (await radio.GetAttributeAsync("selected")) is null)
        {
            log?.Invoke("YouTube Shorts: Public was clicked but not verified as selected.");
            await SaveEvidenceAsync(page,"Public-Not-Selected",log);
            return false;
        }
        log?.Invoke("YouTube Shorts: Public visibility selected and checked.");
        return true;
    }

    // Capture ONLY the YouTube scheduling widget and its floating picker
    // controls. No full-page text: titles/descriptions may contain dates and
    // must never be mistaken for a schedule control (TikTok regression).
    private static async Task SaveScheduleStageDiagnosticAsync(
        IPage page, string stage, Action<string>? log)
    {
        try
        {
            const string script = """
                () => {
                  const root=document.querySelector(
                    'ytcp-uploads-dialog ytcp-video-visibility-select');
                  const selectors=[
                    '#schedule-radio-button',
                    '[name="SCHEDULE"]',
                    '#datepicker-trigger',
                    '#time-of-day-trigger',
                    'ytcp-visibility-scheduler',
                    'ytcp-datetime-picker',
                    'ytcp-date-picker',
                    'ytcp-time-of-day-picker',
                    'tp-yt-paper-dialog',
                    '#done-button'
                  ];
                  const details=[];
                  for(const selector of selectors){
                    const scope=selector==='ytcp-date-picker' ||
                      selector==='ytcp-time-of-day-picker' ||
                      selector==='tp-yt-paper-dialog' ||
                      selector==='#done-button' ? document : root;
                    if(!scope)continue;
                    for(const el of [...scope.querySelectorAll(selector)].slice(0,6)){
                      const rect=el.getBoundingClientRect();
                      details.push({selector,tag:el.tagName,
                        visible:rect.width>0&&rect.height>0,
                        expanded:el.getAttribute('aria-expanded'),
                        checked:el.getAttribute('aria-checked'),
                        text:(el.innerText||'').trim().slice(0,110),
                        html:el.outerHTML.slice(0,1100)});
                    }
                  }
                  const inputs=[...document.querySelectorAll('input')]
                    .filter(el=>{
                      const r=el.getBoundingClientRect();
                      return r.width>0&&r.height>0 &&
                        (el.closest('ytcp-datetime-picker,ytcp-date-picker,'+
                          'ytcp-time-of-day-picker,tp-yt-paper-dialog')!=null);
                    }).slice(0,14).map(el=>({
                      type:el.type,placeholder:el.placeholder,
                      ariaLabel:el.getAttribute('aria-label'),
                      value:el.value,html:el.outerHTML.slice(0,550)
                    }));
                  return JSON.stringify({
                    pathname:location.pathname,
                    visibilityHostPresent:!!root,
                    controls:details,visibleScheduleInputs:inputs
                  },null,2);
                }
                """;
            var details=await page.EvaluateAsync<string>(script);
            var dir=Path.Combine(Environment.GetFolderPath(
                Environment.SpecialFolder.LocalApplicationData),
                "ZeroVideo","PublishingDiagnostics");
            Directory.CreateDirectory(dir);
            var name="YouTube-Shorts-Schedule-"+stage+"-"+
                DateTime.Now.ToString("yyyyMMdd-HHmmss-fff")+".txt";
            var path=Path.Combine(dir,name);
            await File.WriteAllTextAsync(path,details);
            log?.Invoke("YouTube Shorts: schedule controls diagnostic saved: "+path);
        }
        catch(Exception ex) when(ex is PlaywrightException or IOException or
                                    UnauthorizedAccessException)
        {
            log?.Invoke("YouTube Shorts: schedule diagnostic unavailable: "+
                ex.Message.Split((char)10)[0]);
        }
    }

    private static async Task<string> ReadScheduleControlAsync(ILocator control)
        => (await control.EvaluateAsync<string>(
            """
            el => {
              const values=[el.innerText,
                  el.getAttribute('aria-label'),
                  el.querySelector('input')?.value,
                  el.getAttribute('title'),
                  typeof el.value==='string'?el.value:''];
              return values.filter(v=>typeof v==='string'&&v.trim())
                  .map(v=>v.trim()).join(' | ');
            }
            """)).Trim();

    private static async Task<bool> ScheduleFieldsVisibleAsync(ILocator visibility)
    {
        var date=visibility.Locator("#datepicker-trigger");
        var time=visibility.Locator("#time-of-day-trigger");
        return await date.CountAsync()==1 && await time.CountAsync()==1 &&
            await date.IsVisibleAsync() && await time.IsVisibleAsync();
    }

    private static async Task<bool> ExpandScheduleCardAsync(
        IPage page,ILocator visibility,Action<string>? log,CancellationToken ct)
    {
        if(await ScheduleFieldsVisibleAsync(visibility))
        {
            log?.Invoke("YouTube Shorts: Schedule card already expanded.");
            return true;
        }

        var clicked=false;
        foreach(var css in YouTubeStudioControlPolicy.ScheduleCardSelectors)
        {
            ct.ThrowIfCancellationRequested();
            var card=visibility.Locator(css);
            if(await card.CountAsync()!=1 || !await card.IsVisibleAsync())
                continue;
            log?.Invoke("YouTube Shorts: opening Schedule CARD using '"+css+
                "' (not searching for a SCHEDULE radio name).");
            await card.ClickAsync(new(){Timeout=8000});
            clicked=true;
            break;
        }

        if(!clicked)
        {
            // Screenshot: the collapsed Schedule card has a visible heading
            // and chevron, even without a <radio name=SCHEDULE> element.
            // This text fallback is STRICTLY scoped within Visibility; it
            // cannot click the bottom upload Save/Publish button.
            var card=visibility.GetByText("Schedule",new(){Exact=true});
            if(await card.CountAsync()==1 && await card.IsVisibleAsync())
            {
                log?.Invoke("YouTube Shorts: opening Schedule card through its " +
                    "unique, Visibility-scoped heading.");
                await card.ClickAsync(new(){Timeout=8000});
                clicked=true;
            }
        }

        if(!clicked)
        {
            log?.Invoke("YouTube Shorts: collapsed Schedule card not found. " +
                "No date or final upload action attempted.");
            await SaveScheduleStageDiagnosticAsync(page,"Card-Not-Found",log);
            await SaveEvidenceAsync(page,"Schedule-Card-Not-Found",log);
            return false;
        }

        for(var poll=0;poll<48;poll++)
        {
            ct.ThrowIfCancellationRequested();
            if(await ScheduleFieldsVisibleAsync(visibility))
            {
                log?.Invoke("YouTube Shorts: Schedule card expanded; " +
                    "date and time controls are now visible.");
                return true;
            }
            if(poll<47)await Task.Delay(250,ct);
        }
        log?.Invoke("YouTube Shorts: Schedule card clicked but its date/time " +
            "controls did not appear. No submission.");
        await SaveScheduleStageDiagnosticAsync(page,"Card-Not-Expanded",log);
        await SaveEvidenceAsync(page,"Schedule-Card-Not-Expanded",log);
        return false;
    }

    private static async Task<bool> SetScheduledDateAsync(
        IPage page,ILocator visibility,DateTime target,
        Action<string>? log,CancellationToken ct)
    {
        var trigger=visibility.Locator("#datepicker-trigger");
        var shown=await ReadScheduleControlAsync(trigger);
        if(YouTubeStudioControlPolicy.MatchesScheduleDate(shown,target))
        {
            log?.Invoke("YouTube Shorts: schedule date already equals requested "+
                target.ToString("yyyy-MM-dd")+".");
            return true;
        }

        await trigger.ClickAsync(new(){Timeout=8000});
        log?.Invoke("YouTube Shorts: opened dedicated date dropdown.");
        var dateInputs=page.Locator(
            "ytcp-date-picker input:visible, " +
            "ytcp-date-picker tp-yt-paper-input input:visible");
        ILocator? input=null;
        for(var poll=0;poll<36;poll++)
        {
            ct.ThrowIfCancellationRequested();
            if(await dateInputs.CountAsync()==1 &&
                await dateInputs.First.IsVisibleAsync())
            {
                input=dateInputs.First;
                break;
            }
            if(poll<35)await Task.Delay(250,ct);
        }
        if(input is null)
        {
            log?.Invoke("YouTube Shorts: YouTube date popup did not expose a " +
                "unique editable input. No submission.");
            await SaveScheduleStageDiagnosticAsync(page,"Date-Input-Missing",log);
            await SaveEvidenceAsync(page,"Schedule-Date-Input-Missing",log);
            return false;
        }

        var dateString=target.ToString("MMM d, yyyy",
            System.Globalization.CultureInfo.GetCultureInfo("en-US"));
        await input.FillAsync(dateString,new(){Timeout=8000});
        await input.PressAsync("Enter",new(){Timeout=8000});
        log?.Invoke("YouTube Shorts: requested calendar date "+dateString+".");
        for(var poll=0;poll<24;poll++)
        {
            ct.ThrowIfCancellationRequested();
            shown=await ReadScheduleControlAsync(trigger);
            if(YouTubeStudioControlPolicy.MatchesScheduleDate(shown,target))
            {
                log?.Invoke("YouTube Shorts: date readback verified: "+shown+".");
                return true;
            }
            if(poll<23)await Task.Delay(250,ct);
        }
        log?.Invoke("YouTube Shorts: date did NOT commit; expected="+
            target.ToString("yyyy-MM-dd")+", displayed='"+shown+
            "'. Final Schedule disabled.");
        await SaveScheduleStageDiagnosticAsync(page,"Date-Not-Committed",log);
        await SaveEvidenceAsync(page,"Schedule-Date-Not-Committed",log);
        return false;
    }

    private static async Task<bool> SetScheduledTimeAsync(
        IPage page,ILocator visibility,DateTime target,
        Action<string>? log,CancellationToken ct)
    {
        var trigger=visibility.Locator("#time-of-day-trigger");
        var shown=await ReadScheduleControlAsync(trigger);
        if(YouTubeStudioControlPolicy.MatchesScheduleTime(shown,target))
        {
            log?.Invoke("YouTube Shorts: schedule time already equals requested "+
                target.ToString("HH:mm")+".");
            return true;
        }

        await trigger.ClickAsync(new(){Timeout=8000});
        log?.Invoke("YouTube Shorts: opened dedicated time dropdown.");
        var desired=target.ToString("h:mm tt",
            System.Globalization.CultureInfo.GetCultureInfo("en-US"));

        // Some Studio layouts expose an editable time input. Others have
        // 15-minute list options. Try only the time widget and popup.
        var edit=page.Locator(
            "ytcp-time-of-day-picker input:visible, " +
            "#time-of-day-trigger input:visible, " +
            "tp-yt-paper-dialog:visible input[aria-label*='Time' i]");
        if(await edit.CountAsync()==1 && await edit.First.IsVisibleAsync())
        {
            await edit.First.FillAsync(desired,new(){Timeout=8000});
            await edit.First.PressAsync("Enter",new(){Timeout=8000});
            log?.Invoke("YouTube Shorts: entered desired time "+desired+
                " in YouTube's time input.");
        }
        else
        {
            var options=page.Locator(
                "ytcp-time-of-day-picker tp-yt-paper-item:visible, " +
                "tp-yt-paper-dialog:visible tp-yt-paper-item:visible, " +
                "tp-yt-paper-dialog:visible [role='option']");
            var candidates=new List<ILocator>();
            var count=Math.Min(await options.CountAsync(),150);
            for(var i=0;i<count;i++)
            {
                ct.ThrowIfCancellationRequested();
                var option=options.Nth(i);
                if(!await option.IsVisibleAsync())continue;
                var label=(await option.InnerTextAsync()).Trim();
                if(label.Length>18)continue;
                if(YouTubeStudioControlPolicy.MatchesScheduleTime(label,target))
                    candidates.Add(option);
            }
            if(candidates.Count!=1)
            {
                log?.Invoke("YouTube Shorts: requested "+desired+
                    " is missing or ambiguous in the visible time options ("+
                    candidates.Count+" matches). Not scheduling at a wrong time.");
                await SaveScheduleStageDiagnosticAsync(page,"Time-Option-Missing",log);
                await SaveEvidenceAsync(page,"Schedule-Time-Option-Missing",log);
                return false;
            }
            await candidates[0].ClickAsync(new(){Timeout=8000});
            log?.Invoke("YouTube Shorts: selected exact time option "+desired+".");
        }

        for(var poll=0;poll<24;poll++)
        {
            ct.ThrowIfCancellationRequested();
            shown=await ReadScheduleControlAsync(trigger);
            if(YouTubeStudioControlPolicy.MatchesScheduleTime(shown,target))
            {
                log?.Invoke("YouTube Shorts: time readback verified: "+shown+".");
                return true;
            }
            if(poll<23)await Task.Delay(250,ct);
        }
        log?.Invoke("YouTube Shorts: time did NOT commit; expected="+
            target.ToString("HH:mm")+", displayed='"+shown+"'.");
        await SaveScheduleStageDiagnosticAsync(page,"Time-Not-Committed",log);
        await SaveEvidenceAsync(page,"Schedule-Time-Not-Committed",log);
        return false;
    }

    private static async Task<bool> ScheduleReadbackMatchesAsync(
        IPage page,ILocator visibility,DateTime target,
        Action<string>? log)
    {
        if(!await ScheduleFieldsVisibleAsync(visibility))
        {
            log?.Invoke("YouTube Shorts: Schedule fields disappeared before submit.");
            await SaveScheduleStageDiagnosticAsync(page,"Fields-Disappeared",log);
            return false;
        }
        var shownDate=await ReadScheduleControlAsync(
            visibility.Locator("#datepicker-trigger"));
        var shownTime=await ReadScheduleControlAsync(
            visibility.Locator("#time-of-day-trigger"));
        var ok=YouTubeStudioControlPolicy.MatchesScheduleDate(shownDate,target) &&
            YouTubeStudioControlPolicy.MatchesScheduleTime(shownTime,target);
        log?.Invoke("YouTube Shorts: final Schedule readback expected="+
            target.ToString("yyyy-MM-dd HH:mm")+"; date='"+shownDate+
            "'; time='"+shownTime+"'; verified="+ok+".");
        if(!ok)await SaveScheduleStageDiagnosticAsync(
            page,"Final-Readback-Mismatch",log);
        return ok;
    }

    private static async Task<bool> ChooseScheduleAsync(
        IPage page,DateTimeOffset target,Action<string>? log,CancellationToken ct)
    {
        var visibility=page.Locator("ytcp-uploads-dialog ytcp-video-visibility-select");
        if(await visibility.CountAsync()!=1 || !await visibility.IsVisibleAsync())
        {
            log?.Invoke("YouTube Shorts: Visibility scheduling widget unavailable.");
            await SaveScheduleStageDiagnosticAsync(page,"Visibility-Not-Ready",log);
            return false;
        }

        // YouTube's current interface calls this a Schedule CARD. The
        // previous code searched for name='SCHEDULE' on a radio and always
        // failed while the card was collapsed.
        if(!await ExpandScheduleCardAsync(page,visibility,log,ct))
            return false;

        var requested=target.LocalDateTime;
        if(!await SetScheduledDateAsync(page,visibility,requested,log,ct))
            return false;
        if(!await SetScheduledTimeAsync(page,visibility,requested,log,ct))
            return false;

        var confirmed=await ScheduleReadbackMatchesAsync(
            page,visibility,requested,log);
        if(confirmed)
            log?.Invoke("YouTube Shorts: date/time verified in YouTube Studio's " +
                "Schedule card. Confirm the Studio timezone is the intended one.");
        return confirmed;
    }

    private static async Task<string> SubmitOnceAsync(
        IPage page,DateTimeOffset? scheduledAt,Action<string>? log,
        CancellationToken ct)
    {
        var scheduled=scheduledAt.HasValue;
        var dialog=page.Locator("ytcp-uploads-dialog");
        var final=dialog.Locator("#done-button").First;
        if(await final.CountAsync()!=1 || !await final.IsVisibleAsync() ||
            !await final.IsEnabledAsync())
        {
            log?.Invoke("YouTube Shorts: final button missing or disabled. No submission attempted.");
            await SaveEvidenceAsync(page,"Final-Button-Missing",log);
            return "YouTube: NOT_SUBMITTED; final button missing or disabled.";
        }
        var label=(await final.InnerTextAsync()).Trim();
        // Screenshot showed "Saved as private" and a final "Save". A Save
        // click would preserve a private draft, NOT schedule the Short.
        // Require a literal "Schedule" for scheduled posts, or "Publish"
        // for instant public posts.
        if(!YouTubeStudioControlPolicy.IsExpectedFinalAction(scheduled,label))
        {
            log?.Invoke("YouTube Shorts: final button '"+label+
                "' is NOT the authorized "+(scheduled?"Schedule":"Publish")+
                " action. Refusing to save a private draft as if scheduled.");
            await SaveScheduleStageDiagnosticAsync(
                page,"Final-Button-Unexpected",log);
            await SaveEvidenceAsync(page,"Final-Button-Unexpected",log);
            return "YouTube: NOT_SUBMITTED; final button '"+label+
                "' does not match the requested publishing mode.";
        }
        if(scheduledAt.HasValue)
        {
            var visibility=dialog.Locator("ytcp-video-visibility-select");
            if(!await ScheduleReadbackMatchesAsync(
                page,visibility,scheduledAt.Value.LocalDateTime,log))
                return "YouTube: NOT_SUBMITTED; final date/time no longer " +
                    "matches this Short's assigned schedule.";
        }

        // Guard exactly-once semantics. Once attempted, even a browser error
        // is ambiguous and must not cause an automatic retry.
        log?.Invoke("YouTube Shorts: clicking the verified final '"+label+
            "' button ONCE; no automatic retries.");
        try
        {
            await final.ClickAsync(new(){Timeout=10000,NoWaitAfter=true});
        }
        catch(Exception ex) when(ex is PlaywrightException or TimeoutException)
        {
            log?.Invoke("YouTube Shorts: final click attempted; outcome uncertain: "+
                ex.Message.Split((char)10)[0]);
            await SaveEvidenceAsync(page,"Final-Click-Uncertain",log);
            return "YouTube: SUBMISSION_ATTEMPTED; final click uncertain. " +
                "Check YouTube Studio before trying again.";
        }

        var receipt=page.GetByText(new Regex(
            scheduled
                ? @"(?:video\s+scheduled|scheduled\s+for|successfully\s+scheduled)"
                : @"(?:video\s+published|published\s+successfully|your\s+video\s+is\s+live)",
            RegexOptions.IgnoreCase));
        for(var poll=0;poll<24;poll++)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                if(await receipt.CountAsync()>0 && await receipt.First.IsVisibleAsync())
                {
                    log?.Invoke("YouTube Shorts: explicit confirmation displayed.");
                    return "YouTube: SUBMISSION_CONFIRMED; "+
                        (scheduled?"scheduled":"published")+".";
                }
            }
            catch(PlaywrightException) {}
            await Task.Delay(500,ct);
        }
        log?.Invoke("YouTube Shorts: final click performed once, but no explicit " +
            "confirmation was detected. Verify Studio before retrying.");
        await SaveEvidenceAsync(page,"Confirmation-Unknown",log);
        return "YouTube: SUBMISSION_ATTEMPTED; confirmation unavailable. " +
            "Review YouTube Studio Content before retrying.";
    }

    public async Task<string> PublishAsync(
        ZeroVideoSettings settings,string videoPath,string title,string description,
        bool confirmNotForKids,DateTimeOffset? slot,Action<string>? log,
        CancellationToken ct)
    {
        var metadataError=YouTubeShortsPolicy.ValidateMetadata(title,description);
        if(metadataError is not null)return "YouTube: NOT_SUBMITTED; "+metadataError;
        if(!confirmNotForKids)
            return "YouTube: NOT_SUBMITTED; confirm the videos are not made for kids.";
        var videoError=await YouTubeShortsPolicy.ValidateVideoAsync(
            videoPath,settings.FfprobePath,ct);
        if(videoError is not null)return "YouTube: NOT_SUBMITTED; "+videoError;
        if(slot.HasValue && slot.Value<=DateTimeOffset.Now.AddMinutes(20))
            return "YouTube: NOT_SUBMITTED; scheduled date must be in the future.";

        await browser.EnsureStartedAsync(settings);
        // Each video uses a fresh tab, with the existing authenticated Edge
        // profile. No state from the previous YouTube or TikTok upload is reused.
        var page=await browser.Context.NewPageAsync();
        var stage="Studio-Dashboard";
        try
        {
            await page.GotoAsync("https://studio.youtube.com/",new(){
                WaitUntil=WaitUntilState.DOMContentLoaded,Timeout=90000
            });
            if(!Uri.TryCreate(page.Url,UriKind.Absolute,out var address) ||
               !address.Host.Equals("studio.youtube.com",
                   StringComparison.OrdinalIgnoreCase))
                return "YouTube: NOT_SUBMITTED; sign in to YouTube Studio in the dedicated Edge profile first.";

            log?.Invoke("YouTube Shorts: Studio dashboard loaded at "+
                page.Url+". Looking for the Create toolbar control.");
            stage="Create-Menu";
            if(!await OpenCreateMenuAsync(page,log,ct))
                return "YouTube: NOT_SUBMITTED; Studio Create control not found. " +
                    "You may already be signed in. See Create-control diagnostics.";
            stage="Upload-Videos-Menu";
            if(!await OpenUploadVideosAsync(page,log,ct))
                return "YouTube: NOT_SUBMITTED; Create opened, but Upload videos " +
                    "menu item was not found. See the Upload-Menu diagnostic.";
            stage="Upload-Picker";
            log?.Invoke("YouTube Shorts: stage=upload-picker-ready; " +
                "waiting for visible Select files control (not dialog host).");
            if(!await WaitForUploadPickerAsync(page,log,ct))
                return "YouTube: NOT_SUBMITTED; upload picker not visibly ready. " +
                    "See YouTube-Shorts-Upload-Picker diagnostics.";

            stage="Attach-MP4";
            log?.Invoke("YouTube Shorts: stage=attach-mp4.");
            if(!await AttachVideoAsync(page,videoPath,log,ct))
            {
                await SaveEvidenceAsync(page,"File-Input-Missing",log);
                return "YouTube: NOT_SUBMITTED; MP4 could not be selected. " +
                    "See YouTube-Shorts-Upload-File-Input-Not-Selected diagnostics.";
            }
            stage="Fill-Metadata";
            if(!await FillMetadataAsync(page,title,description,log,ct))
                return "YouTube: NOT_SUBMITTED; title or description could not be verified.";
            stage="Audience";
            if(!await ChooseNotMadeForKidsAsync(page,log))
                return "YouTube: NOT_SUBMITTED; audience option not confirmed.";
            stage="Visibility-Wizard";
            if(!await OpenVisibilityAsync(page,log,ct))
                return "YouTube: NOT_SUBMITTED; visibility setup not ready.";
            stage="Visibility-Selection";
            var visibilityOk=slot.HasValue
                ? await ChooseScheduleAsync(page,slot.Value,log,ct)
                : await ChoosePublicAsync(page,log);
            if(!visibilityOk)
                return "YouTube: NOT_SUBMITTED; visibility/date/time not verified.";
            stage="Final-Submission";
            return await SubmitOnceAsync(page,slot,log,ct);
        }
        catch(OperationCanceledException){throw;}
        catch(Exception ex) when(ex is PlaywrightException or InvalidOperationException
                                    or TimeoutException)
        {
            log?.Invoke("YouTube Shorts: failure at stage="+stage+"; "+
                ex.Message[..Math.Min(1200,ex.Message.Length)]);
            await SaveUploadStageDiagnosticAsync(page,
                "Workflow-Failed-"+stage,log);
            await SaveEvidenceAsync(page,"Workflow-Interrupted-"+stage,log);
            // Earlier stages cannot publish; an exception once the final
            // submission stage is entered must be considered uncertain.
            return stage=="Final-Submission"
                ? "YouTube: SUBMISSION_ATTEMPTED; final-stage outcome uncertain. " +
                    "Check YouTube Studio before retrying."
                : "YouTube: NOT_SUBMITTED; failed at "+stage+
                    ". Check the YouTube-Shorts-Upload-Workflow-Failed-*.txt diagnostic.";
        }
    }

    // The existing Shorts path above is intentionally unchanged. The Flow
    // Scheduler is a separate long-form entry point using the same verified
    // Studio controls, with its own thumbnail, tags and channel guard.
    public async Task<string> PublishFlowVideoAsync(
        ZeroVideoSettings settings, string expectedChannel, string videoPath,
        string title, string description, string tags, string thumbnailPath,
        DateTimeOffset slot, Action<string>? log, CancellationToken ct)
    {
        var metadataError = YouTubeShortsPolicy.ValidateMetadata(title, description);
        if (metadataError is not null) return "YouTube: NOT_SUBMITTED; " + metadataError.Replace("Shorts", "video");
        if (!File.Exists(videoPath) || new FileInfo(videoPath).Length == 0 ||
            !videoPath.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase))
            return "YouTube: NOT_SUBMITTED; completed MP4 required.";
        if (!File.Exists(thumbnailPath) ||
            new FileInfo(thumbnailPath).Length == 0 ||
            !new[] { ".png", ".jpg", ".jpeg" }.Contains(Path.GetExtension(thumbnailPath), StringComparer.OrdinalIgnoreCase))
            return "YouTube: NOT_SUBMITTED; custom PNG/JPG thumbnail must exist and be non-empty.";
        if (string.IsNullOrWhiteSpace(tags) || tags.Length > 500 || slot <= DateTimeOffset.Now.AddMinutes(20) ||
            slot.Offset != YouTubeFlowSchedulePolicy.Offset ||
            TimeZoneInfo.Local.GetUtcOffset(slot) != YouTubeFlowSchedulePolicy.Offset)
            return "YouTube: NOT_SUBMITTED; invalid tags, future schedule or Windows timezone.";
        await browser.EnsureStartedAsync(settings);
        var page = await browser.Context.NewPageAsync();
        var stage = "Channel";
        try
        {
            await page.GotoAsync("https://studio.youtube.com/", new() { WaitUntil = WaitUntilState.DOMContentLoaded, Timeout = 90000 });
            var actualChannel = "";
            for (var i = 0; i < 100; i++)
            {
                ct.ThrowIfCancellationRequested();
                actualChannel = YouTubeFlowChannelReader.ChannelFromUrl(page.Url);
                if (actualChannel.Length > 0) break;
                await Task.Delay(250, ct);
            }
            if (actualChannel != expectedChannel)
                return "YouTube: NOT_SUBMITTED; signed-in channel changed. Refresh channel schedule.";
            stage = "Create";
            if (!await OpenCreateMenuAsync(page, log, ct) ||
                !await OpenUploadVideosAsync(page, log, ct) ||
                !await WaitForUploadPickerAsync(page, log, ct))
                return "YouTube: NOT_SUBMITTED; Studio upload picker not ready.";
            stage = "Attach video";
            if (!await AttachVideoAsync(page, videoPath, log, ct))
                return "YouTube: NOT_SUBMITTED; video could not be selected.";
            stage = "Title and description";
            if (!await FillMetadataAsync(page, title, description, log, ct))
                return "YouTube: NOT_SUBMITTED; metadata editors not verified.";
            var editors = page.Locator("ytcp-uploads-dialog ytcp-social-suggestions-textbox #textbox");
            if (await editors.CountAsync() < 2 ||
                NormalizeFlowText(await editors.Nth(1).InnerTextAsync()) != NormalizeFlowText(description))
                return "YouTube: NOT_SUBMITTED; description and hashtags did not read back.";
            stage = "Custom thumbnail";
            if (!await UploadFlowThumbnailAsync(page, thumbnailPath, log, ct))
                return "YouTube: NOT_SUBMITTED; custom thumbnail could not be verified. Check Studio and channel verification.";
            stage = "Audience";
            if (!await ChooseNotMadeForKidsAsync(page, log))
                return "YouTube: NOT_SUBMITTED; not-made-for-kids selection could not be confirmed.";
            stage = "Tags";
            if (!await FillFlowTagsAsync(page, tags, log, ct))
                return "YouTube: NOT_SUBMITTED; search tags could not be read back exactly.";
            stage = "Visibility";
            if (!await OpenVisibilityAsync(page, log, ct))
                throw new InvalidOperationException("Could not reach the Visibility step.");
            stage = "Schedule date/time";
            await ChooseFlowScheduleAsync(page, slot, log, ct);
            if (slot <= DateTimeOffset.Now.AddMinutes(20))
                return "YouTube: NOT_SUBMITTED; the assigned time is now too close. Review the private draft.";
            ct.ThrowIfCancellationRequested();
            stage = "Final submission";
            // No waiting for copyright/initial checks. Click Schedule as
            // soon as Studio enables it and the requested fields read back.
            return await SubmitFlowScheduleAsync(page, slot, log, ct);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) when (ex is PlaywrightException or InvalidOperationException or TimeoutException or IOException)
        {
            log?.Invoke("YouTube Flow Scheduler stopped at " + stage + ": " + ex.Message);
            await SaveUploadStageDiagnosticAsync(page, "Flow-" + stage.Replace(' ', '-'), log);
            await SaveEvidenceAsync(page, "Flow-" + stage.Replace(' ', '-'), log);
            return stage == "Final submission"
                ? "YouTube: SUBMISSION_ATTEMPTED; final outcome uncertain. Check Studio before retrying."
                : "YouTube: NOT_SUBMITTED; failed at " + stage + ": " + ex.Message.Split('\n')[0] + ". A private draft may remain.";
        }
    }

    private static readonly Regex FlowClock = new(@"^\s*\d{1,2}:\d{2}\s*(?:AM|PM)?\s*$", RegexOptions.IgnoreCase);
    private static readonly Regex FlowDate = new(@"^\s*(?:[A-Za-z]{3,9}\s+\d{1,2},?\s+\d{4}|\d{4}-\d{2}-\d{2}|\d{1,2}/\d{1,2}/\d{4})\s*$", RegexOptions.IgnoreCase);

    private static async Task<ILocator?> UniqueVisibleFlowControlAsync(ILocator root, string[] selectors)
    {
        foreach (var selector in selectors)
        {
            var controls = root.Locator(selector);
            var visible = new List<ILocator>();
            for (var i = 0; i < await controls.CountAsync(); i++)
                if (await controls.Nth(i).IsVisibleAsync()) visible.Add(controls.Nth(i));
            if (visible.Count == 1) return visible[0];
        }
        return null;
    }

    private static async Task<ILocator?> FlowTimeInputAsync(ILocator visibility)
    {
        var known = await UniqueVisibleFlowControlAsync(visibility, [
            "input#time-of-day-trigger", "#time-of-day-trigger input",
            "ytcp-time-of-day-picker input", "ytcp-datetime-picker input[type=time]",
            "input[type=time]", "input[aria-label='Time' i]", "input[aria-label='Schedule time' i]",
            "input[placeholder='Time' i]", "input[placeholder*='hh:mm' i]"
        ]);
        if (known is not null && await known.IsEditableAsync()) return known;

        // Current Studio uses an ordinary editable textbox with a displayed
        // time, not necessarily a dropdown or the old time-of-day trigger ID.
        var inputs = visibility.Locator("input:visible");
        var candidates = new List<ILocator>();
        for (var i = 0; i < await inputs.CountAsync(); i++)
        {
            var input = inputs.Nth(i);
            if (await input.IsEditableAsync() && FlowClock.IsMatch(await input.InputValueAsync()))
                candidates.Add(input);
        }
        return candidates.Count == 1 ? candidates[0] : null;
    }

    private static async Task<ILocator?> FlowDateControlAsync(ILocator visibility)
    {
        var known = await UniqueVisibleFlowControlAsync(visibility, [
            "input#datepicker-trigger", "#datepicker-trigger input", "#datepicker-trigger",
            "ytcp-datetime-picker input[type=date]", "input[type=date]",
            "input[aria-label='Date' i]", "input[aria-label='Schedule date' i]",
            "button[aria-label*='date' i]", "[role=button][aria-label*='date' i]"
        ]);
        if (known is not null) return known;
        var inputs = visibility.Locator("input:visible");
        var candidates = new List<ILocator>();
        for (var i = 0; i < await inputs.CountAsync(); i++)
            if (FlowDate.IsMatch(await inputs.Nth(i).InputValueAsync())) candidates.Add(inputs.Nth(i));
        if (candidates.Count == 1) return candidates[0];
        var labels = visibility.GetByText(FlowDate);
        var visible = new List<ILocator>();
        for (var i = 0; i < await labels.CountAsync(); i++)
            if (await labels.Nth(i).IsVisibleAsync()) visible.Add(labels.Nth(i));
        return visible.Count == 1 ? visible[0] : null;
    }

    private static async Task<string> ReadFlowFieldAsync(ILocator field)
    {
        // Actual live input value takes precedence over wrapper text, which
        // can contain an obsolete default value or a hidden placeholder.
        return (await field.EvaluateAsync<string>(
            """
            el => {
              const nodes=[el];
              for(let i=0;i<nodes.length;i++){
                const n=nodes[i];
                for(const c of n.children||[])nodes.push(c);
                if(n.shadowRoot)for(const c of n.shadowRoot.children)nodes.push(c);
              }
              const live=nodes.find(n=>n.tagName==='INPUT'&&n.getBoundingClientRect().width>0&&n.getBoundingClientRect().height>0&&typeof n.value==='string'&&n.value.trim());
              return (live?.value || (typeof el.value==='string'?el.value:'') || el.innerText || el.getAttribute('aria-label') || el.getAttribute('title') || '').trim();
            }
            """)).Replace('\u202f',' ').Replace('\u00a0',' ').Trim();
    }

    private static async Task<(ILocator? Date, ILocator? Time)> FlowScheduleFieldsAsync(ILocator visibility)
    {
        var date = await FlowDateControlAsync(visibility);
        var time = await FlowTimeInputAsync(visibility) ??
            await UniqueVisibleFlowControlAsync(visibility, [
                "#time-of-day-trigger", "ytcp-time-of-day-picker #trigger",
                "ytcp-datetime-picker [aria-label='Time' i]"
            ]);
        if (time is null)
        {
            var labels = visibility.GetByText(FlowClock);
            var visible = new List<ILocator>();
            for (var i = 0; i < await labels.CountAsync(); i++)
                if (await labels.Nth(i).IsVisibleAsync()) visible.Add(labels.Nth(i));
            if (visible.Count == 1) time = visible[0];
        }
        return (date, time);
    }

    private static async Task<bool> FlowScheduleReadbackAsync(ILocator visibility, DateTime target, Action<string>? log, bool report = false)
    {
        var (date, time) = await FlowScheduleFieldsAsync(visibility);
        if (date is null || time is null) return false;
        var actualDate = await ReadFlowFieldAsync(date);
        var actualTime = await ReadFlowFieldAsync(time);
        var ok = YouTubeStudioControlPolicy.MatchesScheduleDate(actualDate, target) &&
            YouTubeStudioControlPolicy.MatchesScheduleTime(actualTime, target);
        if (report) log?.Invoke($"YouTube Flow schedule readback: date='{actualDate}', time='{actualTime}', expected={target:yyyy-MM-dd HH:mm}, verified={ok}.");
        return ok;
    }

    private static async Task CommitFlowInputAsync(ILocator input, string value, bool typeKeys)
    {
        await input.ClickAsync(new() { Timeout = 8000 });
        if (typeKeys)
        {
            await input.PressAsync("Control+a", new() { Timeout = 8000 });
            await input.PressSequentiallyAsync(value, new() { Delay = 35, Timeout = 8000 });
        }
        else await input.FillAsync(value, new() { Timeout = 8000 });
        // Studio's Polymer inputs commit on change/blur. Enter alone can
        // leave its internal time at midnight or open an unrelated picker.
        await input.PressAsync("Tab", new() { Timeout = 8000 });
    }

    private static async Task SetFlowDateAsync(IPage page, ILocator visibility, DateTime target, Action<string>? log, CancellationToken ct)
    {
        var field = await FlowDateControlAsync(visibility) ??
            throw new InvalidOperationException("The expanded Schedule card has no identifiable date field.");
        if (YouTubeStudioControlPolicy.MatchesScheduleDate(await ReadFlowFieldAsync(field), target)) return;
        var desired = target.ToString("MMM d, yyyy", System.Globalization.CultureInfo.GetCultureInfo("en-US"));
        if (await field.EvaluateAsync<bool>("el => el.tagName==='INPUT' && !el.readOnly && !el.disabled"))
        {
            var type = await field.GetAttributeAsync("type");
            await CommitFlowInputAsync(field, type == "date" ? target.ToString("yyyy-MM-dd") : desired, false);
        }
        else
        {
            await field.ClickAsync(new() { Timeout = 8000 });
            ILocator? input = null;
            for (var poll = 0; poll < 32; poll++)
            {
                ct.ThrowIfCancellationRequested();
                foreach (var css in new[] { "ytcp-date-picker input:visible", "ytcp-datepicker input:visible",
                    "tp-yt-paper-dialog:visible input[aria-label*='Date' i]",
                    "ytcp-uploads-dialog input[type=date]:visible" })
                {
                    var match = page.Locator(css);
                    if (await match.CountAsync() == 1 && await match.IsEditableAsync()) { input = match; break; }
                }
                if (input is not null) break;
                await Task.Delay(250, ct);
            }
            if (input is null)
                throw new InvalidOperationException("Studio's date popup did not expose an editable date field.");
            var type = await input.GetAttributeAsync("type");
            await input.FillAsync(type == "date" ? target.ToString("yyyy-MM-dd") : desired, new() { Timeout = 8000 });
            await input.PressAsync("Enter", new() { Timeout = 8000 });
        }
        for (var poll = 0; poll < 24; poll++)
        {
            ct.ThrowIfCancellationRequested();
            var readback = await FlowDateControlAsync(visibility);
            if (readback is not null && YouTubeStudioControlPolicy.MatchesScheduleDate(await ReadFlowFieldAsync(readback), target))
            {
                log?.Invoke("YouTube Flow: date committed: " + desired);
                return;
            }
            await Task.Delay(250, ct);
        }
        throw new InvalidOperationException("Studio did not commit date " + desired + ".");
    }

    private static async Task<bool> FlowTimeMenuOpenAsync(IPage page, ILocator visibility)
    {
        // The visible quarter-hour choices identify the real time popup,
        // including Studio versions that render it outside the input host.
        // Do not mistake the current textbox value for an open option.
        var choices = page.GetByText(new Regex(@"^\s*\d{1,2}:(?:00|15|30|45)\s*(?:AM|PM)\s*$", RegexOptions.IgnoreCase));
        var distinct = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < await choices.CountAsync(); i++)
        {
            var option = choices.Nth(i);
            if (!await option.IsVisibleAsync()) continue;
            var label = (await option.InnerTextAsync()).Trim();
            if (FlowClock.IsMatch(label)) distinct.Add(label);
            if (distinct.Count >= 2) return true;
        }
        var input = await FlowTimeInputAsync(visibility);
        return input is not null && await input.EvaluateAsync<bool>(
            """
            el => {
                for(let n=el;n;n=n.parentElement||n.getRootNode()?.host||null){
                    if(n.getAttribute('aria-expanded')==='true' &&
                       (n===el || /time|combobox|dropdown/i.test([n.localName,n.id,n.getAttribute('role')].join(' ')))) return true;
                    if(n.localName==='ytcp-video-visibility-select')break;
                }
                return false;
            }
            """);
    }

    private static async Task<bool> CloseFlowTimeMenuAsync(IPage page, ILocator visibility, DateTime target, Action<string>? log, CancellationToken ct)
    {
        if (!await FlowTimeMenuOpenAsync(page, visibility)) return true;
        // Enter normally closes the menu. If this Studio build keeps the
        // dropdown open, select the exact matching quarter-hour entry.
        var desired = target.ToString("h:mm tt", System.Globalization.CultureInfo.GetCultureInfo("en-US"));
        var labels = page.GetByText(new Regex(@"^\s*" + Regex.Escape(desired).Replace(@"\ ", @"\s*").Replace(" ", @"\s*") + @"\s*$", RegexOptions.IgnoreCase));
        var options = new List<ILocator>();
        for (var i = 0; i < await labels.CountAsync(); i++)
        {
            var option = labels.Nth(i);
            if (!await option.IsVisibleAsync()) continue;
            if (await option.EvaluateAsync<bool>(
                "el => !el.matches('input,textarea') && !el.closest('button#done-button,ytcp-button#done-button')")) options.Add(option);
        }
        if (options.Count == 1)
        {
            await options[0].ScrollIntoViewIfNeededAsync(new() { Timeout = 5000 });
            await options[0].ClickAsync(new() { Timeout = 5000 });
            log?.Invoke("YouTube Flow: selected exact time from the still-open dropdown: " + desired);
        }
        // Click non-interactive schedule text, not another dropdown or the
        // final action. A first outside click must never be mistaken for a
        // successful Schedule click.
        if (await FlowTimeMenuOpenAsync(page, visibility))
        {
            var heading = visibility.GetByText("Schedule as public", new() { Exact = true });
            if (await heading.CountAsync() == 1 && await heading.IsVisibleAsync())
                await heading.ClickAsync(new() { Timeout = 5000 });
            else
            {
                var input = await FlowTimeInputAsync(visibility);
                if (input is not null) await input.PressAsync("Escape", new() { Timeout = 5000 });
            }
        }
        for (var poll = 0; poll < 12; poll++)
        {
            ct.ThrowIfCancellationRequested();
            if (!await FlowTimeMenuOpenAsync(page, visibility)) return true;
            await Task.Delay(200, ct);
        }
        return false;
    }

    private static async Task CommitFlowTimeInputAsync(IPage page, ILocator visibility, ILocator input,
        string value, DateTime target, bool typeKeys, Action<string>? log, CancellationToken ct)
    {
        await input.ClickAsync(new() { Timeout = 8000 });
        if (typeKeys)
        {
            await input.PressAsync("Control+a", new() { Timeout = 8000 });
            await input.PressSequentiallyAsync(value, new() { Delay = 35, Timeout = 8000 });
        }
        else await input.FillAsync(value, new() { Timeout = 8000 });
        // The editable clock is a combobox. Tab can move focus to one of
        // its options while leaving the typed value uncommitted.
        await input.PressAsync("Enter", new() { Timeout = 8000 });
        log?.Invoke("YouTube Flow: pressed Enter to commit the schedule time.");
        await Task.Delay(300, ct);
        if (!await CloseFlowTimeMenuAsync(page, visibility, target, log, ct))
            throw new InvalidOperationException("The time dropdown remained open after Enter.");
        // The closed popup and a fresh DOM readback are mandatory before
        // Schedule; a visible draft textbox alone is insufficient evidence.
    }

    internal static async Task SetFlowTimeAsync(IPage page, ILocator visibility, DateTime target, Action<string>? log, CancellationToken ct)
    {
        var desired = target.ToString("h:mm tt", System.Globalization.CultureInfo.GetCultureInfo("en-US"));
        var (_, initial) = await FlowScheduleFieldsAsync(visibility);
        if (initial is not null && YouTubeStudioControlPolicy.MatchesScheduleTime(await ReadFlowFieldAsync(initial), target) &&
            !await FlowTimeMenuOpenAsync(page, visibility)) return;
        for (var attempt = 0; attempt < 3; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            var input = await FlowTimeInputAsync(visibility);
            if (input is not null)
            {
                var type = await input.GetAttributeAsync("type");
                var value = type == "time" ? target.ToString("HH:mm") : desired;
                log?.Invoke("YouTube Flow: setting editable time field to " + value + " (attempt " + (attempt + 1) + ").");
                try { await CommitFlowTimeInputAsync(page, visibility, input, value, target, attempt > 0 && type != "time", log, ct); }
                catch (PlaywrightException ex) { log?.Invoke("Time field rerendered: " + ex.Message.Split('\n')[0]); }
            }
            else
            {
                var (_, trigger) = await FlowScheduleFieldsAsync(visibility);
                if (trigger is null) throw new InvalidOperationException("The Schedule card has no identifiable time control.");
                await trigger.ClickAsync(new() { Timeout = 8000 });
                // Some Studio versions still use a floating time picker.
                var popupInput = page.Locator("ytcp-time-of-day-picker input:visible, tp-yt-paper-dialog:visible input[aria-label*='Time' i]");
                if (await popupInput.CountAsync() == 1 && await popupInput.IsEditableAsync())
                    await CommitFlowTimeInputAsync(page, visibility, popupInput, desired, target, attempt > 0, log, ct);
                else
                {
                    var options = page.Locator("ytcp-time-of-day-picker tp-yt-paper-item:visible, tp-yt-paper-dialog:visible [role=option], tp-yt-paper-dialog:visible tp-yt-paper-item:visible");
                    var matches = new List<ILocator>();
                    for (var i = 0; i < await options.CountAsync(); i++)
                    {
                        var option = options.Nth(i);
                        var label = (await option.InnerTextAsync()).Trim();
                        if (FlowClock.IsMatch(label) && YouTubeStudioControlPolicy.MatchesScheduleTime(label, target)) matches.Add(option);
                    }
                    if (matches.Count != 1)
                        throw new InvalidOperationException("No unique " + desired + " time option appeared in Studio.");
                    await matches[0].ClickAsync(new() { Timeout = 8000 });
                }
            }
            for (var poll = 0; poll < 12; poll++)
            {
                ct.ThrowIfCancellationRequested();
                var (_, time) = await FlowScheduleFieldsAsync(visibility);
                if (time is not null && !await FlowTimeMenuOpenAsync(page, visibility) &&
                    YouTubeStudioControlPolicy.MatchesScheduleTime(await ReadFlowFieldAsync(time), target))
                {
                    log?.Invoke("YouTube Flow: time committed, dropdown closed and verified: " + desired);
                    return;
                }
                await Task.Delay(250, ct);
            }
        }
        throw new InvalidOperationException("Studio did not commit the requested time " + desired + ".");
    }

    private static async Task VerifyFlowTimezoneAsync(IPage page, ILocator visibility, Action<string>? log, CancellationToken ct)
    {
        var offset = await page.EvaluateAsync<int>("() => new Date().getTimezoneOffset()");
        if (offset != -480) throw new InvalidOperationException("Browser timezone is not Philippine time (UTC+08:00).");
        var button = await UniqueVisibleFlowControlAsync(visibility, [
            "#timezone-trigger", "#time-zone-trigger", "button[aria-label='Time zone' i]",
            "[role=button][aria-label='Time zone' i]"
        ]);
        if (button is null)
        {
            var text = visibility.GetByText("Time zone", new() { Exact = true });
            if (await text.CountAsync() == 1 && await text.IsVisibleAsync()) button = text;
        }
        var details = button is null ? "" : await button.EvaluateAsync<string>(
            "el => [el.innerText,el.getAttribute('title'),el.getAttribute('aria-label'),el.getAttribute('data-tooltip')].filter(Boolean).join(' ')");
        if (YouTubeFlowSchedulePolicy.IsPhilippineTimeZone(details)) return;
        if (Regex.IsMatch(details, @"(?:GMT|UTC)\s*[+-]\s*\d", RegexOptions.IgnoreCase))
            throw new InvalidOperationException("Studio time zone does not match Philippine time: " + details);
        // In the current Studio UI, the button says only 'Time zone' when
        // using the browser's local timezone. Check hover information as
        // well; do not confuse the absence of printed GMT with a failure.
        if (button is not null)
        {
            await button.HoverAsync(new() { Timeout = 5000 });
            await Task.Delay(650, ct);
            var tips = page.Locator("tp-yt-paper-tooltip:visible, [role=tooltip]:visible, ytcp-tooltip:visible");
            for (var i = 0; i < await tips.CountAsync(); i++)
            {
                var hint = (await tips.Nth(i).InnerTextAsync()).Trim();
                if (YouTubeFlowSchedulePolicy.IsPhilippineTimeZone(hint)) return;
                if (Regex.IsMatch(hint, @"(?:GMT|UTC)\s*[+-]\s*\d", RegexOptions.IgnoreCase))
                    throw new InvalidOperationException("Studio time zone does not match Philippine time: " + hint);
            }
            await page.Mouse.MoveAsync(1, 1);
        }
        log?.Invoke("YouTube Flow: Studio shows the local Time zone control; browser/Windows are UTC+08:00. Exact scheduled time will also be verified in Content after submission.");
    }

    private static async Task ChooseFlowScheduleAsync(IPage page, DateTimeOffset slot, Action<string>? log, CancellationToken ct)
    {
        var visibility = page.Locator("ytcp-uploads-dialog ytcp-video-visibility-select:visible");
        if (await visibility.CountAsync() != 1)
            throw new InvalidOperationException("Studio Visibility widget was not found.");
        var (date, time) = await FlowScheduleFieldsAsync(visibility);
        if (date is null || time is null)
        {
            var heading = visibility.GetByText("Schedule", new() { Exact = true });
            if (await heading.CountAsync() != 1 || !await heading.IsVisibleAsync())
                throw new InvalidOperationException("Could not locate the Schedule card.");
            await heading.ClickAsync(new() { Timeout = 8000 });
            for (var poll = 0; poll < 40; poll++)
            {
                ct.ThrowIfCancellationRequested();
                (date, time) = await FlowScheduleFieldsAsync(visibility);
                if (date is not null && time is not null) break;
                await Task.Delay(250, ct);
            }
        }
        if (date is null || time is null)
            throw new InvalidOperationException("Schedule card is open but date/time fields could not be identified.");
        var requested = slot.ToOffset(YouTubeFlowSchedulePolicy.Offset).DateTime;
        await VerifyFlowTimezoneAsync(page, visibility, log, ct);
        await SetFlowDateAsync(page, visibility, requested, log, ct);
        await SetFlowTimeAsync(page, visibility, requested, log, ct);
        if (!await FlowScheduleReadbackAsync(visibility, requested, log, true))
        {
            await SaveScheduleStageDiagnosticAsync(page, "Flow-Final-Readback-Mismatch", log);
            throw new InvalidOperationException("Studio's committed date/time does not match " + requested.ToString("yyyy-MM-dd HH:mm") + ".");
        }
    }

    // The live notice uses a custom Studio dialog. Match the meaningful
    // words, not the apostrophe, exact heading layout, or dialog ancestry.
    private static ILocator FlowCheckingNoticeHeading(IPage page) =>
        page.GetByText(new Regex(@"still\s+checking\s+your\s+content", RegexOptions.IgnoreCase));

    private static async Task<bool> FlowCheckingNoticeVisibleAsync(IPage page)
    {
        var heading = FlowCheckingNoticeHeading(page);
        for (var i = 0; i < await heading.CountAsync(); i++)
            if (await heading.Nth(i).IsVisibleAsync()) return true;
        return false;
    }

    private static async Task<ILocator?> FindFlowCheckingAcknowledgementAsync(IPage page)
    {
        // Only called after the verified Schedule click. Prefer the actual
        // visible button/label rather than depending on a particular modal
        // tag or the layout of the text inside a custom element.
        var label = new Regex(@"^\s*Got\s+it\s*$", RegexOptions.IgnoreCase);
        var choices = page.GetByText(label);
        var targets = new List<ILocator>();
        for (var i = 0; i < await choices.CountAsync(); i++)
        {
            var candidate = choices.Nth(i);
            if (!await candidate.IsVisibleAsync()) continue;
            // A real mouse click must hit this control, not a background
            // Got it hidden behind Studio's modal backdrop. Traverse open
            // shadow roots when the button is implemented as a web component.
            var hit = await candidate.EvaluateAsync<bool>(
                """
                el => {
                    const r=el.getBoundingClientRect();
                    if(!r.width||!r.height)return false;
                    const x=r.left+r.width/2,y=r.top+r.height/2;
                    let target=document.elementFromPoint(x,y);
                    while(target?.shadowRoot){
                        const deeper=target.shadowRoot.elementFromPoint(x,y);
                        if(!deeper||deeper===target)break;
                        target=deeper;
                    }
                    const contains=(parent,child)=>{
                        for(let n=child;n;n=n.parentElement||n.getRootNode()?.host||null)
                            if(n===parent)return true;
                        return false;
                    };
                    return !!target&&(contains(el,target)||contains(target,el));
                }
                """);
            if (hit) targets.Add(candidate);
        }
        if (targets.Count == 1 && await FlowCheckingNoticeVisibleAsync(page))
            return targets[0];

        // If background controls also exist, restrict to the actual modal
        // containing the pending-checks message, not an unrelated warning.
        var modals = page.Locator("tp-yt-paper-dialog, ytcp-dialog, ytcp-confirmation-dialog, [role=dialog], [role=alertdialog], dialog")
            .Filter(new() { HasTextRegex = new Regex(@"still\s+checking\s+your\s+content", RegexOptions.IgnoreCase) });
        for (var i = 0; i < await modals.CountAsync(); i++)
        {
            var modal = modals.Nth(i);
            if (!await modal.IsVisibleAsync()) continue;
            var exact = modal.GetByText(label);
            var visible = new List<ILocator>();
            for (var j = 0; j < await exact.CountAsync(); j++)
                if (await exact.Nth(j).IsVisibleAsync()) visible.Add(exact.Nth(j));
            if (visible.Count == 1) return visible[0];
        }
        // The fallback also handles overlays without a dialog role. Only
        // use a hit-testable button below the actual notice heading.
        var headings = FlowCheckingNoticeHeading(page);
        var nearby = new List<ILocator>();
        for (var i = 0; i < await headings.CountAsync(); i++)
        {
            var heading = headings.Nth(i);
            if (!await heading.IsVisibleAsync()) continue;
            var hb = await heading.BoundingBoxAsync();
            if (hb is null) continue;
            foreach (var candidate in targets)
            {
                var cb = await candidate.BoundingBoxAsync();
                if (cb is not null && cb.Y >= hb.Y + hb.Height - 2 && cb.Y - hb.Y <= 500 &&
                    cb.X >= hb.X - 80 && cb.X <= hb.X + Math.Max(hb.Width, 550))
                    nearby.Add(candidate);
            }
        }
        return nearby.Count == 1 ? nearby[0] : null;
    }

    internal static async Task<string> SubmitFlowScheduleAsync(IPage page, DateTimeOffset slot, Action<string>? log, CancellationToken ct)
    {
        var dialog = page.Locator("ytcp-uploads-dialog").Last;
        var visibility = dialog.Locator("ytcp-video-visibility-select:visible");
        var target = slot.ToOffset(YouTubeFlowSchedulePolicy.Offset).DateTime;
        var final = await UniqueVisibleFlowControlAsync(dialog, ["#done-button", "button[aria-label='Schedule' i]"]);
        if (final is null)
        {
            var role = dialog.GetByRole(AriaRole.Button, new() { Name = "Schedule", Exact = true });
            if (await role.CountAsync() == 1 && await role.IsVisibleAsync()) final = role;
        }
        if (final is null || !await final.IsEnabledAsync() ||
            !YouTubeStudioControlPolicy.IsExpectedFinalAction(true, await final.InnerTextAsync()))
            return "YouTube: NOT_SUBMITTED; Schedule button is not enabled. Studio may require a check or another action.";
        if (await FlowTimeMenuOpenAsync(page, visibility))
            return "YouTube: NOT_SUBMITTED; the time dropdown is still open. No Schedule click attempted.";
        if (!await FlowScheduleReadbackAsync(visibility, target, log, true))
            return "YouTube: NOT_SUBMITTED; date/time changed before scheduling.";
        ct.ThrowIfCancellationRequested();
        log?.Invoke("YouTube Flow: clicking Schedule now; initial/copyright checks need not finish while Studio enables the action.");
        try { await final.ClickAsync(new() { Timeout = 10000, NoWaitAfter = true }); }
        catch (PlaywrightException ex)
        {
            log?.Invoke("Schedule click outcome uncertain: " + ex.Message.Split('\n')[0]);
            // The click may have opened the confirmation before the browser
            // reported an error. Check this page for Got it before leaving.
        }
        // Stay on the original upload page. The user explicitly wants
        // the Got it confirmation, not a second Content-tab scan.
        await page.BringToFrontAsync();
        var ackAttempts = 0;
        var nextAck = DateTime.UtcNow;
        var receipt = page.GetByText(new Regex(@"^\s*(?:Video scheduled|Your video is scheduled|Successfully scheduled|Video successfully scheduled)\s*[.!]?\s*$", RegexOptions.IgnoreCase));
        var deadline = DateTime.UtcNow.AddSeconds(60);
        var closedSamples = 0;
        while (DateTime.UtcNow < deadline)
        {
            ct.ThrowIfCancellationRequested();
            // Look for the confirmation every poll on this very page.
            if (await FlowCheckingNoticeVisibleAsync(page))
            {
                closedSamples = 0;
                if (ackAttempts < 4 && DateTime.UtcNow >= nextAck)
                {
                    var gotIt = await FindFlowCheckingAcknowledgementAsync(page);
                    if (gotIt is not null)
                    {
                        ct.ThrowIfCancellationRequested();
                        await page.BringToFrontAsync();
                        if (!await FlowCheckingNoticeVisibleAsync(page)) continue;
                        ackAttempts++;
                        nextAck = DateTime.UtcNow.AddSeconds(2);
                        log?.Invoke("YouTube Flow: pressing Got it on the upload page (attempt " + ackAttempts + ").");
                        try
                        {
                            // A real pointer click on the visible label.
                            // If a custom element ignores locator clicks,
                            // use the fresh screen position on a later try.
                            if (ackAttempts == 1)
                                await gotIt.ClickAsync(new() { Timeout = 3000 });
                            else
                            {
                                var rect = await gotIt.BoundingBoxAsync();
                                if (rect is not null)
                                    await page.Mouse.ClickAsync(rect.X + rect.Width / 2, rect.Y + rect.Height / 2);
                            }
                        }
                        catch (Exception ex) when (ex is PlaywrightException or TimeoutException)
                        {
                            log?.Invoke("YouTube Flow: Got it click interrupted: " + ex.Message.Split('\n')[0]);
                        }
                    }
                }
                await Task.Delay(250, ct);
                continue;
            }

            // Acknowledgement closure is the requested UI handoff. Do not
            // open another browser tab just to re-read the same schedule.
            // An explicit receipt is stronger evidence; distinguish it
            // from a successful UI handoff without independent verification.
            for (var i = 0; i < await receipt.CountAsync(); i++)
                if (await receipt.Nth(i).IsVisibleAsync())
                    return "YouTube: SUBMISSION_CONFIRMED; Studio displayed its scheduled receipt.";
            if (ackAttempts > 0)
            {
                if (++closedSamples >= 4)
                {
                    log?.Invoke("YouTube Flow: Got it popup dismissed. Continuing without another Content scan.");
                    return "YouTube: SUBMISSION_ACKNOWLEDGED; Got it popup closed after Schedule.";
                }
            }
            else if (await dialog.CountAsync() == 0 || !await dialog.IsVisibleAsync())
            {
                if (++closedSamples >= 4)
                    return "YouTube: SUBMISSION_ACKNOWLEDGED; upload dialog closed after Schedule.";
            }
            else closedSamples = 0;
            await Task.Delay(250, ct);
        }
        await SaveEvidenceAsync(page, "Flow-Schedule-Confirmation-Unfinished", log);
        return await FlowCheckingNoticeVisibleAsync(page)
            ? "YouTube: SUBMISSION_ATTEMPTED; Got it confirmation is still open on the upload page. Complete it there before retrying."
            : "YouTube: SUBMISSION_ATTEMPTED; no scheduling receipt or closed confirmation was detected. Review the original upload page.";
    }

    private static string NormalizeFlowText(string value) =>
        value.Replace("\r\n", "\n").Replace('\r', '\n').Trim();

    private static async Task<bool> UploadFlowThumbnailAsync(IPage page, string path, Action<string>? log, CancellationToken ct)
    {
        var dialog = page.Locator("ytcp-uploads-dialog").Last;
        const string imagePicker = """
            el => {
                const a=(el.getAttribute('accept')||'').toLowerCase();
                if(el.disabled || /video|\.mp4|subtitle|\.srt|\.vtt/.test(a)) return false;
                if(/image|\.png|\.jpe?g|\.webp/.test(a)) return true;
                for(let x=el;x;x=x.parentElement||x.getRootNode()?.host||null)
                    if(/thumbnail/i.test([x.localName,x.id,x.getAttribute('class')].join(' ')))return true;
                return false;
            }
            """;
        const string previewScript = """
            el => {
                const nodes=[];
                const walk = root => {
                    for(const n of root.querySelectorAll('*')){
                        nodes.push(n); if(n.shadowRoot)walk(n.shadowRoot);
                    }
                };
                walk(el); if(el.shadowRoot)walk(el.shadowRoot);
                const chain = n => {
                    const a=[];for(let x=n;x;x=x.parentElement||x.getRootNode()?.host||null)
                        a.push([x.localName,x.id,x.getAttribute('class'),x.getAttribute('aria-label'),x.getAttribute('title')].join(' '));
                    return a.join(' ');
                };
                const visible=n=>{const r=n.getBoundingClientRect(),s=getComputedStyle(n);return r.width>0&&r.height>0&&s.visibility!=='hidden'&&s.display!=='none';};
                const images=[], selected=[];
                let busy=false;
                for(const n of nodes){
                    if(!visible(n))continue;
                    const scope=chain(n);
                    if(!/thumbnail/i.test(scope))continue;
                    if(n.matches('tp-yt-paper-spinner[active], [role=progressbar], [aria-busy=true], ytcp-loading-spinner'))busy=true;
                    // Custom upload tile or explicitly selected thumbnail,
                    // never the automatically generated unselected previews.
                    const isCustom=/custom.thumbnail|thumbnail.uploader|upload.thumbnail|uploaded.thumbnail|thumbnail.upload/i.test(scope);
                    const isSelected=!!n.closest('[aria-selected=true],[aria-checked=true],[selected],.selected');
                    if(!isCustom&&!isSelected)continue;
                    if(n.tagName==='IMG'&&n.complete&&n.naturalWidth>0)images.push(n.currentSrc||n.src||'');
                    const bg=getComputedStyle(n).backgroundImage;
                    if(bg&&bg!=='none'&&bg.includes('url('))images.push(bg);
                    if(isCustom&&/^(Change thumbnail|Change|Replace thumbnail|Remove thumbnail)$/i.test((n.innerText||'').trim()))
                        selected.push((n.innerText||'').trim());
                }
                return JSON.stringify({images:[...new Set(images.filter(Boolean))].sort(),selected:[...new Set(selected)].sort(),busy});
            }
            """;
        async Task<(string[] Images, string[] Selected, bool Busy)> PreviewAsync()
        {
            using var result = System.Text.Json.JsonDocument.Parse(await dialog.EvaluateAsync<string>(previewScript));
            var root = result.RootElement;
            return (root.GetProperty("images").EnumerateArray().Select(x => x.GetString() ?? "").ToArray(),
                root.GetProperty("selected").EnumerateArray().Select(x => x.GetString() ?? "").ToArray(),
                root.GetProperty("busy").GetBoolean());
        }
        async Task<ILocator?> FindImageInputAsync()
        {
            var inputs = dialog.Locator("input[type=file]");
            var candidates = new List<ILocator>();
            for (var i = 0; i < await inputs.CountAsync(); i++)
            {
                var input = inputs.Nth(i);
                if (await input.EvaluateAsync<bool>(imagePicker)) candidates.Add(input);
            }
            return candidates.Count == 1 ? candidates[0] : null;
        }

        ILocator? control = null;
        ILocator? imageInput = null;
        for (var poll = 0; poll < 80; poll++)
        {
            ct.ThrowIfCancellationRequested();
            foreach (var css in new[] { "#upload-thumbnail:visible", "#upload-thumbnail-button:visible",
                "#upload-file:visible", "ytcp-thumbnail-uploader #upload-button:visible",
                "[aria-label='Upload thumbnail']:visible", "[aria-label='Upload custom thumbnail']:visible" })
            {
                var match = dialog.Locator(css);
                if (await match.CountAsync() == 1 && await match.IsEnabledAsync()) { control = match; break; }
            }
            if (control is null)
            {
                var labels = dialog.GetByText(new Regex(@"^\s*(Upload file|Upload thumbnail|Upload custom thumbnail|Change thumbnail)\s*$", RegexOptions.IgnoreCase));
                var visible = new List<ILocator>();
                for (var i = 0; i < await labels.CountAsync(); i++)
                    if (await labels.Nth(i).IsVisibleAsync()) visible.Add(labels.Nth(i));
                if (visible.Count == 1) control = visible[0];
            }
            imageInput = await FindImageInputAsync();
            if (control is not null || imageInput is not null) break;
            await Task.Delay(250, ct);
        }
        if (control is null && imageInput is null)
            throw new InvalidOperationException("Studio's Upload file thumbnail control was not found. Check channel verification and the upload dialog.");

        var before = await PreviewAsync();
        var originalImages = before.Images.ToHashSet(StringComparer.Ordinal);
        ct.ThrowIfCancellationRequested();
        if (control is not null)
        {
            log?.Invoke("YouTube Flow: clicking the Studio Upload file thumbnail control.");
            await control.ScrollIntoViewIfNeededAsync(new() { Timeout = 10000 });
            IFileChooser? chooser = null;
            try
            {
                chooser = await page.RunAndWaitForFileChooserAsync(
                    () => control.ClickAsync(new() { Timeout = 10000 }), new() { Timeout = 15000 });
            }
            catch (TimeoutException)
            {
                // No file was sent. Studio may mount a hidden image input
                // after the click, or expose no native file chooser event.
                imageInput = await FindImageInputAsync();
                if (imageInput is null)
                    throw new InvalidOperationException("Thumbnail Upload file was clicked but no image chooser/input appeared.");
            }
            if (chooser is not null)
            {
                if (!await chooser.Element.EvaluateAsync<bool>(imagePicker))
                    throw new InvalidOperationException("Studio opened a chooser that was not identifiable as a thumbnail image picker.");
                await chooser.SetFilesAsync(path, new() { Timeout = 60000 });
            }
            else
                await imageInput!.SetInputFilesAsync(path, new() { Timeout = 60000 });
        }
        else
        {
            log?.Invoke("YouTube Flow: attaching the selected original image to Studio's unique thumbnail input.");
            await imageInput!.SetInputFilesAsync(path, new() { Timeout = 60000 });
        }
        log?.Invoke("YouTube Flow: thumbnail file selected. Waiting for the custom thumbnail preview to finish.");
        string? stable = null;
        int stablePolls = 0;
        for (var poll = 0; poll < 240; poll++)
        {
            ct.ThrowIfCancellationRequested();
            var errors = page.GetByText(new Regex(@"(?:couldn.t upload thumbnail|thumbnail upload failed|thumbnail is too large|file is too large|image is too large|file size exceeds|verify your phone number|verify your account to upload custom thumbnails)", RegexOptions.IgnoreCase));
            for (var k = 0; k < await errors.CountAsync(); k++)
                if (await errors.Nth(k).IsVisibleAsync())
                    throw new InvalidOperationException("YouTube rejected the custom thumbnail: " + (await errors.Nth(k).InnerTextAsync()).Trim());
            var after = await PreviewAsync();
            var changed = after.Images.Where(x => !originalImages.Contains(x)).ToArray();
            var key = string.Join("|", changed);
            // A change in the custom/selected thumbnail preview, with the
            // uploader no longer busy, is required before moving forward.
            if (!after.Busy && changed.Length > 0)
            {
                stablePolls = key == stable ? stablePolls + 1 : 1;
                stable = key;
                if (stablePolls >= 4)
                {
                    log?.Invoke("YouTube Flow: custom thumbnail preview verified.");
                    return true;
                }
            }
            else { stable = null; stablePolls = 0; }
            await Task.Delay(500, ct);
        }
        await SaveEvidenceAsync(page, "Flow-Thumbnail-Unverified", log);
        throw new InvalidOperationException("The selected thumbnail was sent but Studio did not display a verified custom preview.");
    }

    private static async Task<bool> FillFlowTagsAsync(IPage page, string tags, Action<string>? log, CancellationToken ct)
    {
        var dialog = page.Locator("ytcp-uploads-dialog");
        var bar = dialog.Locator("ytcp-free-text-chip-bar");
        var input = bar.Locator("#text-input");
        if (await input.CountAsync() != 1 || !await input.IsVisibleAsync())
        {
            var more = dialog.GetByText("Show more", new() { Exact = true });
            if (await more.CountAsync() != 1 || !await more.IsVisibleAsync()) return false;
            await more.ClickAsync(new() { Timeout = 10000 });
        }
        for (var i = 0; i < 40; i++)
        {
            ct.ThrowIfCancellationRequested();
            if (await input.CountAsync() == 1 && await input.IsVisibleAsync()) break;
            if (i == 39) return false;
            await Task.Delay(250, ct);
        }
        var expected = tags.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (expected.Length == 0) return false;
        async Task<string[]> ReadChipsAsync() =>
            await bar.Locator("ytcp-chip").EvaluateAllAsync<string[]>(
                """
                chips => chips.map(c => {
                    const t = c.querySelector('#chip-text, #text, .chip-text, .chip-label');
                    return (t?.innerText || c.getAttribute('label') || c.innerText || '').trim();
                }).filter(Boolean)
                """);
        var current = await ReadChipsAsync();
        // Do not silently leave channel default tags which differ from the
        // requested SEO pack. Remove them only with an exact chip control.
        if (current.Any(x => !expected.Contains(x, StringComparer.OrdinalIgnoreCase)))
        {
            var chips = bar.Locator("ytcp-chip");
            for (var i = (await chips.CountAsync()) - 1; i >= 0; i--)
            {
                var remove = chips.Nth(i).Locator("#remove-button, [aria-label='Remove']");
                if (await remove.CountAsync() != 1 || !await remove.IsVisibleAsync()) return false;
                await remove.ClickAsync(new() { Timeout = 5000 });
            }
            current = await ReadChipsAsync();
            if (current.Length != 0) return false;
        }
        foreach (var tag in expected)
        {
            ct.ThrowIfCancellationRequested();
            if (current.Contains(tag, StringComparer.OrdinalIgnoreCase)) continue;
            await input.FillAsync(tag, new() { Timeout = 10000 });
            await input.PressAsync("Enter", new() { Timeout = 10000 });
            await Task.Delay(120, ct);
            current = await ReadChipsAsync();
            if (!current.Contains(tag, StringComparer.OrdinalIgnoreCase)) return false;
        }
        current = await ReadChipsAsync();
        var verified = current.Length == expected.Length &&
            current.ToHashSet(StringComparer.OrdinalIgnoreCase).SetEquals(expected);
        if (verified) log?.Invoke("YouTube Flow: verified " + expected.Length + " search tags.");
        else await SaveEvidenceAsync(page, "Flow-Tags-Unverified", log);
        return verified;
    }
}
