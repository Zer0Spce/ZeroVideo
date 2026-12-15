using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using ZeroVideo.App.Services;

var baseDir = Path.Combine(Path.GetTempPath(), "zerovideo-pixabay-smoke-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(baseDir);
try
{
    await CacheStopsDuplicateRequests();
    await RateLimitReportsResetWithoutFlooding();
    await PartialCachedFootageSurvives429();
    await ServerDirectedSingleRetry();
    await RepeatedRateLimitsEventuallyRecover();
    await InsufficientFootageDoesNotClaimCompletion();
    await OlderCacheCanRecoverWhenThrottled();
    await DurationScaledFootageSelection();
    await SceneMoodAndNarrationOrdering();
    await RejectWrongMoodAndUnrelatedTags();
    await SmallSceneShortfallCanRenderWithoutUnrelatedClips();
    await EmptySceneStillBlockedEvenAboveCoverageThreshold();
    await LargeSceneShortfallStillBlocked();
    await RejectChromaScreenStock();
    await VerifyCommonsLicenseAndImageFallback();
    await VerifyCommonsVideosAndLicenses();
    await VerifyOversizedCommonsDerivativeFallback();
    await VerifyMediumSizedCommonsVideoAllowed();
    VerifyHistoricalVideoContextFiltering();
    await VerifyCommonsVideosInNarrationSequence();
    await VerifyUserSourcePriorityAndDisabledSources();
    await VerifyLocalAiSource();
    VerifyPhraseCaptionsAndStyles();
    VerifyFlowSchedulerCadence();
    VerifyYouTubeFlowQueueFolders();
    VerifyYouTubeTopicRelevance();
    VerifyFreshIdeaHistory();
    VerifyQwenTurboProfile();
    VerifyYouTubeFlowFinishing();
    VerifyFluxScenePrompts();
    await VerifyTextSendConfirmationAsync();
    await VerifyFlowScheduleCommitAsync();
    await VerifyFlowSchedulePendingChecksAsync();
    await VerifyFlowScheduleCustomGotItAsync();
    await VerifySchedulerThumbnailSendAsync();
    await VerifySchedulerThumbnailCaptureAsync();
    await VerifyPixabayNarrationTopicFiltering();
    VerifyRightsReviewedScreencapImport();
    await VerifyChatGptArtworkMixedIntoChronologicalScenes();
    await RescueEmptySceneWithAiImage();
    VerifyTopicSpecificArtPrompts();
    VerifyChatGptGuardrailResponseFallback();
    VerifyActualNarrationCardRender();
    ValidateNarrationTiming();
    Console.WriteLine("PASS: Pixabay 24h cache, HTTP 429, resume-safe footage and bounded retry");
}
finally
{
    try { Directory.Delete(baseDir, true); } catch { }
}


void VerifyFlowSchedulerCadence()
{
    var offset = TimeSpan.FromHours(8);
    var now = new DateTimeOffset(2026, 12, 14, 14, 0, 0, offset);
    var last = new DateTimeOffset(2026, 12, 15, 7, 0, 0, offset);
    var first = YouTubeFlowSchedulePolicy.NextSlot(now, last);
    Check(first == new DateTimeOffset(2026, 12, 15, 23, 0, 0, offset), "Append 11 PM after 7 AM on the same day.");
    Check(YouTubeFlowSchedulePolicy.NextSlot(now, first) == new DateTimeOffset(2026, 12, 16, 7, 0, 0, offset), "Append 7 AM the next day after 11 PM.");
    Check(YouTubeFlowSchedulePolicy.NextSlot(now, null) == new DateTimeOffset(2026, 12, 14, 23, 0, 0, offset), "Empty channel gets the next future slot.");
    Check(YouTubeFlowSchedulePolicy.NextSlot(now, now.AddDays(-2)) == new DateTimeOffset(2026, 12, 14, 23, 0, 0, offset), "Past scheduled dates cannot cause past uploads.");
    Check(YouTubeFlowSchedulePolicy.NextSlot(new DateTimeOffset(2026, 12, 15, 6, 50, 0, offset), null) == new DateTimeOffset(2026, 12, 15, 23, 0, 0, offset), "Skip a slot too close to now.");
    Check(YouTubeFlowSchedulePolicy.NextSlot(now, new DateTimeOffset(2026, 12, 31, 23, 0, 0, offset)) == new DateTimeOffset(2027, 1, 1, 7, 0, 0, offset), "Cadence crosses year boundary.");
    Check(YouTubeFlowSchedulePolicy.TryReadStudioDateTime("Dec 15, 2026 7:00 AM", out var parsed) && parsed == last, "Read exact Studio AM time.");
    Check(YouTubeFlowSchedulePolicy.TryReadStudioDateTime("Dec 15, 2026 11:00 PM", out parsed) && parsed == first, "Read exact Studio PM time.");
    Check(!YouTubeFlowSchedulePolicy.TryReadStudioDateTime("Dec 15, 2026", out _), "Never guess a schedule time from the date alone.");
    Check(YouTubeFlowSchedulePolicy.TryReadScheduledTooltip("Scheduled to publish on December 15, 2026 at 11:00\u202FPM", "", out parsed) && parsed == first, "Read exact date and time from Scheduled hover tooltip, including narrow spaces.");
    Check(YouTubeFlowSchedulePolicy.TryReadScheduledTooltip("7:00 AM", "Dec 15, 2026", out parsed) && parsed == last, "Read time-only tooltip with the same row's date.");
    Check(YouTubeFlowSchedulePolicy.TryReadScheduledTooltip("15 Dec 2026 at 23:00", "", out parsed) && parsed == first, "Support day-first tooltip format and 24-hour time.");
    Check(!YouTubeFlowSchedulePolicy.TryReadScheduledTooltip("GMT+08:00", "Dec 15, 2026", out _), "Do not confuse timezone offset with a schedule time.");
    Check(!YouTubeFlowSchedulePolicy.TryReadScheduledTooltip("Dec 15, 2026 at 7:00 AM (GMT-08:00)", "", out _), "Do not assume an explicitly different timezone is Philippine time.");
    Check(!YouTubeFlowSchedulePolicy.TryReadScheduledTooltip("Scheduled", "Dec 15, 2026", out _), "A Scheduled label alone does not prove the time.");
    Check(YouTubeFlowSchedulePolicy.IsKnownVisibility("Scheduled") && YouTubeFlowSchedulePolicy.IsKnownVisibility("Public") && !YouTubeFlowSchedulePolicy.IsKnownVisibility(""), "Rows must have recognizable visibility before trusting the scan.");
    Check(YouTubeFlowSchedulePolicy.IsPhilippineTimeZone("Time zone: (GMT+08:00)") && !YouTubeFlowSchedulePolicy.IsPhilippineTimeZone("GMT-08:00"), "Require Philippine timezone.");
    Check(YouTubeFlowChannelReader.ChannelFromUrl("https://studio.youtube.com/channel/UCabc123/videos/upload") == "UCabc123", "Channel identity is taken from Studio.");
    Check(YouTubeFlowChannelReader.IsRegularVideosUrl("https://studio.youtube.com/channel/UCabc123/videos/upload", "UCabc123"), "Scheduler must read the regular Videos tab.");
    Check(YouTubeFlowChannelReader.IsRegularVideosUrl("https://studio.youtube.com/channel/UCabc123/videos/upload?sort=dd", "UCabc123"), "Regular Videos query parameters are permitted.");
    Check(!YouTubeFlowChannelReader.IsRegularVideosUrl("https://studio.youtube.com/channel/UCabc123/videos/short", "UCabc123"), "Shorts must never enter the long-form schedule scan.");
    Check(!YouTubeFlowChannelReader.IsRegularVideosUrl("https://studio.youtube.com/channel/UCabc123/videos/live", "UCabc123"), "Live streams must not enter the regular Videos scan.");
    Check(!YouTubeFlowChannelReader.IsRegularVideosUrl("https://studio.youtube.com/channel/UCdifferent/videos/upload", "UCabc123"), "Prevent scanning another channel.");
    Check(YouTubeFlowShortsProductionPolicy.Seconds("1:00")==60 &&
        YouTubeFlowShortsProductionPolicy.Seconds("1:30")==90 &&
        YouTubeFlowShortsProductionPolicy.Seconds("2:00")==120, "Shorts production offers only the three requested durations.");
    Check(YouTubeFlowShortsProductionPolicy.IsExport(90.0,1080,1920,90) &&
        !YouTubeFlowShortsProductionPolicy.IsExport(90.0,1920,1080,90) &&
        !YouTubeFlowShortsProductionPolicy.IsExport(120.0,1080,1920,90), "Reject wrong aspect ratio and duration for Shorts exports.");
    Check(YouTubeFlowShortsChannelReader.IsShortsUrl("https://studio.youtube.com/channel/UCabc123/videos/short", "UCabc123") &&
        !YouTubeFlowShortsChannelReader.IsShortsUrl("https://studio.youtube.com/channel/UCabc123/videos/upload", "UCabc123") &&
        !YouTubeFlowShortsChannelReader.IsShortsUrl("https://studio.youtube.com/channel/UCdifferent/videos/short", "UCabc123"), "Shorts scheduler must scan only Shorts in the expected channel.");
    var shortMorning = new DateTimeOffset(2026,12,15,10,0,0,TimeSpan.FromHours(8));
    var shortEvening = new DateTimeOffset(2026,12,15,20,0,0,TimeSpan.FromHours(8));
    var shortNow = new DateTimeOffset(2026,12,15,6,0,0,TimeSpan.FromHours(8));
    Check(YouTubeFlowShortsSchedulePolicy.NextSlot(shortNow,null)==shortMorning &&
        YouTubeFlowShortsSchedulePolicy.NextSlot(shortNow,shortMorning)==shortEvening &&
        YouTubeFlowShortsSchedulePolicy.NextSlot(shortNow,shortEvening)==shortMorning.AddDays(1),
        "Shorts cadence is 10 AM and 8 PM Philippine time, not long-form slots.");
    Check(ChatGptBrowserService.BuildShortsSchedulerThumbnailPrompt("Test Short")=="make me a shorts thumbnail for \"Test Short\"" &&
        ChatGptBrowserService.IsShortsSchedulerThumbnailThread("https://chatgpt.com/c/6b209bc2-1314-83ec-8b58-966af0858d50") &&
        !ChatGptBrowserService.IsShortsSchedulerThumbnailThread(ChatGptBrowserService.SchedulerThumbnailThread) &&
        !ChatGptBrowserService.IsShortsSchedulerThumbnailThread("https://chatgpt.com/"),
        "The Shorts thumbnail prompt and designated conversation are exact and separate.");

    Check(ChatGptBrowserService.BuildSchedulerThumbnailPrompt("The Underground Palace in Poland Carved Entirely From Salt") ==
        "make me a thumbnail for \"The Underground Palace in Poland Carved Entirely From Salt\"", "Scheduler thumbnail prompt must be exact.");
    Check(ChatGptBrowserService.IsSchedulerThumbnailThread("https://chatgpt.com/c/6b1f990d-7e78-83ec-a27e-c2f2d89f9e6e"), "Only the designated thumbnail conversation is permitted.");
    Check(!ChatGptBrowserService.IsSchedulerThumbnailThread("https://chatgpt.com/"), "Never use a new ChatGPT conversation for scheduler thumbnails.");
    Check(!ChatGptBrowserService.IsSchedulerThumbnailThread("https://chatgpt.com/c/another-chat"), "Do not use a different ChatGPT conversation for thumbnails.");
    Check(!ChatGptBrowserService.IsSchedulerThumbnailThread("https://chatgpt.com.example.com/c/6b1f990d-7e78-83ec-a27e-c2f2d89f9e6e"), "Require the actual ChatGPT origin.");
    var evening = new DateTime(2026, 12, 15, 23, 0, 0);
    Check(YouTubeStudioControlPolicy.MatchesScheduleTime("11:00 PM", evening), "Verify correct 11 PM schedule.");
    Check(!YouTubeStudioControlPolicy.MatchesScheduleTime("12:00 AM", evening), "Never submit the default midnight instead of 11 PM.");
}

void VerifyYouTubeFlowQueueFolders()
{
    var titles = YouTubeFlowQueuePolicy.ParseTitles("  First title  \r\n\r\nSecond: title?\nFirst title\rThird title");
    Check(titles.SequenceEqual(new[] { "First title", "Second: title?", "First title", "Third title" }),
        "Queue must preserve pasted order and intentional duplicates, ignoring blank lines.");
    var root = Path.Combine(baseDir, "batch");
    Check(Path.GetFileName(YouTubeFlowQueuePolicy.ItemFolder(root, 1, titles[0])) == "01-First title",
        "First video folder must begin with 01.");
    Check(Path.GetFileName(YouTubeFlowQueuePolicy.ItemFolder(root, 2, titles[1])) == "02-Second title",
        "Windows-invalid characters must be removed.");
    Check(Path.GetFileName(YouTubeFlowQueuePolicy.ItemFolder(root, 3, titles[2])) == "03-First title",
        "Repeated titles must get different folders.");
    Check(Path.GetFileName(YouTubeFlowQueuePolicy.ItemFolder(root, 100, "Test")) == "100-Test",
        "Queue must support more than 99 items.");
    Check(YouTubeFlowQueuePolicy.SafeTitle("CON") == "_CON" &&
        YouTubeFlowQueuePolicy.SafeTitle("...") == "Untitled", "Reserved/empty Windows names must be safe.");
    Check(YouTubeFlowQueuePolicy.SafeTitle(new string('a', 200)).Length <= 70, "Long titles must be bounded.");
    Check(YouTubeFlowQueuePolicy.ParseTitles(" \r\n\t").Length == 0, "Empty queue must be rejected.");
}

void VerifyFluxScenePrompts()
{
    var prompt=LocalImageService.BuildFluxScenePrompt(
        "Earlier Marge, Bart and Lisa attended a celebration.",
        "Medium shot of two characters, Homer and Mona, sitting apart in a living room.",
        "Homer and Mona in living room","Cartoon explainer",false);
    Check(prompt.StartsWith("Medium shot of two characters, Homer and Mona"),
        "Exact visual plan must lead the FLUX prompt.");
    Check(!prompt.Contains("Marge")&&!prompt.Contains("Bart")&&!prompt.Contains("Lisa"),
        "Off-screen narration-only characters must not leak into a scene.");
    Check(prompt.Contains("each once")&&prompt.Contains("aligned visible eyes")&&
        prompt.Contains("correctly connected shoulders"),
        "FLUX must include positive anatomy and character-separation guidance.");
    var prop=LocalImageService.BuildFluxScenePrompt(
        "The family discussed the report.",
        "Object-only close-up of a folded newspaper on a desk, no people.",
        "newspaper on desk","Editorial Cartoon Explainer",false,"Homer: yellow skin");
    Check(!prop.Contains("Homer")&&!prop.Contains("aligned visible eyes")&&!prop.Contains("connected shoulders"),
        "Object-only frames must not introduce a character or human anatomy cue.");
    var close=LocalImageService.BuildFluxScenePrompt("She cried.",
        "Facial close-up of a woman with a tearful expression.","woman face","Cartoon explainer",true);
    Check(close.Contains("Vertical 9:16")&&!close.Contains("connected shoulders"),
        "Face close-up must not force limbs into the frame.");
    var hand=LocalImageService.BuildFluxScenePrompt("He opened the newspaper.",
        "A man holding a folded newspaper in his hands.","man holding newspaper","Cartoon explainer",false);
    Check(hand.Contains("style-appropriate finger count")&&hand.Contains("connected to wrists"),
        "Hand interaction gets specific guidance without forcing five fingers on cartoons.");
    Console.WriteLine("PASS: FLUX scene-focused prompts and conditional anatomy");
}

async Task VerifySchedulerThumbnailCaptureAsync()
{
    using var playwright = await Microsoft.Playwright.Playwright.CreateAsync();
    await using var browser = await playwright.Chromium.LaunchAsync(new(){Channel="msedge",Headless=true});
    var page = await browser.NewPageAsync();
    await page.SetContentAsync("""
        <main>
          <article data-testid="conversation-turn-1"><div data-message-author-role="user" data-message-id="old">make me a thumbnail for "Other title"</div></article>
          <article data-testid="conversation-turn-2"><div data-message-author-role="assistant"></div><img id="older" width="512" height="288"></article>
          <article data-testid="conversation-turn-3"><div data-message-author-role="user" data-message-id="new"><p>make me a thumbnail for "Test title"</p><button>Copy</button><button>Edit</button></div></article>
          <article data-testid="conversation-turn-4"><div data-message-author-role="assistant"></div><div class="image-block"><img id="generated" width="512" height="288"><a id="download" download="generated.png">Download</a></div></article>
        </main>
        <script>
          for(const [id,color] of [['older','red'],['generated','blue']]){
            const canvas=document.createElement('canvas');canvas.width=1024;canvas.height=576;
            const ctx=canvas.getContext('2d');ctx.fillStyle=color;ctx.fillRect(0,0,1024,576);
            document.getElementById(id).src=canvas.toDataURL('image/png');
            if(id==='generated')document.getElementById('download').href=document.getElementById(id).src;
          }
        </script>
        """);
    await page.Locator("#generated").EvaluateAsync("el => el.decode()");
    var prompt=ChatGptBrowserService.BuildSchedulerThumbnailPrompt("Test title");
    var oldIds=new HashSet<string>{"old"};
    var candidate=await ChatGptBrowserService.FindSchedulerThumbnailCandidateAsync(page,prompt,1,oldIds);
    Check(candidate is not null && await candidate.GetAttributeAsync("id")=="generated",
        "Capture the generated image outside the assistant text node, never an older image.");
    var previous=await ChatGptBrowserService.FindSchedulerThumbnailCandidateAsync(page,prompt,2,new HashSet<string>{"old","new"});
    Check(previous is null,"A previous reply cannot be used for a newly submitted prompt.");
    var recover=await ChatGptBrowserService.FindSchedulerThumbnailCandidateAsync(page,prompt,2,new HashSet<string>{"old","new"},true);
    Check(recover is not null && await recover.GetAttributeAsync("id")=="generated",
        "An unassigned image from the exact latest prompt can be recovered without regenerating.");
    Check(await ChatGptBrowserService.FindSchedulerThumbnailCandidateAsync(page,"make me a thumbnail for \"Other title\"",2,new HashSet<string>{"old","new"},true) is null,
        "Recovery must never assign an image from a different title.");
    var source=await page.Locator("#generated").EvaluateAsync<string>("el=>el.currentSrc||el.src");
    Check(await ChatGptBrowserService.FindSchedulerThumbnailCandidateAsync(page,prompt,1,oldIds,false,new HashSet<string>{source}) is null,
        "An image that was already present before sending cannot satisfy a new thumbnail request.");
    var nativeDestination=Path.Combine(baseDir,"scheduler-thumbnail-native-download.png");
    Check(await ChatGptImageAssetSaver.TryDownloadSchedulerImageAsync(page,candidate!,nativeDestination,Console.WriteLine,CancellationToken.None) &&
        File.Exists(nativeDestination) && new FileInfo(nativeDestination).Length>0,
        "The matched image's own download link saves real PNG bytes via the browser download event.");
    var destination=Path.Combine(baseDir,"scheduler-thumbnail-capture.png");
    var saved=await ChatGptImageAssetSaver.TrySaveSchedulerThumbnailAsync(page,candidate!,destination,Console.WriteLine,CancellationToken.None);
    Check(saved && File.Exists(destination) && new FileInfo(destination).Length>0,
        "Save the matched generated image as a real local PNG even when the old file-size threshold rejects it.");
    var bytes=File.ReadAllBytes(destination);
    Check(bytes.Length>=24 && bytes.Take(8).SequenceEqual(new byte[]{137,80,78,71,13,10,26,10}) &&
        System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(16,4))==1024 &&
        System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(20,4))==576,
        "The saved thumbnail retains the native resolution and PNG file format.");
    await page.CloseAsync();
}

async Task VerifySchedulerThumbnailSendAsync()
{
    using var playwright = await Microsoft.Playwright.Playwright.CreateAsync();
    await using var browser = await playwright.Chromium.LaunchAsync(new(){Channel="msedge",Headless=true});
    var page = await browser.NewPageAsync();
    await page.SetContentAsync("""
        <main><div id="conversation"></div></main>
        <div id="prompt-textarea" contenteditable="true" style="min-height:30px;border:1px solid gray"></div>
        <button aria-label="Send">Send</button>
        <script>
        window.clicks=0;window.sent=0;window.lastPrompt='';
        const input=document.querySelector('#prompt-textarea');
        document.querySelector('button').addEventListener('click',e=>{
          if(!e.isTrusted)return;
          window.clicks++;
          if(window.clicks===1)return;
          const draft=input.innerText;
          if(!draft)return;
          const user=document.createElement('div');
          user.setAttribute('data-message-author-role','user');
          user.setAttribute('data-message-id','new-message');
          user.textContent=draft;
          document.querySelector('#conversation').append(user);
          input.textContent='';
          window.lastPrompt=draft;
          window.sent++;
        });
        </script>
        """);
    var prompt=ChatGptBrowserService.BuildSchedulerThumbnailPrompt("Test title");
    var guards=0;
    await ChatGptBrowserService.SendSchedulerThumbnailPromptAsync(page,prompt,
        new[]{"#prompt-textarea"},new[]{"button[aria-label='Send']"},Array.Empty<string>(),
        0,new HashSet<string>(),()=>guards++,Console.WriteLine,CancellationToken.None);
    Check(await page.EvaluateAsync<int>("window.clicks")==2 &&
        await page.EvaluateAsync<int>("window.sent")==1 &&
        await page.EvaluateAsync<string>("window.lastPrompt")==prompt && guards>1,
        "Retry an ignored Send click, submit the exact unmodified prompt once, and verify thread guards throughout.");
    await page.CloseAsync();
}

async Task VerifyFlowScheduleCustomGotItAsync()
{
    using var playwright = await Microsoft.Playwright.Playwright.CreateAsync();
    await using var browser = await playwright.Chromium.LaunchAsync(new(){Channel="msedge",Headless=true});
    var page = await browser.NewPageAsync();
    await page.SetContentAsync("""
        <button id="unrelated">Got it</button>
        <ytcp-uploads-dialog style="display:block">
          <ytcp-video-visibility-select style="display:block">
            <button id="datepicker-trigger">Dec 15, 2026</button>
            <input id="time-of-day-trigger" value="11:00 PM" aria-expanded="false">
          </ytcp-video-visibility-select>
          <button id="done-button">Schedule</button>
          <div id="overlay" hidden style="position:fixed;top:30%;left:30%;width:400px;background:white;padding:24px;border:1px solid">
            <h2>We’re still checking your content</h2>
            <p>Come back before your video is published.</p>
            <ytcp-button id="custom-ack" style="display:block;width:80px;cursor:pointer"><span>Got it</span></ytcp-button>
          </div>
        </ytcp-uploads-dialog>
        <script>
          window.scheduleClicks=0;window.ackClicks=0;window.unrelatedClicks=0;
          document.querySelector('#unrelated').addEventListener('click',()=>window.unrelatedClicks++);
          document.querySelector('#done-button').addEventListener('click',()=>{
            window.scheduleClicks++;
            setTimeout(()=>document.querySelector('#overlay').hidden=false,500);
          });
          document.querySelector('#custom-ack').addEventListener('click',()=>{
            window.ackClicks++;
            if(window.ackClicks===1)return;
            document.querySelector('#overlay').hidden=true;
          });
        </script>
        """);
    var slot = new DateTimeOffset(2026,12,15,23,0,0,TimeSpan.FromHours(8));
    var result = await YouTubeShortsPublishService.SubmitFlowScheduleAsync(page,slot,Console.WriteLine,CancellationToken.None);
    Check(result.StartsWith("YouTube: SUBMISSION_ACKNOWLEDGED") &&
        await page.EvaluateAsync<int>("window.scheduleClicks")==1 &&
        await page.EvaluateAsync<int>("window.ackClicks")==2 &&
        await page.EvaluateAsync<int>("window.unrelatedClicks")==0 &&
        await page.Locator("#overlay").IsHiddenAsync() &&
        await page.Locator("ytcp-uploads-dialog").IsVisibleAsync() &&
        browser.Contexts.SelectMany(c=>c.Pages).Count()==1,
        "Click Got it, retry an ignored click, accept the closed popup on the same page without waiting for the wizard or opening Content.");
    await page.CloseAsync();
}

async Task VerifyFlowSchedulePendingChecksAsync()
{
    using var playwright = await Microsoft.Playwright.Playwright.CreateAsync();
    await using var browser = await playwright.Chromium.LaunchAsync(new(){Channel="msedge",Headless=true});
    var page = await browser.NewPageAsync();
    await page.SetContentAsync("""
        <button id="unrelated">Got it</button>
        <ytcp-uploads-dialog style="display:block">
          <ytcp-video-visibility-select style="display:block">
            <button id="datepicker-trigger">Dec 15, 2026</button>
            <input id="time-of-day-trigger" value="11:00 PM" aria-expanded="false">
          </ytcp-video-visibility-select>
          <div>Checking 4% ... 10 minutes left</div>
          <button id="done-button">Schedule</button>
        </ytcp-uploads-dialog>
        <div role="dialog" id="notice" hidden>
          <h2>We’re still checking your content</h2>
          <p>We recommend taking another look. Come back before your video is published on Dec 15, 2026 to make sure there are no issues.</p>
          <button id="acknowledge">Got it</button>
        </div>
        <script>
          window.scheduleClicks=0;window.ackClicks=0;window.unrelatedClicks=0;
          document.querySelector('#unrelated').addEventListener('click',()=>window.unrelatedClicks++);
          document.querySelector('#done-button').addEventListener('click',()=>{
            window.scheduleClicks++;
            setTimeout(()=>document.querySelector('#notice').hidden=false,750);
          });
          document.querySelector('#acknowledge').addEventListener('click',()=>{
            window.ackClicks++;
            document.querySelector('#notice').hidden=true;
            document.querySelector('ytcp-uploads-dialog').remove();
          });
        </script>
        """);
    var slot = new DateTimeOffset(2026,12,15,23,0,0,TimeSpan.FromHours(8));
    var result = await YouTubeShortsPublishService.SubmitFlowScheduleAsync(page,slot,Console.WriteLine,CancellationToken.None);
    Check(result.StartsWith("YouTube: SUBMISSION_ACKNOWLEDGED") &&
        await page.EvaluateAsync<int>("window.scheduleClicks")==1 &&
        await page.EvaluateAsync<int>("window.ackClicks")==1 &&
        await page.EvaluateAsync<int>("window.unrelatedClicks")==0 &&
        await page.Locator("#notice").IsHiddenAsync() &&
        await page.Locator("ytcp-uploads-dialog").IsHiddenAsync(),
        "Acknowledge the exact pending-checks notice once, never click unrelated Got it or Schedule twice.");
    await page.CloseAsync();
}

async Task VerifyFlowScheduleCommitAsync()
{
    // Real browser fixture: typing a new time is NOT a committed change.
    // Tab leaves the dropdown open; only Enter or an exact option selection
    // commits the value and allows the final button to schedule.
    using var playwright = await Microsoft.Playwright.Playwright.CreateAsync();
    await using var browser = await playwright.Chromium.LaunchAsync(new(){Channel="msedge",Headless=true});
    var page = await browser.NewPageAsync();
    await page.SetContentAsync("""
        <ytcp-uploads-dialog style="display:block">
          <ytcp-video-visibility-select style="display:block">
            <span>Schedule as public</span>
            <button id="datepicker-trigger">Dec 15, 2026</button>
            <input id="time-of-day-trigger" value="12:00 AM" aria-expanded="false">
            <div id="time-menu" role="listbox" hidden>
              <div role="option">12:00 AM</div><div role="option">12:15 AM</div>
              <div role="option">7:00 AM</div><div role="option">11:00 PM</div>
            </div>
          </ytcp-video-visibility-select>
          <div>Checking 4% ... 10 minutes left</div>
          <button id="done-button">Schedule</button>
        </ytcp-uploads-dialog>
        <script>
          window.committed='12:00 AM';window.enters=0;window.scheduled=0;
          const input=document.querySelector('input'),menu=document.querySelector('#time-menu');
          function open(){menu.hidden=false;input.setAttribute('aria-expanded','true');}
          function commit(value){input.value=value;window.committed=value;menu.hidden=true;input.setAttribute('aria-expanded','false');}
          input.addEventListener('focus',open);input.addEventListener('input',open);
          input.addEventListener('keydown',e=>{if(e.key==='Enter'){e.preventDefault();window.enters++;commit(input.value);}});
          menu.addEventListener('click',e=>{if(e.target.getAttribute('role')==='option')commit(e.target.textContent);});
          document.querySelector('#done-button').addEventListener('click',()=>{
            if(!menu.hidden)return;
            window.scheduled++;
            document.querySelector('ytcp-uploads-dialog').remove();
          });
        </script>
        """);
    var visibility = page.Locator("ytcp-video-visibility-select");
    var slot = new DateTimeOffset(2026,12,15,23,0,0,TimeSpan.FromHours(8));
    // An already typed value with an open menu must not pass the final guard.
    await page.Locator("#time-of-day-trigger").FillAsync("11:00 PM");
    var blocked = await YouTubeShortsPublishService.SubmitFlowScheduleAsync(page,slot,null,CancellationToken.None);
    Check(blocked.StartsWith("YouTube: NOT_SUBMITTED") && await page.EvaluateAsync<int>("window.scheduled")==0,
        "Never click Schedule while the time dropdown is open.");
    await YouTubeShortsPublishService.SetFlowTimeAsync(page,visibility,slot.DateTime,Console.WriteLine,CancellationToken.None);
    Check(await page.EvaluateAsync<string>("window.committed")=="11:00 PM" &&
          await page.EvaluateAsync<int>("window.enters")==1 &&
          await page.Locator("#time-menu").IsHiddenAsync(),
          "Press Enter and close the time menu even if the desired time was already typed.");
    var result = await YouTubeShortsPublishService.SubmitFlowScheduleAsync(page,slot,Console.WriteLine,CancellationToken.None);
    Check(result.StartsWith("YouTube: SUBMISSION_ACKNOWLEDGED") && await page.EvaluateAsync<int>("window.scheduled")==1,
        "Click Schedule once when the committed date and time match, even while checks are running.");
    await page.CloseAsync();
}

async Task VerifyTextSendConfirmationAsync()
{
    // Run against a local HTML fixture; no ChatGPT account/network required.
    using var playwright=await Microsoft.Playwright.Playwright.CreateAsync();
    await using var browser=await playwright.Chromium.LaunchAsync(new(){Channel="msedge",Headless=true});
    var page=await browser.NewPageAsync();
    await page.SetContentAsync("""
        <main><section id="conversation"></section></main>
        <textarea id="prompt-textarea"></textarea>
        <button data-testid="send-button" aria-label="Send">Send</button>
        <script>
        window.clicks=0;window.sent=0;
        const input=document.querySelector('textarea');
        const button=document.querySelector('button');
        button.addEventListener('click',e=>{
          if(!e.isTrusted)return;
          window.clicks++;
          // Simulate the first click being ignored while the UI re-renders.
          if(window.clicks===1)return;
          const draft=input.value;
          if(!draft)return;
          const user=document.createElement('div');
          user.setAttribute('data-message-author-role','user');
          user.textContent=draft;
          document.querySelector('#conversation').append(user);
          input.value='';
          window.sent++;
        });
        </script>
        """);
    var inputs=new[]{"#prompt-textarea"};
    var send=new[]{"[data-testid='send-button']"};
    await page.Locator("#prompt-textarea").FillAsync("Chapter one ZV_TEST_FIRST");
    await ChatGptComposer.SendTextAndConfirmAsync(page,inputs,send,"ZV_TEST_FIRST",null,CancellationToken.None);
    Check(await page.EvaluateAsync<int>("window.clicks")==2 &&
        await page.EvaluateAsync<int>("window.sent")==1,
        "Ignored first click must be retried, but accepted prompt submitted only once.");
    await page.Locator("#prompt-textarea").FillAsync("Chapter two ZV_TEST_SECOND");
    await page.EvaluateAsync("""
        () => {
          const stop=document.createElement('button');
          stop.setAttribute('data-testid','stop-button');
          stop.textContent='Stop';
          document.body.append(stop);
          setTimeout(()=>stop.remove(),1000);
        }
        """);
    await ChatGptComposer.SendTextAndConfirmAsync(page,inputs,send,"ZV_TEST_SECOND",null,CancellationToken.None);
    Check(await page.EvaluateAsync<int>("window.sent")==2,
        "Second chapter must be automatically sent after the previous response is idle.");
    await ChatGptComposer.SendTextAndConfirmAsync(page,inputs,send,"ZV_TEST_SECOND",null,CancellationToken.None);
    Check(await page.EvaluateAsync<int>("window.sent")==2,
        "Already confirmed request must never be sent again.");
    // Live regression: the user bubble is collapsed, a stale duplicate
    // remains in the editable composer, and the Stop square is active.
    // SetContent uses document.open/write and can retain global lexical bindings.
    // Use a fresh page so the earlier fixture's const input cannot collide.
    await page.CloseAsync();
    page=await browser.NewPageAsync();
    page.PageError += (_,error)=>Console.WriteLine("Browser fixture error: "+error);
    await page.SetContentAsync("""
        <main><section id="conversation"></section></main>
        <div id="prompt-textarea" contenteditable="true" style="min-height:30px;border:1px solid gray"></div>
        <button data-testid="send-button" aria-label="Send prompt">Send</button>
        <script>
        window.sent=0;window.pastedWhileBusy=false;
        const input=document.querySelector('#prompt-textarea');
        input.addEventListener('input',()=>{
          if(document.querySelector('[data-testid="stop-button"]'))window.pastedWhileBusy=true;
        });
        function busyFor(ms){
          const stop=document.createElement('button');
          stop.setAttribute('data-testid','stop-button');
          stop.textContent='Stop';
          document.body.append(stop);
          setTimeout(()=>stop.remove(),ms);
        }
        window.busyFor=busyFor;
        busyFor(1200);
        document.querySelector('[data-testid="send-button"]').addEventListener('click',e=>{
          if(!e.isTrusted)return;
          window.sent++;
          const user=document.createElement('div');
          user.setAttribute('data-message-author-role','user');
          user.textContent='Collapsed prompt: only beginning is visible';
          document.querySelector('#conversation').append(user);
          // Intentionally leave the stale prompt in the composer.
          busyFor(3000);
        });
        </script>
        """);
    Check(await page.EvaluateAsync<bool>("typeof window.busyFor === 'function' && window.sent === 0"),
        "Collapsed-message fixture script must initialize successfully.");
    var stops=new[]{"[data-testid='stop-button']"};
    await ChatGptComposer.EnterTextPromptAsync(page,inputs,stops,
        "Full master outline prompt\nZV_TEST_COLLAPSED","ZV_TEST_COLLAPSED",null,CancellationToken.None);
    Check(!await page.EvaluateAsync<bool>("window.pastedWhileBusy"),
        "A new prompt must not be pasted while the previous Stop control is active.");
    await ChatGptComposer.SendTextAndConfirmAsync(page,inputs,send,"ZV_TEST_COLLAPSED",
        Console.WriteLine,CancellationToken.None,stops,idleBeforePaste:true);
    Check(await page.EvaluateAsync<int>("window.sent")==1 &&
        (await page.Locator("#prompt-textarea").InnerTextAsync()).Contains("ZV_TEST_COLLAPSED"),
        "Generation after Send is a valid handoff despite a collapsed user bubble and stale draft.");
    await ChatGptComposer.EnterTextPromptAsync(page,inputs,stops,
        "Next chapter\nZV_TEST_NEXT","ZV_TEST_NEXT",null,CancellationToken.None);
    Check(!await page.EvaluateAsync<bool>("window.pastedWhileBusy") &&
        !(await page.Locator("#prompt-textarea").InnerTextAsync()).Contains("ZV_TEST_COLLAPSED"),
        "The next chapter waits for idle and replaces only the stale composer draft.");
    await ChatGptComposer.SendTextAndConfirmAsync(page,inputs,send,"ZV_TEST_NEXT",
        null,CancellationToken.None,stops,idleBeforePaste:true);
    Check(await page.EvaluateAsync<int>("window.sent")==2,
        "Second chapter must submit automatically after idle.");

    // If a fast response has already completed despite the unreliable UI,
    // the strict request ID + end marker must prevent any duplicate Send.
    await ChatGptComposer.WaitForTextIdleAsync(page,inputs,stops,null,CancellationToken.None);
    await page.Locator("#prompt-textarea").FillAsync("Stale copy ZV_TEST_DONE");
    var answer="{\"zerovideo_request_id\":\"ZV_TEST_DONE\",\"chapters\":[],\"zerovideo_end_marker\":\"ZV_END_ZV_TEST_DONE\"}";
    await page.EvaluateAsync("""
        value=>{
          const code=document.createElement('pre');
          code.id='completed-json';code.textContent=value;
          document.querySelector('#conversation').append(code);
        }
        """,answer);
    await ChatGptComposer.SendTextAndConfirmAsync(page,inputs,send,"ZV_TEST_DONE",null,
        CancellationToken.None,stops,async()=>ChatGptResponseRecovery.FindJsonInCodeBlock(
            await page.Locator("#completed-json").InnerTextAsync(),"ZV_TEST_DONE") is not null);
    Check(await page.EvaluateAsync<int>("window.sent")==2,
        "An already completed exact request response must not trigger Send again.");
    Console.WriteLine("PASS: sequential text sends, idle before paste, collapsed turns, stale drafts and exact JSON recovery");
}

void VerifyYouTubeFlowFinishing()
{
    var settings=new ZeroVideo.App.Models.ZeroVideoSettings();
    var options=YouTubeFlowRenderService.ExportOptions(settings);
    Check(options.GenerateCaptions&&options.BurnInBoldCaptions&&
        !options.AddBackgroundMusic&&!options.AddSoundEffects,
        "YouTube Flow defaults to captions on and optional music/hook off.");
    var sources=new[]{"YouTube","Pixabay"};
    var initial=YouTubeFlowRenderService.ExportFingerprint("16:9",sources,options);
    var clean=YouTubeFlowRenderService.BuildFinalMuxArgs("shots.txt","voice.wav","out.mp4",12,options);
    Check(clean.Contains("-map 1:a:0")&&!clean.Contains("amix")&&!clean.Contains("aevalsrc"),
        "No optional audio means original narration only.");
    options.BurnInBoldCaptions=false;
    Check(initial!=YouTubeFlowRenderService.ExportFingerprint("16:9",sources,options),
        "Caption changes must produce a separate output fingerprint.");
    options.AddSoundEffects=true;
    var hook=YouTubeFlowRenderService.BuildFinalMuxArgs("shots.txt","voice.wav","out.mp4",12,options);
    Check(hook.Contains("aevalsrc=")&&hook.Contains("d=0.7")&&hook.Contains("[2:a:0]")&&
        hook.Contains("amix=inputs=2:duration=first")&&!hook.Contains("-stream_loop"),
        "SFX only adds one short opening sound without extending narration.");
    var music=Path.Combine(baseDir,"flow background music.wav");
    File.WriteAllBytes(music,[1,2,3]);
    settings.YouTubeFlowAddMusic=true;
    settings.YouTubeFlowMusicPath=music;
    settings.YouTubeFlowMusicDb=-20;
    settings.YouTubeFlowSfxHook=true;
    options=YouTubeFlowRenderService.ExportOptions(settings);
    var both=YouTubeFlowRenderService.BuildFinalMuxArgs("shots.txt","voice.wav","out.mp4",12,options);
    Check(both.Contains("-stream_loop -1 -i")&&both.Contains("volume=0.1")&&
        both.Contains("[3:a:0]")&&both.Contains("amix=inputs=3:duration=first")&&
        both.Contains("-map 0:v:0")&&both.Contains("-t 12.000"),
        "Music and SFX mix independently, with narration as duration master and source audio muted.");
    var musicId=YouTubeFlowRenderService.ExportFingerprint("16:9",sources,options);
    options.BackgroundMusicVolume=0.2;
    Check(musicId!=YouTubeFlowRenderService.ExportFingerprint("16:9",sources,options),
        "Music gain changes must preserve earlier exports.");
    Check(musicId!=YouTubeFlowRenderService.ExportFingerprint("9:16",sources,options),
        "Aspect ratio and output choices must be included in fingerprint.");
    var scenes=new[]{new PixabayFootageScene(1,"The first line is spoken.","first scene","neutral"),
        new PixabayFootageScene(2,"The second line finishes the story.","second scene","neutral")};
    var project=YouTubeFlowRenderService.CreateCaptionProject("Title","16:9",
        "The first line is spoken. The second line finishes the story.","voice.wav",scenes,options);
    var chapter=project.Chapters[0];
    var timing=NarrationTimelineService.Plan(chapter,12,new[]{(0d,5d),(6d,12d)});
    Check(chapter.Scenes.Count==2&&NarrationTimelineService.ScriptsMatch(chapter)&&
        Math.Abs(timing.Scenes.Sum(b=>b.Duration)-12)<0.001&&
        NarrationTimelineService.CaptionCues(chapter,timing).Count>0&&
        CaptionRenderPolicy.ShouldBurn(project.Options,project.AspectRatio),
        "YouTube Flow must reuse the original script and shared Long Form caption timeline.");
    Check(settings.BackgroundMusicPath==""&&settings.BackgroundMusicDb==0,
        "YouTube Flow settings must not overwrite Long Form music settings.");
    Console.WriteLine("PASS: YouTube Flow optional captions, music, opening SFX and narration clock");
}

void VerifyQwenTurboProfile()
{
    var prompt = "A cartoon character holding a newspaper";
    var args = LocalImageService.BuildQwenTurboArguments(prompt, 123, false, "test.png");
    string Value(string key)
    {
        var index=Array.IndexOf(args,key);
        Check(index>=0 && index+1<args.Length, "Missing Qwen argument "+key);
        return args[index+1];
    }
    Check(LocalImageService.QwenTurboChoice!=LocalImageService.FluxGgufFileName,
        "Qwen must not replace FLUX.");
    Check(Value("--diffusion-model").EndsWith("Qwen-Image-2.1-Turbo-AD-Q4_K.gguf"),
        "Must load Turbo Q4 model, not FLUX or base Qwen.");
    Check(Value("--llm").EndsWith("Qwen3VL-8B-Instruct-Q4_K_M.gguf") &&
        Value("--vae").EndsWith("qwen_image_2.1_vae_bf16.safetensors"),
        "Must load Qwen-specific encoder and VAE.");
    Check(Value("--steps")=="8" && Value("--cfg-scale")=="1.0" &&
        Value("--sigmas").Split(',').Length==9 && Value("--sigmas").EndsWith(",0.0"),
        "Turbo uses the exact eight-step schedule.");
    Check(Value("-W")=="1024" && Value("-H")=="576" && Value("-p")==prompt &&
        Value("-o")=="test.png" && Value("-s")=="123",
        "Landscape Qwen CLI preserves prompt, seed, output and safe working resolution.");
    Check(Value("--auto-fit")=="on" &&
        args[Array.IndexOf(args,"--auto-fit")+2]=="--max-vram",
        "Qwen CLI auto-fit requires an explicit on/off value, not the following option.");
    Check(Value("--flash-attn")=="off,diffusion=on" && !args.Contains("--diffusion-fa"),
        "Use pinned engine's supported equivalent flash-attention syntax.");
    Check(args.Contains("--offload-to-cpu") && Value("--max-vram")=="cuda0=5" &&
        Value("--backend")=="diffusion=cuda0,te=cpu,vae=cpu",
        "Qwen defaults to the conservative 6 GB profile.");
    var portrait=LocalImageService.BuildQwenTurboArguments(prompt,0,true,"portrait.png");
    Check(portrait[Array.IndexOf(portrait,"-W")+1]=="576" &&
        portrait[Array.IndexOf(portrait,"-H")+1]=="1024" &&
        portrait[Array.IndexOf(portrait,"-s")+1]=="1",
        "Portrait and nonzero seed fallback must be correct.");
    Console.WriteLine("PASS: Qwen Turbo isolated CLI profile and preserved FLUX model choice (offline)");
}

async Task CacheStopsDuplicateRequests()
{
    var handler = new PixabayStub();
    using var client = new HttpClient(handler);
    var service = new PixabayVideoService(client, Path.Combine(baseDir, "cache"), TimeSpan.Zero);
    var first = await service.AcquireAsync(["alpha"], "TEST-KEY", "16:9", Console.WriteLine, CancellationToken.None);
    var second = await service.AcquireAsync(["alpha"], "TEST-KEY", "16:9", Console.WriteLine, CancellationToken.None);
    Check(first.Count == 1 && second.Count == 1, "Cached search must return usable footage.");
    Check(handler.ApiRequests == 1 && handler.VideoRequests == 1,
        "24-hour cache should prevent duplicate API calls and downloads.");
    Console.WriteLine("PASS: local 24-hour API and video cache");
}

async Task RateLimitReportsResetWithoutFlooding()
{
    var handler = new PixabayStub { AlwaysRateLimit = true, ResetHeader = "60" };
    using var client = new HttpClient(handler);
    var service = new PixabayVideoService(client, Path.Combine(baseDir, "429"), TimeSpan.Zero);
    try
    {
        await service.AcquireAsync(["rate"], "TEST-SECRET-KEY", "16:9", Console.WriteLine, CancellationToken.None);
        throw new Exception("Expected PixabayRateLimitException.");
    }
    catch (PixabayRateLimitException ex)
    {
        Check(ex.RetryAfter == TimeSpan.FromSeconds(60), "Must honor X-RateLimit-Reset as seconds.");
        Check(!ex.Message.Contains("TEST-SECRET-KEY", StringComparison.Ordinal),
            "Exceptions must never contain API keys.");
        Check(handler.ApiRequests == 1, "429 without permitted wait must not retry.");
    }
    Console.WriteLine("PASS: server reset metadata and no 429 retry flood");
}

async Task PartialCachedFootageSurvives429()
{
    var handler = new PixabayStub();
    using var client = new HttpClient(handler);
    var service = new PixabayVideoService(client, Path.Combine(baseDir, "partial"), TimeSpan.Zero);
    var warmed = await service.AcquireAsync(
        ["alpha", "beta", "gamma"], "TEST-KEY", "16:9", Console.WriteLine, CancellationToken.None);
    Check(warmed.Count == 3, "Warmup should save three licensed clips.");
    handler.RateLimitTerm = "rate";
    try
    {
        await service.AcquireAsync(
            ["rate", "gamma", "alpha", "beta"], "TEST-KEY", "16:9", Console.WriteLine, CancellationToken.None);
        throw new Exception("Rate-limited partial footage was incorrectly accepted as a complete video.");
    }
    catch (PixabayRateLimitException) { /* Expected; never render a three-clip video. */ }
    Check(service.RateLimitedDuringLastAcquire, "Caller must know footage was rate-limited.");
    Check(handler.ApiRequests == 4, "Only one new API request should be issued.");
    var cached = await service.AcquireAsync(
        ["gamma", "alpha", "beta"], "TEST-KEY", "16:9", Console.WriteLine, CancellationToken.None);
    Check(cached.Count == 3 && handler.ApiRequests == 4,
        "Downloaded clips and cached searches must remain usable after 429.");
    handler.RateLimitTerm = null;
    var recovered = await service.AcquireAsync(
        ["rate", "gamma", "alpha", "beta"], "TEST-KEY", "16:9", Console.WriteLine, CancellationToken.None);
    Check(recovered.Count == 4, "Retry after quota recovery should finish missing footage.");
    Check(recovered[0].SearchQuery == "rate" && recovered[1].SearchQuery == "gamma",
        "Fully recovered clips must follow narration search order.");
    Check(handler.ApiRequests == 5, "Resume should query only the previously blocked search.");
    Console.WriteLine("PASS: HTTP 429 pauses incomplete rendering while saved clips resume later");
}

async Task ServerDirectedSingleRetry()
{
    var handler = new PixabayStub { RateLimitFirstRequest = true, ResetHeader = "0" };
    using var client = new HttpClient(handler);
    var service = new PixabayVideoService(client, Path.Combine(baseDir, "retry"),
        TimeSpan.FromSeconds(3));
    var result = await service.AcquireAsync(["alpha"], "TEST-KEY", "16:9", Console.WriteLine, CancellationToken.None);
    Check(result.Count == 1 && handler.ApiRequests == 2,
        "One bounded retry after the provider's reset should recover.");
    Console.WriteLine("PASS: single retry after documented reset delay");
}

async Task RepeatedRateLimitsEventuallyRecover()
{
    var handler = new PixabayStub { RateLimitResponsesRemaining = 2, ResetHeader = "0" };
    using var client = new HttpClient(handler);
    var service = new PixabayVideoService(client, Path.Combine(baseDir, "repeated"),
        TimeSpan.FromSeconds(3));
    var results = await service.AcquireAsync(["alpha"], "TEST-KEY", "16:9", Console.WriteLine, CancellationToken.None);
    Check(results.Count == 1 && handler.ApiRequests == 3,
        "Should recover when two consecutive reset windows return 429, without rapid retry.");
    Console.WriteLine("PASS: repeated HTTP 429 windows recover with bounded waits");
}

async Task InsufficientFootageDoesNotClaimCompletion()
{
    var handler = new PixabayStub();
    using var client = new HttpClient(handler);
    var service = new PixabayVideoService(client, Path.Combine(baseDir, "insufficient"), TimeSpan.Zero);
    try
    {
        await service.AcquireAsync(
            ["alpha", "beta", "gamma", "delta", "epsilon", "zeta"],
            "TEST-KEY", "16:9", Console.WriteLine, CancellationToken.None);
        throw new Exception("Fewer than six distinct clips must not be considered complete.");
    }
    catch (InvalidOperationException ex) when (ex.Message.Contains("4/6"))
    {
        Console.WriteLine("PASS: insufficient distinct footage does not mark video complete");
    }
}

async Task OlderCacheCanRecoverWhenThrottled()
{
    var handler = new PixabayStub();
    using var client = new HttpClient(handler);
    var dataDir = Path.Combine(baseDir, "stale");
    var service = new PixabayVideoService(client, dataDir, TimeSpan.Zero);
    var original = await service.AcquireAsync(["alpha"], "TEST-KEY", "16:9", Console.WriteLine, CancellationToken.None);
    Check(original.Count == 1, "Warmup failed.");
    var hashed = Convert.ToHexString(
        SHA256.HashData(Encoding.UTF8.GetBytes("TEST-KEY|alpha")));
    var cacheFile = Path.Combine(dataDir, "Pixabay", "ApiCache", hashed + ".json");
    File.SetLastWriteTimeUtc(cacheFile, DateTime.UtcNow.AddHours(-48));
    handler.AlwaysRateLimit = true;
    var fallback = await service.AcquireAsync(["alpha"], "TEST-KEY", "16:9", Console.WriteLine, CancellationToken.None);
    Check(fallback.Count == 1, "Stale local response may be used during API outage.");
    Check(handler.ApiRequests == 2, "Stale fallback should not generate repeated API requests.");
    Console.WriteLine("PASS: older valid cache remains useful during 429");
}


async Task DurationScaledFootageSelection()
{
    foreach (var minutes in new[] { 1, 3, 5, 10, 15 })
    {
        int expected = minutes * 10;
        int planned = PixabayVideoService.TargetClipCount(TimeSpan.FromMinutes(minutes));
        int searches = PixabayVideoService.SuggestedQueryCount(planned);
        Check(planned == expected, "Target count mismatch for " + minutes + " minutes.");
        Check(searches == Math.Clamp((int)Math.Ceiling(expected / 5d), 6, 30),
            "Search plan size mismatch.");
        var handler = new PixabayStub { HitsPerQuery = 8 };
        using var http = new HttpClient(handler);
        var service = new PixabayVideoService(http,
            Path.Combine(baseDir, "duration-" + minutes), TimeSpan.Zero);
        var queries = Enumerable.Range(0, searches).Select(i => "topic-" + i).ToArray();
        var clips = await service.AcquireAsync(
            queries, "TEST-KEY", "16:9", null, CancellationToken.None, expected);
        Check(clips.Count == expected, "Not enough distinct clips.");
        Check(clips.Select(x => x.Id).Distinct().Count() == expected,
            "Duplicate clip IDs in the finished plan.");
        Check(handler.ApiRequests == searches && handler.VideoRequests == expected,
            "Every video was not sourced efficiently from one query result per topic.");
        var cached = await service.AcquireAsync(
            queries, "TEST-KEY", "16:9", null, CancellationToken.None, expected);
        Check(cached.Count == expected && handler.ApiRequests == searches &&
            handler.VideoRequests == expected, "Cached results were fetched again.");
        Console.WriteLine($"PASS: {minutes} min, {expected} unique shots from {searches} API requests");
    }
}

async Task SceneMoodAndNarrationOrdering()
{
    var fake = new PixabayStub { HitsPerQuery = 4 };
    fake.TagForHit = (query, hit) => query switch
    {
        "dark forest" when hit == 0 => "sunny forest vacation daylight",
        "dark forest" => "dark forest shadow night horror",
        "sunny garden" when hit == 0 => "garden horror shadow midnight",
        "sunny garden" => "happy sunny garden cheerful daylight",
        _ => query
    };
    using var http = new HttpClient(fake);
    var service = new PixabayVideoService(http,
        Path.Combine(baseDir, "scene-moods"), TimeSpan.Zero);
    var scenes = new[] {
        new PixabayFootageScene(1, "Someone walks into a frightening forest.",
            "dark forest", "ominous"),
        new PixabayFootageScene(2, "The ending is peaceful in a flowering garden.",
            "sunny garden", "upbeat")
    };
    var clips = await service.AcquireAsync(
        scenes.Select(x => x.SearchQuery), "TEST-KEY", "16:9", null,
        CancellationToken.None, 4, null, scenes);
    Check(clips.Count == 4, "Scene planner did not select four matching visuals.");
    Check(clips.Take(2).All(c => c.SearchQuery == "dark forest") &&
        clips.Skip(2).All(c => c.SearchQuery == "sunny garden"),
        "Scene clips are not in the same order as the narration.");
    Check(!clips.Any(c => c.Id == 2100 || c.Id == 2200),
        "Visual mood mismatch was accepted (sunny horror or dark celebration).");
    Check(clips.Select(x => x.Id).Distinct().Count() == 4,
        "Scene footage must not repeat identical Pixabay clip IDs.");
    Console.WriteLine("PASS: narration-ordered scenes select matching dark / upbeat footage");
}

async Task RejectWrongMoodAndUnrelatedTags()
{
    Check(PixabayVideoService.IsScriptVisualMatch(
        "dark forest", "forest shadows nighttime", "ominous"),
        "Dark relevant footage should be accepted.");
    Check(!PixabayVideoService.IsScriptVisualMatch(
        "dark forest", "sunny green forest vacation", "ominous"),
        "A scary documentary must reject bright vacation footage.");
    Check(!PixabayVideoService.IsScriptVisualMatch(
        "haunted hallway", "happy swimming beach", "ominous"),
        "A query must not accept unrelated search results.");
    var fake = new PixabayStub { HitsPerQuery = 4,
        TagForHit = (_, _) => "sunny ocean vacation daytime" };
    using var http = new HttpClient(fake);
    var service = new PixabayVideoService(http,
        Path.Combine(baseDir, "reject-mismatches"), TimeSpan.Zero);
    var scenes = new[] {
        new PixabayFootageScene(1, "A dark forest terrifies the villagers.",
            "dark forest", "ominous")
    };
    try
    {
        await service.AcquireAsync(["dark forest"], "TEST-KEY", "16:9",
            null, CancellationToken.None, 2, null, scenes);
        throw new Exception("Wrong-mood footage was accepted.");
    }
    catch (InvalidOperationException ex) when (
        ex.Message.Contains("no relevant", StringComparison.OrdinalIgnoreCase))
    {
        Check(fake.VideoRequests == 0,
            "Unrelated footage must not even be downloaded.");
    }
    Console.WriteLine("PASS: mismatched stock clips are rejected rather than rendered");
}

async Task SmallSceneShortfallCanRenderWithoutUnrelatedClips()
{
    // Reproduces the screenshot: 41 usable Pixabay clips out of 45 slots,
    // only two scene quotas slightly short. No unrelated replacements needed.
    var stub = new PixabayStub { HitsPerQuery = 7 };
    stub.HitsForQuery = q => q is "topic-0" or "topic-2" ? 3 : 7;
    using var http = new HttpClient(stub);
    var service = new PixabayVideoService(http,
        Path.Combine(baseDir, "41-of-45"), TimeSpan.Zero);
    var scenes = Enumerable.Range(0, 10)
        .Select(i => new PixabayFootageScene(i + 1,
            "Narration about topic " + i, "topic-" + i, "neutral")).ToArray();
    var logs = new List<string>();
    var clips = await service.AcquireAsync(scenes.Select(x => x.SearchQuery),
        "TEST-KEY", "16:9", logs.Add, CancellationToken.None, 45, null, scenes);
    Check(clips.Count == 41 && service.SceneFootageShortfall == 4,
        "41/45 scene-covered clips should continue into rendering.");
    Check(clips.Select(x => x.Id).Distinct().Count() == clips.Count,
        "Scene shortage recovery must not fabricate duplicate downloaded footage.");
    Check(scenes.All(x => clips.Any(c => c.SearchQuery == x.SearchQuery)),
        "Every narration scene must retain at least one relevant clip.");
    Check(logs.Any(x => x.Contains("extend", StringComparison.OrdinalIgnoreCase)),
        "The app must explain that existing scene shots will be extended.");
    Console.WriteLine("PASS: 41/45 relevant clips covers all 10 scenes with four extended shot slots");
}

async Task EmptySceneStillBlockedEvenAboveCoverageThreshold()
{
    // 40/45 is 89% coverage, but an entire missing scene must not
    // get filled with unrelated footage from a different subject.
    var stub = new PixabayStub { HitsPerQuery = 7,
        HitsForQuery = q => q == "topic-0" ? 0 : 7 };
    using var http = new HttpClient(stub);
    var service = new PixabayVideoService(http,
        Path.Combine(baseDir, "missing-scene"), TimeSpan.Zero);
    var scenes = Enumerable.Range(0, 10).Select(i =>
        new PixabayFootageScene(i + 1, "Scene " + i, "topic-" + i, "neutral")).ToArray();
    try
    {
        await service.AcquireAsync(scenes.Select(x => x.SearchQuery),
            "TEST-KEY", "16:9", null, CancellationToken.None, 45, null, scenes);
        throw new Exception("Completely missing narration scene must block.");
    }
    catch (InvalidOperationException e) when
        (e.Message.Contains("no relevant", StringComparison.OrdinalIgnoreCase))
    {
        Check(stub.VideoRequests == 40, "Only properly matched video files should download.");
        Console.WriteLine("PASS: a missing scene is not silently replaced with unrelated footage");
    }
}

async Task LargeSceneShortfallStillBlocked()
{
    // New documentary behavior: when EVERY scene is covered, extend the
    // appropriate scene shots instead of forcing 45 separate downloads.
    var stub = new PixabayStub { HitsPerQuery = 5,
        HitsForQuery = q =>
            int.TryParse(q["topic-".Length..], out var i) && i is 0 or 2 or 4 or 6 ? 4 : 3 };
    using var http = new HttpClient(stub);
    var service = new PixabayVideoService(http,
        Path.Combine(baseDir, "too-sparse"), TimeSpan.Zero);
    var scenes = Enumerable.Range(0, 10).Select(i =>
        new PixabayFootageScene(i + 1, "Scene " + i, "topic-" + i, "neutral")).ToArray();
    var matched = await service.AcquireAsync(scenes.Select(x => x.SearchQuery),
        "TEST-KEY", "16:9", null, CancellationToken.None, 45, null, scenes);
    Check(matched.Count == 34 && service.SceneFootageShortfall == 11,
        "All covered narration scenes should render even below previous 85% target.");
    Check(stub.VideoRequests == 34 && scenes.All(scene =>
        matched.Any(c => c.SearchQuery == scene.SearchQuery)),
        "Every narration scene must retain the correct subject's asset.");
    Console.WriteLine("PASS: 34/45 scene-covered video succeeds without unrelated shot repetition");
}

async Task RejectChromaScreenStock()
{
    Check(PixabayVideoService.IsChromaKeyStockMetadata(
        "animated campfire on green screen chroma key"),
        "Stock footage tagged green screen must be blocked.");
    Check(!PixabayVideoService.IsChromaKeyStockMetadata(
        "night forest dark green moss"),
        "Natural greenery must not be excluded from metadata alone.");
    var neonGreen = new byte[144 * 81 * 3];
    for (var i = 0; i < neonGreen.Length; i += 3)
    {
        neonGreen[i] = 2; neonGreen[i + 1] = 246; neonGreen[i + 2] = 10;
    }
    Check(StockVideoQualityService.IsChromaKeyFrame(neonGreen),
        "A flat neon-green video frame must be rejected.");
    var naturalForest = new byte[144 * 81 * 3];
    for (var i = 0; i < naturalForest.Length; i += 3)
    {
        naturalForest[i] = 64; naturalForest[i + 1] = 106;
        naturalForest[i + 2] = 57;
    }
    Check(!StockVideoQualityService.IsChromaKeyFrame(naturalForest),
        "Muted forest greenery should remain usable.");

    var stub = new PixabayStub { HitsPerQuery = 3 };
    using var http = new HttpClient(stub);
    var service = new PixabayVideoService(http,
        Path.Combine(baseDir, "chroma-reject"), TimeSpan.Zero);
    var scenes = new[] {
        new PixabayFootageScene(1, "An ominous spider waits in the forest.",
            "dark forest", "ominous")
    };
    stub.TagForHit = (_, _) => "dark forest night shadows";
    var clips = await service.AcquireAsync(["dark forest"], "TEST-KEY", "16:9",
        null, CancellationToken.None, 2, null, scenes,
        (path, _) => Task.FromResult(Path.GetFileName(path).StartsWith("2100-")));
    Check(clips.Count == 2 && clips.All(x => x.Id != 2100L),
        "Frame-detected chroma video must be replaced by another relevant result.");
    Console.WriteLine("PASS: green-screen and chroma-key stock rejected");
}

async Task VerifyCommonsLicenseAndImageFallback()
{
    Check(WikimediaCommonsImageService.IsCommerciallyReusableLicense(
        "CC BY 4.0", "https://creativecommons.org/licenses/by/4.0/", "Photo Author"),
        "CC BY with author and license link is reusable.");
    Check(!WikimediaCommonsImageService.IsMoodCompatible(
        "Australian spider sunny happy picnic", "ominous"),
        "Bright cheerful Commons imagery must not be used for a scary documentary.");
    Check(!WikimediaCommonsImageService.IsMoodCompatible(
        "haunted funeral scene", "upbeat"),
        "Upbeat scenes must reject horrific Commons imagery.");
    Check(WikimediaCommonsImageService.IsMoodCompatible(
        "Australian spider macro photograph", "ominous"),
        "Neutral relevant documentary photographs remain usable with dark grading.");
    Check(!WikimediaCommonsImageService.IsCommerciallyReusableLicense(
        "CC BY-SA 4.0", "https://creativecommons.org/licenses/by-sa/4.0/", "Photo Author"),
        "ShareAlike photos are not eligible for the conservative automatic pipeline.");
    Check(!WikimediaCommonsImageService.IsCommerciallyReusableLicense(
        "CC BY-NC 4.0", "", "Photo Author"),
        "Noncommercial-only photos must not enter monetized documentary videos.");
    Check(WikimediaCommonsImageService.IsCommerciallyReusableLicense(
        "CC0 1.0", "", ""), "Public-domain equivalent CC0 must be eligible.");
    var mock = new CommonsStub();
    using var http = new HttpClient(mock);
    var service = new WikimediaCommonsImageService(
        http, Path.Combine(baseDir, "commons"));
    var scene = new PixabayFootageScene(1,
        "The Australian spider scared parents.",
        "dark Australian spider", "ominous");
    var photos = await service.FindImagesAsync(scene, 2, null, CancellationToken.None);
    Check(photos.Count == 1 && photos[0].IsStillImage && photos[0].Id < 0,
        "Only properly licensed Commons images should be admitted.");
    Check(photos[0].License == "CC BY 4.0" &&
        photos[0].Attribution == "Photo Author" &&
        photos[0].SourcePage.Contains("commons.wikimedia.org"),
        "Attribution and file URL must survive media selection.");
    Check(mock.ApiCalls == 1 && mock.ImageCalls == 1,
        "One Commons API search should download only selected licensed images.");

    var pixabayStub = new PixabayStub { HitsPerQuery = 2 };
    pixabayStub.TagForHit = (_, _) => "dark forest shadows night";
    using var stockClient = new HttpClient(pixabayStub);
    var stock = new PixabayVideoService(stockClient,
        Path.Combine(baseDir, "hybrid"), TimeSpan.Zero);
    var scenes = new[] {
        new PixabayFootageScene(1, "Dark forest at night", "dark forest", "ominous")
    };
    var mixed = await stock.AcquireAsync(["dark forest"], "TEST-KEY", "16:9",
        null, CancellationToken.None, 3, null, scenes, null,
        (_, _, _) => Task.FromResult<IReadOnlyList<PixabayFlowClip>>(photos));
    Check(mixed.Count == 3 && mixed.Count(x => x.IsStillImage) == 1 &&
        mixed.Count(x => !x.IsStillImage) == 2,
        "Two relevant videos plus one Commons photo should fill a 3-shot scene.");
    Console.WriteLine("PASS: licensed Commons photo fallbacks, attribution and mixed scene video");
}

void ValidateNarrationTiming()
{
    var scenes = new[] {
        new PixabayFootageScene(1, "Short intro.", "intro title", "neutral"),
        new PixabayFootageScene(2,
            "A much longer part of the story talks about the televised episode and Australian broadcasters.",
            "television broadcast", "somber")
    };
    var durations = YouTubeFlowRenderService.PlanSceneDurations(scenes, 60d);
    Check(durations.Length == 2 && durations[1] > durations[0] &&
        Math.Abs(durations.Sum() - 60d) < 0.0001,
        "Longer narration segments must receive proportional footage time.");
    Console.WriteLine("PASS: footage timing follows narration length, not arbitrary equal splits");
}

async Task VerifyChatGptArtworkMixedIntoChronologicalScenes()
{
    var stock = new PixabayStub { HitsPerQuery = 3 };
    stock.TagForHit = (query, _) => query == "dark forest"
        ? "dark forest shadows night" : "sunny garden joyful flowers";
    using var http = new HttpClient(stock);
    var service = new PixabayVideoService(http,
        Path.Combine(baseDir, "stock-and-ai"), TimeSpan.Zero);
    var scenes = new[] {
        new PixabayFootageScene(1, "A chilling scene occurs in the forest.",
            "dark forest", "ominous"),
        new PixabayFootageScene(2, "The story ends on a brighter day in the garden.",
            "sunny garden", "upbeat")
    };
    var aiArtwork = new PixabayFlowClip(
        long.MinValue + 2, "scene-02.png",
        "Generated with ChatGPT (not archival footage)",
        "sunny garden", "The story ends on a brighter day in the garden.",
        true, "ChatGPT-generated by ZeroVideo", "AI-generated illustration", "");
    var matched = await service.AcquireAsync(
        scenes.Select(x => x.SearchQuery), "TEST-KEY", "16:9", null,
        CancellationToken.None, 4, null, scenes, null,
        (scene, _, _) => Task.FromResult<IReadOnlyList<PixabayFlowClip>>(
            scene.SceneNumber == 2 ? [aiArtwork] : []));
    Check(matched.Count == 4 && matched.Count(x => x.IsStillImage) == 1 &&
        matched.Count(x => !x.IsStillImage) == 3,
        "The documented mix should include three videos and one AI illustration.");
    Check(matched[3].License == "AI-generated illustration" &&
        matched[3].Id == long.MinValue + 2,
        "AI artwork provenance and distinct ID must survive selection.");
    Check(matched.Take(2).All(c => c.SearchQuery == "dark forest") &&
        matched.Skip(2).All(c => c.SearchQuery == "sunny garden"),
        "AI illustration must stay within its own narration scene.");
    Console.WriteLine("PASS: bounded ChatGPT illustration mixed in scene order and labeled AI-generated");
}

async Task RescueEmptySceneWithAiImage()
{
    var stub = new PixabayStub { HitsPerQuery = 0 };
    using var http = new HttpClient(stub);
    var service = new PixabayVideoService(http,
        Path.Combine(baseDir, "mandatory-ai"), TimeSpan.Zero);
    var scene = new PixabayFootageScene(20,
        "A night-time police confrontation outside a condominium in Florida.",
        "police outside condominium", "ominous");
    var rescue = new PixabayFlowClip(long.MinValue + 20, "scene-20.png",
        "Original AI illustration, not archival footage", scene.SearchQuery,
        scene.NarrationExcerpt, true, "ChatGPT by ZeroVideo",
        "AI-generated illustration", "");
    var callbackCalls = 0;
    var images = await service.AcquireAsync([scene.SearchQuery],
        "TEST-KEY", "16:9", null, CancellationToken.None, 5, null, [scene], null,
        (_, count, _) => {
            callbackCalls++;
            Check(count == -1, "Empty scene must be marked mandatory for AI rescue.");
            return Task.FromResult<IReadOnlyList<PixabayFlowClip>>([rescue]);
        });
    Check(callbackCalls == 1 && images.Count == 1 &&
        images[0].Id == rescue.Id && service.SceneFootageShortfall == 4,
        "One truthful scene-specific image should rescue five shot slots.");
    Console.WriteLine("PASS: zero-coverage scene rescued with original image instead of hard stop");
}

void VerifyFreshIdeaHistory()
{
    var folder = Path.Combine(baseDir, "idea-history");
    var history = new VideoIdeaHistory(folder);
    var first = new VideoIdeaHistory.Entry("Banned Cartoons",
        "Why the Pokemon Porygon Episode Was Banned",
        "The Porygon episode caused a broadcast controversy in Japan.");
    history.Add(first);
    history.Save();
    var reopened = new VideoIdeaHistory(folder);
    Check(reopened.Contains(first), "Exact duplicate must survive application restart.");
    Check(reopened.Contains(new("More Banned Cartoons new ideas",
        "The Banned Pokemon Porygon Episode",
        "Japan's Porygon episode caused a broadcast controversy.")),
        "Reworded titles and niche variants must match stored history.");
    Check(!reopened.Contains(new("Banned Cartoons",
        "Why the Peppa Pig Spider Episode Was Withdrawn",
        "Australian broadcasters declined an episode about spiders.")),
        "Different cartoon incidents must remain eligible.");
    Check(reopened.ForNiche("More Banned Cartoons new ideas").Count == 1,
        "Prior topics must be included in the exclusion prompt for niche variants.");
    Check(!new ZeroVideo.App.Models.ZeroVideoSettings().AllowRecycledIdeas,
        "Recycling must default off on fresh and older settings.");
    var settings=JsonSerializer.Deserialize<ZeroVideo.App.Models.ZeroVideoSettings>(
        "{\"AllowRecycledIdeas\":true}")!;
    Check(settings.AllowRecycledIdeas,"Opt-in must survive settings deserialization.");
    Check(!reopened.CanAccept(first,false,Array.Empty<VideoIdeaHistory.Entry>()),
        "Fresh generation rejects previous titles.");
    Check(reopened.CanAccept(first,true,Array.Empty<VideoIdeaHistory.Entry>()),
        "Opt-in permits prior topics.");
    Check(!reopened.CanAccept(first,true,new[]{first}),
        "Opt-in must never allow duplicates within the same batch.");
    Check(reopened.Contains(new("Cartoons","Episode 02: Why the Pokemon Porygon Episode Was Banned","")),
        "Series numbering must not hide a repeated subject.");

    File.WriteAllText(Path.Combine(folder,"shorts-recovery.json"),
        "[{\"Idea\":\"A rare Japanese snow festival\",\"Status\":\"Complete\"}]");
    File.WriteAllText(Path.Combine(folder,"longform-recovery.json"),
        "[{\"Idea\":\"The lost Italian lighthouse\",\"Status\":\"Pending\"}]");
    var migrated=new VideoIdeaHistory(folder);
    var shortIdea=new VideoIdeaHistory.Entry("Winter festivals","A rare Japanese snow festival","");
    var longIdea=new VideoIdeaHistory.Entry("History","The lost Italian lighthouse","");
    Check(migrated.Contains(shortIdea)&&migrated.Contains(longIdea),
        "Both automation queues must contribute to the same history.");
    Check(migrated.ForNiche("History").Any(x=>x.Title==longIdea.Title),
        "Manually queued topics with unknown niche must appear in exclusions.");
    var projects=Path.Combine(folder,"projects");
    var projectDir=Path.Combine(projects,"saved-video");
    Directory.CreateDirectory(projectDir);
    File.WriteAllText(Path.Combine(projectDir,"project.json"),
        "{\"Topic\":\"The lost Arctic expedition\",\"Title\":\"Edited title\"}");
    migrated.ImportSavedProjects(projects);
    migrated.Save();
    File.Delete(Path.Combine(folder,"shorts-recovery.json"));
    File.Delete(Path.Combine(folder,"longform-recovery.json"));
    var afterDeletion=new VideoIdeaHistory(folder);
    Check(afterDeletion.Contains(shortIdea)&&afterDeletion.Contains(longIdea)&&
        afterDeletion.Contains(new("History","The lost Arctic expedition","")),
        "Removing queue rows must not erase history; existing saved projects must also be migrated.");
    Console.WriteLine("PASS: shared idea history, legacy projects and queues, opt-in recycling and batch deduplication");
}

void VerifyYouTubeTopicRelevance()
{
    var scene = new PixabayFootageScene(1, "Vintage Mickey Mouse cartoons show Mickey Mouse smiling.",
        "vintage Mickey Mouse smiling", "calm");
    const string title = "Why Disney Hid an Entire Collection of Mickey Mouse-Era Cartoons";
    Check(YouTubeFlowClipService.IsTopicMatch(title, scene, "Mickey Mouse Classic Cartoon"),
        "Exact Mickey Mouse cartoon title must pass.");
    Check(!YouTubeFlowClipService.IsTopicMatch(title, scene, "Vintage smiling cartoon mouse"),
        "Generic mouse footage must not substitute for Mickey Mouse.");
    Check(!YouTubeFlowClipService.IsTopicMatch(title, scene, "Mickey Mouse gameplay walkthrough"),
        "Unrelated gameplay must not substitute for original animation.");
    Check(!YouTubeFlowClipService.IsTopicMatch(title, scene, "Tom and Jerry Cartoon", "Mickey Mouse smiling"),
        "Chapter metadata alone must not override unrelated video title.");
    var generic = new PixabayFootageScene(2, "The cartoons disappeared from television broadcasts.",
        "vintage television broadcast", "neutral");
    Check(!YouTubeFlowClipService.IsTopicMatch(title, generic, "Vintage television broadcast footage"),
        "Generic footage must not pass the named documentary identity gate.");
    Console.WriteLine("PASS: YouTube footage must match documentary and narration identity");
}

async Task VerifyUserSourcePriorityAndDisabledSources()
{
    var scene = new PixabayFootageScene(1,
        "A dark spider crawls beside a television broadcast.",
        "dark spider television", "ominous");
    var pix = new[]
    {
        new PixabayFlowClip(5001, "test-pix-1.mp4", "https://pixabay.com/",
            scene.SearchQuery, "dark spider television"),
        new PixabayFlowClip(5002, "test-pix-2.mp4", "https://pixabay.com/",
            scene.SearchQuery, "dark spider television"),
        new PixabayFlowClip(5003, "test-pix-3.mp4", "https://pixabay.com/",
            scene.SearchQuery, "dark spider television")
    };
    var commons = new PixabayFlowClip(-6001, "test-commons.webm",
        "https://commons.wikimedia.org/wiki/File:Spider.webm", scene.SearchQuery,
        "dark spider television", false, "Creator", "CC BY 4.0",
        "https://creativecommons.org/licenses/by/4.0/", "Wikimedia Commons");
    var pixCalls = 0;
    async Task<IReadOnlyList<PixabayFlowClip>> PixabayBatch(
        IReadOnlyList<int> budgets, CancellationToken ct)
    {
        pixCalls++;
        return await Task.FromResult(pix.Take(budgets[0]).ToArray());
    }
    Task<IReadOnlyList<PixabayFlowClip>> Other(
        string source, PixabayFootageScene _, int count, CancellationToken ct)
        => Task.FromResult<IReadOnlyList<PixabayFlowClip>>(
            source == YouTubeFlowSourceRouter.CommonsVideo ? [commons] : []);
    Task<PixabayFlowClip> Card(PixabayFootageScene _, CancellationToken ct)
        => Task.FromResult(new PixabayFlowClip(-100000,
            "scene-card.png", "Original narration", scene.SearchQuery,
            scene.NarrationExcerpt, true));

    var pixFirst = await YouTubeFlowSourceRouter.AssembleAsync(
        [scene], 3, [YouTubeFlowSourceRouter.Pixabay,
            YouTubeFlowSourceRouter.CommonsVideo],
        PixabayBatch, Other, Card, null, CancellationToken.None);
    Check(pixFirst.Count == 3 && pixFirst[0].MediaSource == "Pixabay" &&
        pixFirst[1].MediaSource == "Pixabay" &&
        pixFirst[2].MediaSource == "Pixabay",
        "Pixabay first must fill available slots before falling back to Wikimedia.");
    var youtube = new PixabayFlowClip(7001, "test-youtube.mp4",
        "https://www.youtube.com/watch?v=test", scene.SearchQuery, "matched chapter",
        false, "Original channel", "", "", "YouTube");
    var beforeYouTube = pixCalls;
    var youtubeFirst = await YouTubeFlowSourceRouter.AssembleAsync(
        [scene], 1, [YouTubeFlowSourceRouter.YouTube, YouTubeFlowSourceRouter.Pixabay,
            YouTubeFlowSourceRouter.ChatGpt, YouTubeFlowSourceRouter.CommonsVideo],
        PixabayBatch, (source, _, _, _) => Task.FromResult<IReadOnlyList<PixabayFlowClip>>(
            source == YouTubeFlowSourceRouter.YouTube ? [youtube] : []),
        Card, null, CancellationToken.None);
    Check(youtubeFirst.Count == 1 && youtubeFirst[0].Id == youtube.Id && pixCalls == beforeYouTube,
        "YouTube first must prevent any lower-priority calls when the quota is filled.");
    var youtubeUnavailable = await YouTubeFlowSourceRouter.AssembleAsync(
        [scene], 3, [YouTubeFlowSourceRouter.YouTube, YouTubeFlowSourceRouter.Pixabay,
            YouTubeFlowSourceRouter.ChatGpt, YouTubeFlowSourceRouter.CommonsVideo],
        PixabayBatch, Other, Card, null, CancellationToken.None);
    Check(youtubeUnavailable.Count == 3 && youtubeUnavailable.All(c => c.MediaSource == "Pixabay"),
        "Unavailable YouTube must fall back to Pixabay before AI or Wikimedia.");
    var commonsFirst = await YouTubeFlowSourceRouter.AssembleAsync(
        [scene], 3, [YouTubeFlowSourceRouter.CommonsVideo,
            YouTubeFlowSourceRouter.Pixabay],
        PixabayBatch, Other, Card, null, CancellationToken.None);
    Check(commonsFirst.Count == 3 &&
        commonsFirst[0].MediaSource == "Wikimedia Commons" &&
        commonsFirst[1].MediaSource == "Pixabay",
        "Moving Wikimedia Up must change the actual per-scene media order.");
    var oldPixCalls = pixCalls;
    var wikimediaOnly = await YouTubeFlowSourceRouter.AssembleAsync(
        [scene], 3, [YouTubeFlowSourceRouter.CommonsVideo],
        PixabayBatch, Other, Card, null, CancellationToken.None);
    Check(pixCalls == oldPixCalls &&
        wikimediaOnly.Count == 1 &&
        wikimediaOnly[0].MediaSource == "Wikimedia Commons",
        "Unchecking Pixabay must avoid all Pixabay API/download calls.");
    var noSource = await YouTubeFlowSourceRouter.AssembleAsync(
        [scene], 3, [YouTubeFlowSourceRouter.ChatGpt],
        PixabayBatch, Other, Card, null, CancellationToken.None);
    Check(noSource.Count == 1 && noSource[0].IsStillImage,
        "Empty enabled source must fall back to a truthful local narration card.");
    Console.WriteLine("PASS: checkboxes and Up/Down source priority change actual video source order");
}

void VerifyPhraseCaptionsAndStyles()
{
    var script="The door opened slowly as the lights went out.";
    var words=NarrationTimelineService.SplitWords(script);
    var groups=NarrationTimelineService.GroupCaptionWords(words);
    Check(groups.Any(g=>g.Count>=4)&&groups.SelectMany(g=>g).SequenceEqual(words),
        "Captions show readable phrases without dropping or reordering narration words.");
    var sections=new (string Script,double Duration,IReadOnlyList<(double Start,double End)> Speech)[]
    {
        (script,10,new[]{(0.2d,9.8d)}),
        ("The next chapter begins now.",2,new[]{(0.1d,1.95d)})
    };
    var cues=NarrationTimelineService.JoinSectionCaptionCues(sections,12);
    Check(cues.Any(c=>c.Time.Start>=9.99&&c.Words.Contains("next")) &&
        cues.All(c=>c.Time.Start>=0&&c.Time.End<=12&&c.Time.Duration>0)&&
        cues.Zip(cues.Skip(1)).All(p=>p.First.Time.End<=p.Second.Time.Start+0.00001),
        "A short second TTS section starts at its measured boundary rather than global word-rate estimate.");
    Check(cues.SelectMany(c=>c.Words).SequenceEqual(
        NarrationTimelineService.SplitWords(script+" The next chapter begins now.")),
        "Anchored cues preserve the entire narration.");
    Check(CaptionLayoutService.LandscapeMaxFontSize==76&&CaptionLayoutService.MaximumFontSize==84&&
        groups.All(g=>CaptionLayoutService.FitsInsideSafeWidth(g,true)&&CaptionLayoutService.FitsInsideSafeWidth(g,false)),
        "Larger captions still fit both aspect ratios.");
    var settings=new ZeroVideo.App.Models.ZeroVideoSettings();
    var scene=new PixabayFootageScene(1,"The lighthouse stood on a rocky cliff.","rocky lighthouse","neutral");
    var first=YouTubeFlowVisualPromptService.LocalSceneFingerprint("Lighthouse","16:9",scene,settings);
    var realistic=YouTubeFlowVisualPromptService.BuildLocalSceneDirection("Lighthouse",scene,settings.YouTubeFlowLocalImageStyle);
    Check(realistic.Contains("Photorealistic cinematic reconstruction"),
        "Default style must request a realistic scene.");
    settings.YouTubeFlowLocalImageStyle="Cartoon explainer";
    var cartoon=YouTubeFlowVisualPromptService.BuildLocalSceneDirection("Lighthouse",scene,settings.YouTubeFlowLocalImageStyle);
    Check(cartoon.Contains("Cartoon explainer")&&!cartoon.Contains("Photorealistic cinematic reconstruction")&&
        first!=YouTubeFlowVisualPromptService.LocalSceneFingerprint("Lighthouse","16:9",scene,settings),
        "Selecting another style changes both prompts and cache identity.");
    Check(LocalImageService.BuildFluxScenePrompt("","rocky lighthouse","lighthouse","Photorealistic",false)
        .Contains("Natural realistic photographic appearance"),
        "Realistic style reaches FLUX's actual generation prompt.");
    Console.WriteLine("PASS: larger phrase captions, measured TTS anchors and local visual styles");
}

async Task VerifyLocalAiSource()
{
    var scene=new PixabayFootageScene(1,"A lighthouse stands above a rocky coast.","rocky coastal lighthouse","ominous");
    var settings=new ZeroVideo.App.Models.ZeroVideoSettings
    { LocalImageCheckpointFile=LocalImageService.FluxGgufFileName };
    var key=YouTubeFlowVisualPromptService.LocalSceneFingerprint("Lost lighthouse","16:9",scene,settings);
    Check(key==YouTubeFlowVisualPromptService.LocalSceneFingerprint("Lost lighthouse","16:9",scene,settings),
        "Local image cache must be stable across resume.");
    Check(key!=YouTubeFlowVisualPromptService.LocalSceneFingerprint("Lost lighthouse","9:16",scene,settings),
        "Local cache must distinguish aspect ratio.");
    settings.LocalImageCheckpointFile=LocalImageService.QwenTurboChoice;
    Check(key!=YouTubeFlowVisualPromptService.LocalSceneFingerprint("Lost lighthouse","16:9",scene,settings),
        "Changing local model must not reuse another model's image.");
    var prompt=YouTubeFlowVisualPromptService.BuildLocalSceneDirection("Lost lighthouse",scene);
    Check(prompt.Contains("rocky coastal lighthouse")&&prompt.Contains("Dark suspenseful lighting"),
        "Local prompt must depict narration subject and mood.");
    var local=new PixabayFlowClip(YouTubeFlowVisualPromptService.LocalSceneMediaId(key),
        "local.png","Original illustration",scene.SearchQuery,scene.NarrationExcerpt,true,
        "Local AI","AI-generated illustration","","Local AI");
    var stock=new PixabayFlowClip(851,"stock.mp4","Stock",scene.SearchQuery,"lighthouse");
    var localCalls=0;
    var stockCalls=0;
    Task<IReadOnlyList<PixabayFlowClip>> Local(string source,PixabayFootageScene _,int maximum,CancellationToken ct)
    {
        if(source!=YouTubeFlowSourceRouter.LocalImage)return Task.FromResult<IReadOnlyList<PixabayFlowClip>>([]);
        localCalls++;
        Check(maximum==1,"Local AI is limited to one generated still per narration scene.");
        return Task.FromResult<IReadOnlyList<PixabayFlowClip>>([local]);
    }
    Task<IReadOnlyList<PixabayFlowClip>> Stock(IReadOnlyList<int> _,CancellationToken ct)
    {
        stockCalls++;
        return Task.FromResult<IReadOnlyList<PixabayFlowClip>>([stock]);
    }
    Task<PixabayFlowClip> Card(PixabayFootageScene _,CancellationToken ct)=>
        throw new InvalidOperationException("Unexpected fallback");
    var localOnly=await YouTubeFlowSourceRouter.AssembleAsync([scene],3,
        [YouTubeFlowSourceRouter.LocalImage],Stock,Local,Card,null,CancellationToken.None);
    Check(localOnly.Count==1&&localOnly[0].MediaSource=="Local AI"&&stockCalls==0,
        "Local-only source must render without stock requests.");
    var mixed=await YouTubeFlowSourceRouter.AssembleAsync([scene],2,
        [YouTubeFlowSourceRouter.LocalImage,YouTubeFlowSourceRouter.Pixabay],Stock,Local,Card,null,CancellationToken.None);
    Check(mixed.Count==2&&mixed[0].Id==local.Id&&mixed[1].Id==stock.Id,
        "Local priority must be honored before stock fills remaining slots.");
    var before=localCalls;
    var stockOnly=await YouTubeFlowSourceRouter.AssembleAsync([scene],1,
        [YouTubeFlowSourceRouter.Pixabay],Stock,Local,Card,null,CancellationToken.None);
    Check(stockOnly.Count==1&&localCalls==before,"Unchecked local source must never invoke GPU generation.");
    var failed=await YouTubeFlowSourceRouter.AssembleAsync([scene],1,
        [YouTubeFlowSourceRouter.LocalImage,YouTubeFlowSourceRouter.Pixabay],Stock,
        (_,_,_,_)=>throw new InvalidOperationException("Model missing"),Card,null,CancellationToken.None);
    Check(failed.Count==1&&failed[0].Id==stock.Id,"Local failure must continue to the next selected source.");
    Console.WriteLine("PASS: optional local AI source, model-aware cache, priority, disabled mode and fallback");
}

async Task VerifyPixabayNarrationTopicFiltering()
{
    var onTopic = new PixabayFootageScene(1,
        "The episode showed a spider crawling across a dark television screen.",
        "dark spider television", "ominous");
    Check(PixabayTopicRelevanceService.IsRelevant(
        onTopic, "The Dark Side of Cartoons",
        "dark spider television eerie shadows", out _),
        "Stock tags must actually depict concrete items in the narration.");
    var offTopic = new PixabayFootageScene(1,
        "The broadcast network discussed a children's animated episode.",
        "dark squirrel forest", "ominous");
    Check(!PixabayTopicRelevanceService.IsRelevant(
        offTopic, "The Dark Side of Cartoons",
        "dark squirrel forest night", out var reason) && reason.Contains("narration"),
        "A generic query can match Pixabay tags but must fail narration relevance.");
    var filler = new PixabayFootageScene(1,
        "Parents were worried about the television broadcast.",
        "parents television discussion", "tense");
    Check(!PixabayTopicRelevanceService.IsRelevant(
        filler, "Peppa Pig episode controversy",
        "parents television discussion nutella eating", out _),
        "Cartoon documentary cannot insert unrelated food/animals as filler.");
    var stub = new PixabayStub { HitsPerQuery = 3 };
    stub.TagForHit = (_, _) => "dark squirrel forest night";
    using var http = new HttpClient(stub);
    var service = new PixabayVideoService(http,
        Path.Combine(baseDir, "topic-gate"), TimeSpan.Zero);
    var chosen = await service.AcquireAsync([offTopic.SearchQuery],
        "TEST-KEY", "16:9", null, CancellationToken.None, 3, null, [offTopic],
        null, null, null, [3], true, "The Dark Side of Cartoons");
    Check(chosen.Count == 0 && stub.VideoRequests == 0,
        "No unrelated Pixar/Pixabay downloads when the query is unrelated to narration.");
    Console.WriteLine("PASS: Pixabay actual narration/topic relevance gate rejects generic and random clips");
}

void VerifyRightsReviewedScreencapImport()
{
    var folder = Path.Combine(baseDir, "approved-gallery-test");
    var media = Path.Combine(folder, "approved-screencaps");
    Directory.CreateDirectory(media);
    var scene = new PixabayFootageScene(9,
        "An episode of the animated show is discussed.",
        "cartoon episode television", "neutral");
    var source = YouTubeFlowSourceRouter.SpongeBob;
    var stem = "scene-09-spongebob-captures";
    File.WriteAllBytes(Path.Combine(media, stem + ".png"), new byte[8192]);
    Check(YouTubeFlowScreencapReviewService.FindApprovedImages(
        folder, scene, source).Count == 0,
        "Cartoon screenshot must NOT load merely because the user toggled a gallery.");
    File.WriteAllText(Path.Combine(media, stem + ".json"),
        JsonSerializer.Serialize(new {
            approvedForUse = false,
            sourceUrl = "https://thesbcommunity.com/captures/episode",
            usageBasis = "User has reviewed permission or fair-use needs",
            credit = "Original rights holder"
        }));
    Check(YouTubeFlowScreencapReviewService.FindApprovedImages(
        folder, scene, source).Count == 0,
        "User must explicitly approve screenshot use before import.");
    File.WriteAllText(Path.Combine(media, stem + ".json"),
        JsonSerializer.Serialize(new {
            approvedForUse = true,
            sourceUrl = "https://thesbcommunity.com/captures/episode",
            usageBasis = "User has reviewed permission or fair-use needs",
            credit = "Original rights holder"
        }));
    var approved = YouTubeFlowScreencapReviewService.FindApprovedImages(
        folder, scene, source);
    Check(approved.Count == 1 && approved[0].MediaSource == source &&
        approved[0].IsStillImage &&
        approved[0].SourcePage.Contains("thesbcommunity.com"),
        "Reviewed copyright screenshot may enter only its selected scene with credits.");
    Console.WriteLine("PASS: copyright-screened cartoon screencaps require explicit reviewed imports");
}

void VerifyTopicSpecificArtPrompts()
{
    var scene = new PixabayFootageScene(1,
        "Peppa Pig introduced a spider in a children's television episode.",
        "cartoon spider episode", "ominous");
    var prompt = YouTubeFlowVisualPromptService.BuildScenePrompt(
        "The Dark Side of Peppa Pig", scene, "16:9");
    Check(!prompt.Contains("Peppa Pig", StringComparison.OrdinalIgnoreCase) &&
        !prompt.Contains("piglet", StringComparison.OrdinalIgnoreCase) &&
        prompt.Contains("spider", StringComparison.OrdinalIgnoreCase) &&
        prompt.Contains("No franchise characters", StringComparison.OrdinalIgnoreCase),
        "Franchise scenes must request contextual art, not recognizable character likenesses.");
    var historical = YouTubeFlowVisualPromptService.BuildScenePrompt(
        "Disney's Town of Celebration", new PixabayFootageScene(
            28, "Neighborhood homes and privately governed property arrangements.",
            "suburban community agreements", "ominous"), "16:9");
    Check(historical.Contains("Celebration, Florida") &&
        historical.Contains("futuristic cities"),
        "Real-location scenes must avoid invented futuristic infrastructure.");
    var thumb = YouTubeFlowVisualPromptService.BuildThumbnailPrompt(
        "The Dark Side of Peppa Pig", scene.NarrationExcerpt,
        "Creepy Cartoon Commentary", "TOO SCARY?");
    Check(!thumb.Contains("Peppa Pig", StringComparison.OrdinalIgnoreCase) &&
        !thumb.Contains("piglet", StringComparison.OrdinalIgnoreCase) &&
        thumb.Contains("TOO SCARY?") && thumb.Contains("spider"),
        "A franchise thumbnail must keep scene context without copyrighted character prompts.");
    Check(ChatGptComposer.IsImageGenerationPrompt(prompt) &&
        ChatGptComposer.IsImageGenerationPrompt(thumb),
        "Both illustration and thumbnail prompts must enter ChatGPT image mode.");
    Console.WriteLine("PASS: copyright-safe contextual visuals, correct image routing and truthful subject prompts");
}

void VerifyChatGptGuardrailResponseFallback()
{
    var refusal = "We’re so sorry, but the image we created may violate our " +
        "guardrails concerning similarity to third-party content. Please retry or edit your prompt.";
    Check(ChatGptImageResponseGuard.IsRefusal(refusal),
        "Real ChatGPT third-party similarity refusal must be detected immediately.");
    Check(ChatGptImageResponseGuard.IsRefusal(
        "I cannot generate this image due to image policy restrictions."),
        "Explicit image-generation denial must enter fallback.");
    Check(!ChatGptImageResponseGuard.IsRefusal(
        "The documentary scene illustrates a spider and children's TV controversy."),
        "Normal image-related replies must not be marked refused.");
    Check(!ChatGptImageResponseGuard.IsRefusal(
        "Do not copy third-party cartoon art or official character screenshots."),
        "User prompt rules must not falsely trigger guardrail detection.");
    Console.WriteLine("PASS: image guardrail refusal recognized and normal scene text preserved");
}

async Task VerifyCommonsVideosAndLicenses()
{
    var fake = new CommonsVideoStub();
    using var client = new HttpClient(fake);
    var dir = Path.Combine(baseDir, "commons-video");
    var service = new WikimediaCommonsVideoService(client, dir);
    var scene = new PixabayFootageScene(1,
        "An eerie, shadowy forest scene at night.",
        "dark forest night", "ominous");
    var first = await service.FindVideosAsync(scene, 2, null, null, CancellationToken.None);
    Check(first.Count == 1 && first[0].MediaSource == "Wikimedia Commons" &&
        !first[0].IsStillImage && first[0].License == "CC BY 4.0" &&
        first[0].Attribution == "Video Author" &&
        first[0].FilePath.EndsWith(".webm", StringComparison.OrdinalIgnoreCase),
        "Wikimedia video must retain valid CC BY license, attribution and WebM media kind.");
    Check(first[0].SourcePage.StartsWith("https://commons.wikimedia.org/wiki/") &&
        File.Exists(first[0].FilePath), "Accepted Commons video needs a source page and local file.");
    Check(fake.ApiCalls == 1 && fake.VideoCalls == 1,
        "Only the selected eligible video may be downloaded.");
    var cached = new WikimediaCommonsVideoService(client, dir);
    var second = await cached.FindVideosAsync(scene, 1, null, null, CancellationToken.None);
    Check(second.Count == 1 && fake.ApiCalls == 1 && fake.VideoCalls == 1,
        "Fresh Commons API results and media files must be reused for this project.");
    Check(!WikimediaCommonsVideoService.IsAllowedVideoUrl(
        "https://evil.example/video.webm") &&
        WikimediaCommonsVideoService.IsAllowedVideoUrl(
        "https://upload.wikimedia.org/wikipedia/commons/example.webm"),
        "Only trusted HTTPS Wikimedia hosts may serve video files.");
    Console.WriteLine("PASS: Commons videos, licenses, source provenance, caching and safe downloads");
}

async Task VerifyOversizedCommonsDerivativeFallback()
{
    // The 500 MB hard cap remains a safety limit; a 600 MB transcode must
    // fall through to a smaller eligible rendition instead of aborting.
    var fake = new CommonsVideoStub { OversizedFirstDerivative = true };
    using var client = new HttpClient(fake);
    var service = new WikimediaCommonsVideoService(client,
        Path.Combine(baseDir, "commons-over-80mb"));
    var scene = new PixabayFootageScene(1,
        "A dark forest stands silent through the night.",
        "dark forest night", "ominous");
    var log = new List<string>();
    var matched = await service.FindVideosAsync(
        scene, 1, null, log.Add, CancellationToken.None);
    Check(matched.Count == 1 && File.Exists(matched[0].FilePath) &&
        new FileInfo(matched[0].FilePath).Length <=
            WikimediaCommonsVideoService.MaxVideoMegabytes * 1024L * 1024,
        "A 600 MB 480p transcode must not prevent selecting a smaller file.");
    Check(fake.VideoCalls == 2 && matched[0].FilePath.EndsWith(".webm") &&
        log.Any(x => x.Contains("Wikimedia video: scene 1", StringComparison.Ordinal)),
        "Service must skip >500MB file from headers before download and try smaller WebM.");
    Console.WriteLine("PASS: >500MB Wikimedia video falls back to smaller WebM transcode");
}

async Task VerifyMediumSizedCommonsVideoAllowed()
{
    // Real user issue: Wikimedia videos between 80 and 500 MB must now be
    // eligible, rather than automatically rejected as oversized.
    Check(WikimediaCommonsVideoService.MaxVideoMegabytes == 500,
        "Commons video download limit must be 500 MB.");
    var fake = new CommonsVideoStub { MediumFirstDerivative = true };
    using var client = new HttpClient(fake);
    var service = new WikimediaCommonsVideoService(client,
        Path.Combine(baseDir, "commons-96mb"));
    var scene = new PixabayFootageScene(1,
        "A dark forest stands silent through the night.",
        "dark forest night", "ominous");
    var matched = await service.FindVideosAsync(
        scene, 1, null, null, CancellationToken.None);
    Check(matched.Count == 1 && fake.VideoCalls == 1 &&
        matched[0].FilePath.EndsWith(".webm", StringComparison.OrdinalIgnoreCase),
        "A 96 MB Content-Length from Commons must be allowed as a valid video.");
    Console.WriteLine("PASS: Wikimedia video advertised at 96MB is accepted under 500MB limit");
}

void VerifyHistoricalVideoContextFiltering()
{
    var scene = new PixabayFootageScene(11,
        "A town's house committee considered changes to resident regulations.",
        "house committee", "neutral");
    Check(!WikimediaCommonsVideoService.IsRelevantToNarration(
        scene, "File:William Weld Discusses the House Committee on the Judiciary Impeachment Inquiry.webm",
        "A long historical interview with former governor William Weld."),
        "Do not pretend an unrelated named historical interview illustrates town rules.");
    Check(!WikimediaCommonsVideoService.IsRelevantToNarration(
        scene, "File:G. Gordon Liddy Recalls How the Watergate Burglars Were Caught.webm",
        "Watergate political interview about burglars"),
        "Unrelated politicians and historical speakers may not fill a neighborhood governance scene.");
    Check(WikimediaCommonsVideoService.IsRelevantToNarration(
        new PixabayFootageScene(11,
            "William Weld discusses the House Committee during an impeachment inquiry.",
            "house committee impeachment", "neutral"),
        "File:William Weld Discusses the House Committee on the Judiciary Impeachment Inquiry.webm",
        "Interview with William Weld about impeachment inquiry"),
        "Explicitly narrated historical speakers must remain eligible.");
    Check(!WikimediaCommonsVideoService.IsRelevantToNarration(
        new PixabayFootageScene(9,
            "Residents investigated a community's government and daily life.",
            "town government records", "neutral"),
        "File:Man Belongs to the Earth opening.webm",
        "1960s experimental documentary about earth and humanity"),
        "A keyword-only broad match should not pass when the narration contains no matching subject.");
    Console.WriteLine("PASS: historical speeches and unrelated movies excluded unless actually narrated");
}

async Task VerifyCommonsVideosInNarrationSequence()
{
    var fake = new CommonsVideoStub();
    using var mediaHttp = new HttpClient(fake);
    var service = new WikimediaCommonsVideoService(
        mediaHttp, Path.Combine(baseDir, "commons-into-storyboard"));
    var pixabayStub = new PixabayStub { HitsPerQuery = 0 };
    using var pixabayHttp = new HttpClient(pixabayStub);
    var pixabay = new PixabayVideoService(
        pixabayHttp, Path.Combine(baseDir, "commons-storyboard"), TimeSpan.Zero);
    var scene = new PixabayFootageScene(1,
        "The shadowy forest at night.",
        "dark forest night", "ominous");
    var matched = await pixabay.AcquireAsync(
        [scene.SearchQuery], "TEST-KEY", "16:9", null,
        CancellationToken.None, 4, null, [scene],
        null, null,
        (x, count, ct) => service.FindVideosAsync(x, count, null, null, ct));
    Check(matched.Count == 1 && matched[0].MediaSource == "Wikimedia Commons" &&
        matched[0].SearchQuery == scene.SearchQuery &&
        pixabay.SceneFootageShortfall == 3,
        "An actual scene may be rescued by Commons video without a Pixabay result or unrelated image.");
    Console.WriteLine("PASS: Commons video rescues an empty storyboard scene without breaking narration");
}

void VerifyActualNarrationCardRender()
{
    // The final fallback must produce a real PNG even if every remote
    // provider is unavailable. WPF image rendering requires an STA thread.
    var scene = new PixabayFootageScene(29,
        "Residents continued living, discussing shared decisions, and building community.",
        "neighbors discussing town rules", "calm");
    Exception? failure = null;
    string? path = null;
    var thread = new Thread(() =>
    {
        try
        {
            path = SceneFactCardService.Create(scene,
                Path.Combine(baseDir, "real-narration-card"));
        }
        catch (Exception ex) { failure = ex; }
    });
    thread.SetApartmentState(ApartmentState.STA);
    thread.Start();
    if (!thread.Join(TimeSpan.FromSeconds(25)))
        throw new Exception("Rendering the last-resort narration card timed out.");
    if (failure is not null)
        throw new Exception("WPF failed to generate a last-resort narration card.", failure);
    Check(path is not null && File.Exists(path) &&
        new FileInfo(path).Length > 2000,
        "A real fallback PNG must be created and available for FFmpeg.");
    Console.WriteLine("PASS: real 1920x1080 narration-based fallback PNG renders locally");
}

static void Check(bool result, string message)
{
    if (!result) throw new Exception("FAIL: " + message);
}

sealed class PixabayStub : HttpMessageHandler
{
    public int ApiRequests { get; private set; }
    public int VideoRequests { get; private set; }
    public bool AlwaysRateLimit { get; set; }
    public bool RateLimitFirstRequest { get; set; }
    public int RateLimitResponsesRemaining { get; set; }
    public string? RateLimitTerm { get; set; }
    public string ResetHeader { get; set; } = "60";
    public int HitsPerQuery { get; set; } = 1;
    public Func<string, int, string>? TagForHit { get; set; }
    public Func<string, int>? HitsForQuery { get; set; }

    protected override Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var uri = request.RequestUri ?? throw new Exception("Request URL was null.");
        if (uri.AbsolutePath.StartsWith("/api/videos", StringComparison.Ordinal))
        {
            ApiRequests++;
            var query = WebUtility.UrlDecode(
                Regex.Match(uri.Query, @"[?&]q=([^&]+)").Groups[1].Value);
            var limitedCount = RateLimitResponsesRemaining > 0;
            if (limitedCount) RateLimitResponsesRemaining--;
            var throttle = AlwaysRateLimit || limitedCount ||
                (RateLimitFirstRequest && ApiRequests == 1) ||
                query.Equals(RateLimitTerm, StringComparison.Ordinal);
            if (throttle)
            {
                var blocked = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
                blocked.Headers.TryAddWithoutValidation("X-RateLimit-Reset", ResetHeader);
                blocked.Content = new StringContent("API rate limit exceeded");
                return Task.FromResult(blocked);
            }
            var id = query switch
            {
                "alpha" => 1101L,
                "beta" => 1102L,
                "gamma" => 1103L,
                _ => 1104L
            };
            if (query.StartsWith("topic-", StringComparison.Ordinal) &&
                int.TryParse(query["topic-".Length..], out var topicIndex))
                id = 50000 + topicIndex * 100;
            if (query == "dark forest") id = 2100;
            if (query == "sunny garden") id = 2200;
            var json = JsonSerializer.Serialize(new
            {
                hits = Enumerable.Range(0, HitsForQuery?.Invoke(query) ?? HitsPerQuery).Select(i => new {
                        id = id + i,
                        pageURL = "https://pixabay.com/videos/example-" + (id + i),
                        tags = TagForHit?.Invoke(query, i) ?? query,
                        videos = new {
                            medium = new {
                                url = "https://cdn.pixabay.com/video/" + (id + i) + ".mp4",
                                width = 1280,
                                height = 720,
                                size = 8192L
                            }
                        }
                }).ToArray()
            });
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            });
        }
        if (uri.AbsolutePath.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase))
        {
            VideoRequests++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(new byte[8192])
            });
        }
        throw new Exception("Unexpected request in offline Pixabay test: " + uri.Host);
    }
}


sealed class CommonsStub : HttpMessageHandler
{
    public int ApiCalls { get; private set; }
    public int ImageCalls { get; private set; }

    protected override Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var path = request.RequestUri?.AbsolutePath ?? "";
        if (path.EndsWith("/w/api.php", StringComparison.Ordinal))
        {
            ApiCalls++;
            var json = JsonSerializer.Serialize(new
            {
                query = new {
                    pages = new object[] {
                        new {
                            pageid = 9001,
                            title = "File:Australian spider macro photograph.jpg",
                            imageinfo = new[] { new {
                                mime = "image/jpeg",
                                thumburl = "https://upload.wikimedia.org/wikipedia/commons/thumb/a/spider.jpg",
                                extmetadata = new {
                                    LicenseShortName = new { value = "CC BY 4.0" },
                                    LicenseUrl = new { value = "https://creativecommons.org/licenses/by/4.0/" },
                                    Artist = new { value = "<b>Photo Author</b>" },
                                    ImageDescription = new { value = "Australian spider macro image" },
                                    Restrictions = new { value = "" }
                                }
                            }}
                        },
                        new {
                            pageid = 9003,
                            title = "File:Australian national library building.jpg",
                            imageinfo = new[] { new {
                                mime = "image/jpeg",
                                thumburl = "https://upload.wikimedia.org/wikipedia/commons/thumb/c/library.jpg",
                                extmetadata = new {
                                    LicenseShortName = new { value = "CC BY 4.0" },
                                    LicenseUrl = new { value = "https://creativecommons.org/licenses/by/4.0/" },
                                    Artist = new { value = "Unrelated Author" },
                                    ImageDescription = new { value = "Australian library architecture" },
                                    Restrictions = new { value = "" }
                                }
                            }}
                        },
                        new {
                            pageid = 9002,
                            title = "File:Australian spider noncommercial.jpg",
                            imageinfo = new[] { new {
                                mime = "image/jpeg",
                                thumburl = "https://upload.wikimedia.org/wikipedia/commons/thumb/b/spider.jpg",
                                extmetadata = new {
                                    LicenseShortName = new { value = "CC BY-NC 4.0" },
                                    LicenseUrl = new { value = "https://creativecommons.org/licenses/by-nc/4.0/" },
                                    Artist = new { value = "<b>Restricted Author</b>" },
                                    ImageDescription = new { value = "Australian spider" },
                                    Restrictions = new { value = "" }
                                }
                            }}
                        }
                    }
                }
            });
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            });
        }
        if (path.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase))
        {
            ImageCalls++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(new byte[8192])
            });
        }
        throw new Exception("Unexpected Commons request: " + request.RequestUri);
    }
}


sealed class CommonsVideoStub : HttpMessageHandler
{
    public int ApiCalls { get; private set; }
    public int VideoCalls { get; private set; }
    public bool OversizedFirstDerivative { get; init; }
    public bool MediumFirstDerivative { get; init; }

    protected override Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var url = request.RequestUri?.ToString() ?? "";
        if (url.Contains("/w/api.php?", StringComparison.OrdinalIgnoreCase))
        {
            ApiCalls++;
            var json = JsonSerializer.Serialize(new
            {
                query = new
                {
                    pages = new object[] {
                        new {
                            pageid = 101,
                            title = "File:Dark forest night shadows.webm",
                            videoinfo = new[] { new {
                                mime = "video/webm", size = 12000000,
                                url = "https://upload.wikimedia.org/wikipedia/commons/a/source.webm",
                                derivatives = OversizedFirstDerivative
                                    ? new [] {
                                        new {
                                            src = "https://upload.wikimedia.org/wikipedia/commons/transcoded/a/forest.webm",
                                            type = "video/webm", width = 854, height = 480
                                        },
                                        new {
                                            src = "https://upload.wikimedia.org/wikipedia/commons/transcoded/a/forest-small.webm",
                                            type = "video/webm", width = 640, height = 360
                                        }
                                      }
                                    : new [] { new {
                                        src = "https://upload.wikimedia.org/wikipedia/commons/transcoded/a/forest.webm",
                                        type = "video/webm", width = 854, height = 480
                                    } },
                                extmetadata = new {
                                    LicenseShortName = new { value = "CC BY 4.0" },
                                    LicenseUrl = new { value = "https://creativecommons.org/licenses/by/4.0/" },
                                    Artist = new { value = "<b>Video Author</b>" },
                                    ImageDescription = new { value = "Dark forest night shadows under the moon" },
                                    Restrictions = new { value = "" }
                                }
                            }}
                        },
                        new {
                            pageid = 102,
                            title = "File:Dark forest night unlicensed.webm",
                            videoinfo = new[] { new {
                                mime = "video/webm", size = 5000000,
                                url = "https://upload.wikimedia.org/wikipedia/commons/b/forbidden.webm",
                                derivatives = Array.Empty<object>(),
                                extmetadata = new {
                                    LicenseShortName = new { value = "CC BY-SA 4.0" },
                                    LicenseUrl = new { value = "https://creativecommons.org/licenses/by-sa/4.0/" },
                                    Artist = new { value = "ShareAlike Author" },
                                    ImageDescription = new { value = "Dark forest night" },
                                    Restrictions = new { value = "" }
                                }
                            }}
                        },
                        new {
                            pageid = 103,
                            title = "File:Happy sunny forest vacation.webm",
                            videoinfo = new[] { new {
                                mime = "video/webm", size = 5000000,
                                url = "https://upload.wikimedia.org/wikipedia/commons/c/irrelevant.webm",
                                derivatives = Array.Empty<object>(),
                                extmetadata = new {
                                    LicenseShortName = new { value = "CC0 1.0" },
                                    LicenseUrl = new { value = "" },
                                    Artist = new { value = "" },
                                    ImageDescription = new { value = "Sunny happy vacation in the forest" },
                                    Restrictions = new { value = "" }
                                }
                            }}
                        }
                    }
                }
            });
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            });
        }
        if (url.EndsWith(".webm", StringComparison.OrdinalIgnoreCase))
        {
            VideoCalls++;
            var body = new ByteArrayContent(new byte[8192]);
            if (url.EndsWith("/forest.webm", StringComparison.OrdinalIgnoreCase))
            {
                if (OversizedFirstDerivative)
                    body.Headers.ContentLength = 600L * 1024 * 1024;
                else if (MediumFirstDerivative)
                    body.Headers.ContentLength = 96L * 1024 * 1024;
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = body
            });
        }
        throw new Exception("Unexpected Commons video URL: " + request.RequestUri);
    }
}
