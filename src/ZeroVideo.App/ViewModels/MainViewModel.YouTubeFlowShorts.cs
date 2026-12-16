using System.Collections.ObjectModel;
using System.Security.Cryptography;
using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Text;
using System.Windows.Input;
using ZeroVideo.App.Infrastructure;
using ZeroVideo.App.Models;
using ZeroVideo.App.Services;

namespace ZeroVideo.App.ViewModels;

/// <summary>
/// Isolated one-tab production workflow: ideas -> script -> voice -> Pixabay -> FFmpeg.
/// Does not change legacy Shorts, Long Form or Publishing implementations.
/// </summary>
public sealed partial class MainViewModel
{
    private string _youTubeFlowShortsNiche = "Documentary facts";
    private int _youTubeFlowShortsIdeaCount = 6;
    private VideoIdea? _youTubeFlowShortsSelectedIdea;
    private string _youTubeFlowShortsTitle = "";
    private string _youTubeFlowShortsScript = "";
    private string _youTubeFlowShortsMinutes = "1:00";
    private string _youTubeFlowShortsStatus = "Enter a niche or paste a script to begin.";
    private string _youTubeFlowShortsOutput = "";
    private string _youTubeFlowShortsQueueTitles = "";
    private string _youTubeFlowShortsQueueStatus = "Paste one title per line, then Start Video Queue.";
    private string? _youTubeFlowShortsQueueFolder;
    private bool _youTubeFlowShortsBatchVoiceConfirmed;
    private string _youTubeFlowShortsSourceStatus = "Select sources and set priority (top = first choice).";

    public ObservableCollection<YouTubeFlowMediaSourceOption> YouTubeFlowShortsMediaSources { get; } =
    [
        new(YouTubeFlowSourceRouter.YouTube, "YouTube — Relevant Clips",
            "yt-dlp downloads matched chapter segments with on-video channel credits"),
        new(YouTubeFlowSourceRouter.Pixabay, "Pixabay — Stock Videos",
            "Scene/topic-matched footage; requires Pixabay API key"),
        new(YouTubeFlowSourceRouter.ChatGpt, "ChatGPT — Original Images",
            "Contextual illustrations; no franchise character lookalikes"),
        new(YouTubeFlowSourceRouter.LocalImage, "Local AI — Image Generation",
            "Uses the installed Local Images model; one original illustration per narration scene (offline generation)",
            false),
        new(YouTubeFlowSourceRouter.CommonsVideo, "Wikimedia Commons — Videos",
            "Public-domain, CC0 or verified CC BY videos"),
        new(YouTubeFlowSourceRouter.CommonsPhoto, "Wikimedia Commons — Photos",
            "Commercially reusable still photos with source credits"),
        new(YouTubeFlowSourceRouter.SpongeBob, "SpongeBob Captures",
            "Copyright review required; approved user-imported stills only",
            false, true),
        new(YouTubeFlowSourceRouter.AnimationScreencaps, "Animation Screencaps",
            "Copyright review required; approved user-imported stills only",
            false, true),
        new(YouTubeFlowSourceRouter.Intanibase, "Internet Animation Database",
            "Copyright review required; approved user-imported stills only",
            false, true),
        new(YouTubeFlowSourceRouter.Bulbagarden, "Bulbagarden Archives",
            "Copyright review required; approved user-imported stills only",
            false, true)
    ];
    public string YouTubeFlowShortsSourceStatus
    {
        get => _youTubeFlowShortsSourceStatus;
        private set => Set(ref _youTubeFlowShortsSourceStatus, value);
    }
    public ICommand MoveYouTubeFlowShortsSourceUpCommand { get; private set; } = null!;
    public ICommand MoveYouTubeFlowShortsSourceDownCommand { get; private set; } = null!;
    public ICommand OpenYouTubeFlowShortsScreencapFolderCommand { get; private set; } = null!;

    public IReadOnlyList<string> YouTubeFlowShortsLocalImageStyles => YouTubeFlowVisualPromptService.LocalStyles;
    public ObservableCollection<int> YouTubeFlowShortsIdeaCounts { get; } = [3, 6, 10];
    public IReadOnlyList<string> YouTubeFlowShortsDurations { get; } = ["1:00", "1:30", "2:00"];
    public ObservableCollection<VideoIdea> YouTubeFlowShortsIdeas { get; } = [];
    public string YouTubeFlowShortsNiche { get => _youTubeFlowShortsNiche; set => Set(ref _youTubeFlowShortsNiche, value); }
    public int YouTubeFlowShortsIdeaCount { get => _youTubeFlowShortsIdeaCount; set => Set(ref _youTubeFlowShortsIdeaCount, value); }
    public VideoIdea? YouTubeFlowShortsSelectedIdea { get => _youTubeFlowShortsSelectedIdea; set => Set(ref _youTubeFlowShortsSelectedIdea, value); }
    public string YouTubeFlowShortsTitle { get => _youTubeFlowShortsTitle; set => Set(ref _youTubeFlowShortsTitle, value); }
    public string YouTubeFlowShortsScript { get => _youTubeFlowShortsScript; set => Set(ref _youTubeFlowShortsScript, value); }
    public string YouTubeFlowShortsMinutes { get => _youTubeFlowShortsMinutes; set { if (!JobRunning && YouTubeFlowShortsDurations.Contains(value)) Set(ref _youTubeFlowShortsMinutes, value); } }
    private int ShortsTargetSeconds => YouTubeFlowShortsProductionPolicy.Seconds(YouTubeFlowShortsMinutes);
    public string YouTubeFlowShortsRatio => "9:16";
    public IReadOnlyList<string> YouTubeFlowShortsAspectRatios { get; } = ["9:16"];
    public string YouTubeFlowShortsStatus { get => _youTubeFlowShortsStatus; private set => Set(ref _youTubeFlowShortsStatus, value); }
    public string YouTubeFlowShortsOutput { get => _youTubeFlowShortsOutput; private set => Set(ref _youTubeFlowShortsOutput, value); }
    public bool YouTubeFlowShortsManualInputEnabled => _youTubeFlowShortsQueueFolder is null;
    public string YouTubeFlowShortsQueueTitles { get => _youTubeFlowShortsQueueTitles; set => Set(ref _youTubeFlowShortsQueueTitles, value); }
    public string YouTubeFlowShortsQueueStatus { get => _youTubeFlowShortsQueueStatus; private set => Set(ref _youTubeFlowShortsQueueStatus, value); }
    public ObservableCollection<string> YouTubeFlowShortsQueueResults { get; } = [];
    public ICommand GenerateYouTubeFlowShortsIdeasCommand { get; private set; } = null!;
    public ICommand UseYouTubeFlowShortsIdeaCommand { get; private set; } = null!;
    public ICommand GenerateYouTubeFlowShortsScriptCommand { get; private set; } = null!;
    public ICommand BuildYouTubeFlowShortsCommand { get; private set; } = null!;
    public ICommand SaveYouTubeFlowShortsSettingsCommand { get; private set; } = null!;
    public ICommand BrowseYouTubeFlowShortsMusicCommand { get; private set; } = null!;
    public ICommand OpenYouTubeFlowShortsOutputCommand { get; private set; } = null!;
    public ICommand StartYouTubeFlowShortsQueueCommand { get; private set; } = null!;
    private void InitializeYouTubeFlowShortsCommands()
    {
        LoadYouTubeFlowShortsMediaSources();
        MoveYouTubeFlowShortsSourceUpCommand = new AsyncItemCommand<YouTubeFlowMediaSourceOption>(
            item => { MoveYouTubeFlowShortsSource(item, -1); return Task.CompletedTask; });
        MoveYouTubeFlowShortsSourceDownCommand = new AsyncItemCommand<YouTubeFlowMediaSourceOption>(
            item => { MoveYouTubeFlowShortsSource(item, 1); return Task.CompletedTask; });
        OpenYouTubeFlowShortsScreencapFolderCommand = new RelayCommand(() =>
        {
            var target = Path.Combine(YouTubeFlowShortsPublishingFolder(), "approved-screencaps");
            Directory.CreateDirectory(target);
            Process.Start(new ProcessStartInfo("explorer.exe", "\"" + target + "\"")
                { UseShellExecute = true });
            YouTubeFlowShortsSourceStatus = "Use the screencap-review.json and README instructions. " +
                "Only manually approved, rights-reviewed frames can enter the render.";
        });
        GenerateYouTubeFlowShortsIdeasCommand = new AsyncCommand(() =>
            RunManagedJobAsync("YouTube Flow Shorts — Ideas", GenerateYouTubeFlowShortsIdeasAsync));
        UseYouTubeFlowShortsIdeaCommand = new RelayCommand(() =>
        {
            if (YouTubeFlowShortsSelectedIdea is null || !YouTubeFlowShortsManualInputEnabled) return;
            YouTubeFlowShortsTitle = YouTubeFlowShortsSelectedIdea.Title;
            YouTubeFlowShortsStatus = "Idea selected. Generate a script or paste your own.";
        });
        GenerateYouTubeFlowShortsScriptCommand = new AsyncCommand(() =>
            RunManagedJobAsync("YouTube Flow Shorts — Script", GenerateYouTubeFlowShortsScriptAsync));
        BrowseYouTubeFlowShortsMusicCommand = new RelayCommand(() =>
        {
            var dialog=new Microsoft.Win32.OpenFileDialog
            {
                Title="Select YouTube Flow Shorts background music",
                Filter="Audio files|*.mp3;*.wav;*.m4a;*.aac;*.flac;*.ogg|All files|*.*",
                CheckFileExists=true
            };
            if(dialog.ShowDialog()!=true)return;
            Settings.YouTubeFlowShortsMusicPath=dialog.FileName;
            Settings.YouTubeFlowShortsAddMusic=true;
            Raise(nameof(Settings));
            YouTubeFlowShortsStatus="Background music selected. Save output settings to retain your choices.";
        });
        SaveYouTubeFlowShortsSettingsCommand = new AsyncCommand(async () =>
        {
            await _settingsService.SaveAsync(Settings);
            YouTubeFlowShortsStatus = "YouTube Flow Shorts settings saved locally.";
        });
        BuildYouTubeFlowShortsCommand = new AsyncCommand(() =>
            RunManagedJobAsync("YouTube Flow Shorts — Stock Video", BuildYouTubeFlowShortsAsync));
        StartYouTubeFlowShortsQueueCommand = new AsyncCommand(() =>
            RunManagedJobAsync("YouTube Flow Shorts — Video Queue", RunYouTubeFlowShortsQueueAsync));
        OpenYouTubeFlowShortsOutputCommand = new RelayCommand(() =>
        {
            if (string.IsNullOrWhiteSpace(YouTubeFlowShortsOutput)) return;
            var folder = Path.GetDirectoryName(YouTubeFlowShortsOutput);
            if (folder is not null && Directory.Exists(folder))
                Process.Start(new ProcessStartInfo("explorer.exe", "\"" + folder + "\"")
                    { UseShellExecute = true });
        });
    }

    private static string YouTubeFlowShortsSourcePreferencesFile =>
        Path.Combine(AppPaths.DataDirectory, "youtube-flow-shorts-media-sources-v1.json");

    private sealed record ShortsSourcePreference(string Id, bool Enabled);

    private void LoadYouTubeFlowShortsMediaSources()
    {
        try
        {
            if (File.Exists(YouTubeFlowShortsSourcePreferencesFile))
            {
                var preferences = JsonSerializer.Deserialize<List<ShortsSourcePreference>>(
                    File.ReadAllText(YouTubeFlowShortsSourcePreferencesFile));
                if (preferences is not null && preferences.Any(p => p.Id == YouTubeFlowSourceRouter.YouTube))
                {
                    foreach (var saved in preferences)
                    {
                        var option = YouTubeFlowShortsMediaSources.FirstOrDefault(x => x.Id == saved.Id);
                        if (option is null) continue;
                        option.IsEnabled = saved.Enabled;
                        var current = YouTubeFlowShortsMediaSources.IndexOf(option);
                        YouTubeFlowShortsMediaSources.Move(current,
                            Math.Min(YouTubeFlowShortsMediaSources.Count - 1,
                                Math.Max(0, preferences.IndexOf(saved))));
                    }
                }
            }
        }
        catch (Exception ex)
        {
            YouTubeFlowShortsSourceStatus = "Default media source priorities loaded: " + ex.Message;
        }
        foreach (var source in YouTubeFlowShortsMediaSources)
            source.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(YouTubeFlowMediaSourceOption.IsEnabled))
                    SaveYouTubeFlowShortsMediaSources();
            };
    }

    private void MoveYouTubeFlowShortsSource(YouTubeFlowMediaSourceOption item, int movement)
    {
        var index = YouTubeFlowShortsMediaSources.IndexOf(item);
        if (index < 0 || index + movement < 0 ||
            index + movement >= YouTubeFlowShortsMediaSources.Count) return;
        YouTubeFlowShortsMediaSources.Move(index, index + movement);
        SaveYouTubeFlowShortsMediaSources();
    }

    private void SaveYouTubeFlowShortsMediaSources()
    {
        try
        {
            Directory.CreateDirectory(AppPaths.DataDirectory);
            var preferences = YouTubeFlowShortsMediaSources.Select(x =>
                new ShortsSourcePreference(x.Id, x.IsEnabled)).ToArray();
            File.WriteAllText(YouTubeFlowShortsSourcePreferencesFile,
                JsonSerializer.Serialize(preferences, new JsonSerializerOptions
                    { WriteIndented = true }));
            YouTubeFlowShortsSourceStatus =
                "Saved priorities: " + string.Join(" > ",
                    YouTubeFlowShortsMediaSources.Where(x => x.IsEnabled).Select(x => x.Name));
        }
        catch (Exception ex)
        {
            YouTubeFlowShortsSourceStatus = "Could not save media priority settings: " + ex.Message;
        }
    }

    private string[] EnabledYouTubeFlowShortsMediaSources()
        => YouTubeFlowSourceRouter.NormalizeOrder(
            YouTubeFlowShortsMediaSources.Where(x => x.IsEnabled).Select(x => x.Id)).ToArray();

    private async Task GenerateYouTubeFlowShortsIdeasAsync()
    {
        try
        {
            if (string.IsNullOrWhiteSpace(YouTubeFlowShortsNiche))
                throw new InvalidOperationException("Enter a niche before generating ideas.");
            YouTubeFlowShortsStatus = "Generating YouTube Flow Shorts ideas with ChatGPT...";
            await PrepareIdeaGenerationAsync();
            var response = await _chat.GenerateVideoIdeasAsync(
                YouTubeFlowShortsNiche.Trim(), YouTubeFlowShortsIdeaCount, Settings, Log, _cts.Token);
            using var document = JsonDocument.Parse(response);
            var root = document.RootElement;
            if (root.GetProperty("response_type").GetString() != "zerovideo_ideas_v1")
                throw new InvalidDataException("Unexpected idea response type.");
            YouTubeFlowShortsIdeas.Clear();
            foreach (var idea in root.GetProperty("ideas").EnumerateArray())
            {
                var title = GetString(idea, "title");
                var hook = GetString(idea, "hook");
                if (string.IsNullOrWhiteSpace(title) || string.IsNullOrWhiteSpace(hook)) continue;
                YouTubeFlowShortsIdeas.Add(new VideoIdea
                {
                    Title = title, Hook = hook, Niche = YouTubeFlowShortsNiche.Trim()
                });
            }
            YouTubeFlowShortsSelectedIdea = YouTubeFlowShortsIdeas.FirstOrDefault();
            YouTubeFlowShortsStatus = YouTubeFlowShortsIdeas.Count +
                " ideas ready. Select an idea and choose Use selected.";
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) { YouTubeFlowShortsStatus = "Ideas failed: " + ex.Message; Fail(ex); }
    }

    private async Task RunYouTubeFlowShortsQueueAsync()
    {
        var titles = YouTubeFlowQueuePolicy.ParseTitles(YouTubeFlowShortsQueueTitles);
        if (titles.Length == 0)
        {
            YouTubeFlowShortsQueueStatus = "Paste at least one video title.";
            throw new InvalidOperationException(YouTubeFlowShortsQueueStatus);
        }

        // A separate batch workspace avoids overwriting even an identical earlier queue.
        var batchRoot = Path.Combine(Settings.ProjectsRoot, "YouTube Flow Shorts",
            "Batch-" + DateTime.Now.ToString("yyyyMMdd-HHmmssfff") + "-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(batchRoot);
        YouTubeFlowShortsQueueResults.Clear();
        foreach (var (title, index) in titles.Select((title, index) => (title, index)))
            YouTubeFlowShortsQueueResults.Add($"{index + 1:00} | Pending | {title}");
        _youTubeFlowShortsBatchVoiceConfirmed = false;
        var completed = 0;
        try
        {
            for (var index = 0; index < titles.Length; index++)
            {
                _cts.Token.ThrowIfCancellationRequested();
                var title = titles[index];
                _youTubeFlowShortsQueueFolder = YouTubeFlowQueuePolicy.ItemFolder(batchRoot, index + 1, title);
                Raise(nameof(YouTubeFlowShortsManualInputEnabled));
                YouTubeFlowShortsTitle = title;
                YouTubeFlowShortsScript = "";
                YouTubeFlowShortsOutput = "";
                YouTubeFlowShortsQueueStatus = $"Video {index + 1}/{titles.Length}: {title}";
                YouTubeFlowShortsQueueResults[index] = $"{index + 1:00} | Writing | {title}";
                try
                {
                    await GenerateYouTubeFlowShortsScriptAsync();
                    _cts.Token.ThrowIfCancellationRequested();
                    YouTubeFlowShortsQueueResults[index] = $"{index + 1:00} | Producing | {title}";
                    await BuildYouTubeFlowShortsAsync();
                    _cts.Token.ThrowIfCancellationRequested();
                    if (!File.Exists(YouTubeFlowShortsOutput) || new FileInfo(YouTubeFlowShortsOutput).Length == 0)
                        throw new IOException("Video output is missing or empty.");
                    YouTubeFlowShortsQueueResults[index] = $"{index + 1:00} | Complete | {title}";
                    completed++;
                }
                catch (OperationCanceledException)
                {
                    YouTubeFlowShortsQueueResults[index] = $"{index + 1:00} | Canceled | {title}";
                    throw;
                }
                catch (Exception ex)
                {
                    YouTubeFlowShortsQueueResults[index] = $"{index + 1:00} | Failed | {title}: {ex.Message}";
                    throw;
                }
            }
            YouTubeFlowShortsQueueStatus = $"Completed {completed}/{titles.Length} videos. Folder: {batchRoot}";
        }
        catch (OperationCanceledException)
        {
            YouTubeFlowShortsQueueStatus = $"Stopped after {completed}/{titles.Length} videos. Saved files remain in {batchRoot}";
            throw;
        }
        catch (Exception ex)
        {
            YouTubeFlowShortsQueueStatus = $"Stopped after {completed}/{titles.Length} videos: {ex.Message}. Files: {batchRoot}";
            throw;
        }
        finally
        {
            _youTubeFlowShortsQueueFolder = null;
            _youTubeFlowShortsBatchVoiceConfirmed = false;
            Raise(nameof(YouTubeFlowShortsManualInputEnabled));
        }
    }

    private async Task GenerateYouTubeFlowShortsScriptAsync()
    {
        try
        {
            if (string.IsNullOrWhiteSpace(YouTubeFlowShortsTitle))
                throw new InvalidOperationException("Choose a video idea or enter a title first.");
            YouTubeFlowShortsStatus = "Writing narration script...";
            var words = (int)Math.Round(ShortsTargetSeconds * 135 / 60d);
            var prompt =
                "Write an original, complete, accurate voiceover narration script for a faceless " +
                "vertical YouTube Short documentary titled: " + YouTubeFlowShortsTitle + ". " +
                "Aim for approximately " + words +
                " spoken words for exactly " + ShortsTargetSeconds + " seconds. " +
                "Use an immediate hook, clear narrative flow, strong transitions and a meaningful ending. " +
                "Avoid production directions, captions, timestamps, headings and stock footage instructions " +
                "inside the spoken narration. Avoid unfounded claims or fabricated real events. " +
                "Return ONLY one valid JSON object in a fenced json code block with exactly the schema " +
                "{\"response_type\":\"youtube_flow_script_v1\",\"script\":\"Full spoken narration text\"}.";
            var result = await _chat.GenerateTextAsync(
                new VideoProject { Title = YouTubeFlowShortsTitle, Topic = YouTubeFlowShortsTitle },
                Settings, prompt, Log, _cts.Token);
            using var doc = JsonDocument.Parse(result);
            if (GetString(doc.RootElement, "response_type") != "youtube_flow_script_v1")
                throw new InvalidDataException("Script response was not in the expected JSON format.");
            var script = GetString(doc.RootElement, "script");
            if (script.Length < 100)
                throw new InvalidDataException("Generated script was too short. Retry script generation.");
            YouTubeFlowShortsScript = script;
            YouTubeFlowShortsStatus = "Script ready. Review/edit it, then select Create video.";
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) { YouTubeFlowShortsStatus = "Script failed: " + ex.Message; if (_youTubeFlowShortsQueueFolder is not null) throw; Fail(ex); }
    }

    private string YouTubeFlowShortsPublishingFolder()
    {
        if (!string.IsNullOrWhiteSpace(YouTubeFlowShortsOutput))
        {
            var existing = Path.GetDirectoryName(YouTubeFlowShortsOutput);
            if (!string.IsNullOrWhiteSpace(existing) && Directory.Exists(existing) &&
                File.Exists(Path.Combine(existing, "script.txt")))
                return existing;
        }
        var filename = new string(YouTubeFlowShortsTitle
            .Where(c => !Path.GetInvalidFileNameChars().Contains(c)).Take(70).ToArray()).Trim();
        if (string.IsNullOrWhiteSpace(filename)) filename = "Untitled Documentary";
        var folder = Path.Combine(Settings.ProjectsRoot, "YouTube Flow Shorts",
            "Publishing Assets", filename);
        Directory.CreateDirectory(folder);
        return folder;
    }

    private async Task BuildYouTubeFlowShortsAsync()
    {
        try
        {
            if (YouTubeFlowShortsScript.Trim().Length < 100)
                throw new InvalidOperationException("Paste a full narration script or generate one first.");
            var targetSeconds = ShortsTargetSeconds;
            var exportOptions=YouTubeFlowRenderService.ExportOptions(new ZeroVideoSettings {
                YouTubeFlowExportSrt=Settings.YouTubeFlowShortsExportSrt,
                YouTubeFlowBurnCaptions=Settings.YouTubeFlowShortsBurnCaptions,
                YouTubeFlowAddMusic=Settings.YouTubeFlowShortsAddMusic,
                YouTubeFlowMusicPath=Settings.YouTubeFlowShortsMusicPath,
                YouTubeFlowMusicDb=Settings.YouTubeFlowShortsMusicDb,
                YouTubeFlowSfxHook=Settings.YouTubeFlowShortsSfxHook
            });
            if(exportOptions.AddBackgroundMusic &&
                (string.IsNullOrWhiteSpace(exportOptions.BackgroundMusicPath)||
                 !File.Exists(exportOptions.BackgroundMusicPath)))
                throw new FileNotFoundException("Select a valid YouTube Flow Shorts background music file or turn Music off.");
            // Save choices before any expensive TTS / media work, and snapshot
            // them for the current render so mid-job UI edits cannot change it.
            await _settingsService.SaveAsync(Settings);
            var mediaSourceOrder = EnabledYouTubeFlowShortsMediaSources();
            var localSettings=new ZeroVideoSettings
            {
                LocalImageCheckpointFile=Settings.LocalImageCheckpointFile,
                LocalImageResolutionPreset=Settings.LocalImageResolutionPreset,
                LocalImageResolutionMode=Settings.LocalImageResolutionMode,
                YouTubeFlowLocalImageStyle=YouTubeFlowVisualPromptService.ResolveLocalStyle(Settings.YouTubeFlowShortsLocalImageStyle)
            };
            if(mediaSourceOrder.Contains(YouTubeFlowSourceRouter.LocalImage))
                Log("YouTube Flow Shorts local image model: "+localSettings.LocalImageCheckpointFile+
                    " / "+localSettings.LocalImageResolutionPreset+". Configure/install models in Local Images.");
            if (mediaSourceOrder.Length == 0)
                throw new InvalidOperationException(
                    "Enable at least one Youtube Flow Shorts media source using the checkboxes.");
            if (mediaSourceOrder.Contains(YouTubeFlowSourceRouter.Pixabay) &&
                string.IsNullOrWhiteSpace(Settings.PixabayApiKey))
                Log("Pixabay has no API key; it will be skipped if needed.");
            Log("YouTube Flow Shorts source priority: " + string.Join(" > ", mediaSourceOrder));
            // Keep import location stable even if the output later switches to
            // a recovered project folder.
            var mediaImportWorkspace = YouTubeFlowShortsPublishingFolder();

            // Separate workspace: never change the current Create/Shorts project.
            var safeName = new string((string.IsNullOrWhiteSpace(YouTubeFlowShortsTitle)
                    ? "YouTube Flow Shorts" : YouTubeFlowShortsTitle.Trim())
                .Where(ch => !Path.GetInvalidFileNameChars().Contains(ch)).Take(52).ToArray()).Trim();
            if (safeName.Length == 0) safeName = "YouTube Flow Shorts";
            var root = _youTubeFlowShortsQueueFolder ?? Path.Combine(Settings.ProjectsRoot, "YouTube Flow Shorts");
            Directory.CreateDirectory(root);
            var expectedTarget = Math.Clamp((int)Math.Ceiling(targetSeconds / 60d * PixabayVideoService.ClipsPerMinute),
                1, PixabayVideoService.MaxClipsPerVideo);
            // A retry after Pixabay HTTP 429 must resume the existing voiceover
            // instead of generating (and billing for) the narration again.
            // Never put the API key in project IDs or checkpoint filenames.
            var identity = string.Join("\n", YouTubeFlowShortsTitle, YouTubeFlowShortsScript,
                YouTubeFlowShortsRatio, targetSeconds, Settings.TextToSpeechEngine,
                Settings.OmniVoiceProfileId, Settings.ClipchampVoice);
            var resumeKey = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity)))[..24];
            var resumeFile = Path.Combine(root, ".resume-" + resumeKey + ".txt");
            var folder = _youTubeFlowShortsQueueFolder ?? "";
            try
            {
                if (_youTubeFlowShortsQueueFolder is null && File.Exists(resumeFile))
                {
                    var candidate = Path.GetFullPath(await File.ReadAllTextAsync(resumeFile, _cts.Token));
                    var permittedRoot = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar) +
                        Path.DirectorySeparatorChar;
                    if (candidate.StartsWith(permittedRoot, StringComparison.OrdinalIgnoreCase) &&
                        File.Exists(Path.Combine(candidate, "script.txt")) &&
                        File.Exists(Path.Combine(candidate, "audio", "voiceover.wav")) &&
                        await File.ReadAllTextAsync(Path.Combine(candidate, "script.txt"), _cts.Token) ==
                            YouTubeFlowShortsScript)
                    {
                        folder = candidate;
                        Log("YouTube Flow Shorts: resuming previous unfinished project without repeating completed stages.");
                    }
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Log("YouTube Flow Shorts: previous resume marker was not usable; starting a new folder.");
            }
            // Recover a project written by the older portable build, before the
            // dedicated resume marker existed. Match the *exact* narration, limit
            // discovery to recent unfinished folders and do not touch completed MP4s.
            if (string.IsNullOrWhiteSpace(folder))
            {
                foreach (var previous in Directory.EnumerateDirectories(root)
                    .OrderByDescending(Directory.GetLastWriteTimeUtc).Take(30))
                {
                    var savedScript = Path.Combine(previous, "script.txt");
                    var savedAudio = Path.Combine(previous, "audio", "voiceover.wav");
                    if (DateTime.UtcNow - Directory.GetLastWriteTimeUtc(previous) > TimeSpan.FromDays(7))
                        continue;
                    if (!File.Exists(savedScript) || !File.Exists(savedAudio))
                        continue;
                    try
                    {
                        if (await File.ReadAllTextAsync(savedScript, _cts.Token) == YouTubeFlowShortsScript)
                        {
                            folder = previous;
                            Log("YouTube Flow Shorts: reusing narration from matching previous project (old video will be preserved).");
                            break;
                        }
                    }
                    catch (IOException) { /* Unreadable prior project is left unchanged. */ }
                }
            }
            if (string.IsNullOrWhiteSpace(folder))
                folder = Path.Combine(root, DateTime.Now.ToString("yyyyMMdd-HHmmssfff") +
                    "-" + safeName);
            Directory.CreateDirectory(folder);
            Directory.CreateDirectory(Path.Combine(folder, "audio"));
            // Every choice/order has a stable distinct output. Reordering
            // providers never overwrites the old stock-only or hybrid MP4.
            var mediaFingerprint=YouTubeFlowRenderService.ExportFingerprint(
                YouTubeFlowShortsRatio,mediaSourceOrder.Contains(YouTubeFlowSourceRouter.LocalImage)
                    ?mediaSourceOrder.Append(YouTubeFlowVisualPromptService.LocalSourceSignature(localSettings))
                    :mediaSourceOrder,exportOptions);
            mediaFingerprint += "-" + targetSeconds + "s";
            var output = Path.Combine(folder,
                $"youtube-flow-sources-{mediaFingerprint}.mp4");
            YouTubeFlowShortsOutput = output; // Open Output Folder works after a failed job.
            await File.WriteAllTextAsync(
                Path.Combine(folder, "script.txt"), YouTubeFlowShortsScript, _cts.Token);
            await File.WriteAllTextAsync(resumeFile, folder, _cts.Token);

            // Split longer scripts at sentence boundaries so Clipchamp/OmniVoice
            // receive manageable narration chunks rather than a single giant TTS request.
            var chapters = SplitYouTubeFlowNarration(YouTubeFlowShortsScript)
                .Select((narration, index) => new ProjectChapter
                {
                    Number = index + 1, Title = YouTubeFlowShortsTitle,
                    Narration = narration
                }).ToList();
            var project = new VideoProject
            {
                Title = YouTubeFlowShortsTitle, Topic = YouTubeFlowShortsTitle,
                ProjectDirectory = folder, AspectRatio = YouTubeFlowShortsRatio,
                Chapters = chapters,
                Options = new ProjectOptions { GenerateCaptions = false, BurnInBoldCaptions = false }
            };
            Status = YouTubeFlowShortsStatus = "Preparing narration voiceover...";
            Progress = 10;
            var renderer = new YouTubeFlowRenderService(_runner, _ffmpeg);
            var voiceover = Path.Combine(folder, "audio", "voiceover.wav");
            var sectionManifest=Path.Combine(folder,"audio","caption-sections-v1.json");
            var captionSections=new List<ProjectChapter>();
            var reuseVoiceover = false;
            if (File.Exists(voiceover))
            {
                try
                {
                    await _ffmpeg.ValidateNarrationAudioAsync(
                        voiceover, Settings, "YouTube Flow Shorts saved voiceover",
                        YouTubeFlowShortsScript, Log, _cts.Token);
                    reuseVoiceover = true;
                    // Only restore section metadata written for this exact
                    // combined WAV, never guess which old TTS parts were used.
                    try
                    {
                        if(File.Exists(sectionManifest))
                        {
                            var saved=JsonSerializer.Deserialize<FlowCaptionSections>(
                                await File.ReadAllTextAsync(sectionManifest,_cts.Token));
                            var info=new FileInfo(voiceover);
                            if(saved is not null && saved.VoiceBytes==info.Length &&
                               saved.VoiceTicks==info.LastWriteTimeUtc.Ticks &&
                               saved.Parts.All(p=>Path.GetFileName(p.FileName)==p.FileName))
                                captionSections=saved.Parts.Select((p,i)=>new ProjectChapter
                                {
                                    Number=i+1,Narration=p.Script,
                                    AudioPath=Path.Combine(folder,"audio",p.FileName)
                                }).ToList();
                        }
                    }
                    catch(Exception ex) when(ex is not OperationCanceledException)
                    { Log("Caption section metadata unavailable: "+ex.Message); }
                    Log("YouTube Flow Shorts: reusing the already-complete voiceover from this project.");
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    Log("YouTube Flow Shorts: saved voiceover is not valid (" + ex.Message +
                        "); regenerating audio.");
                }
            }
            if (!reuseVoiceover)
            {
            var localVoice = Settings.TextToSpeechEngine == "OmniVoice (Local)";
            if (localVoice)
            {
                if (!Settings.OmniVoiceNonCommercialAcknowledged)
                    throw new InvalidOperationException(
                        "OmniVoice is non-commercial/evaluation-only. Acknowledge the license in Voice Studio.");
            }
            else if (_youTubeFlowShortsQueueFolder is null || !_youTubeFlowShortsBatchVoiceConfirmed)
            {
                // One manual checkpoint for the whole batch, not per video or chunk.
                _ttsContinueGate = new TaskCompletionSource<bool>(
                    TaskCreationOptions.RunContinuationsAsynchronously);
                WaitingForTtsContinue = true;
                Status = YouTubeFlowShortsStatus = "Select your Clipchamp voice, then click Continue TTS here.";
                await _clip.PrepareManualVoiceSelectionAsync(Settings, Log, _cts.Token);
                await _ttsContinueGate.Task.WaitAsync(_cts.Token);
                WaitingForTtsContinue = false;
                _ttsContinueGate = null;
                _clip.ConfirmManualVoiceSelection();
                if (_youTubeFlowShortsQueueFolder is not null) _youTubeFlowShortsBatchVoiceConfirmed = true;
            }
            var narrationFiles = new List<string>();
            for (var index = 0; index < chapters.Count; index++)
            {
                _cts.Token.ThrowIfCancellationRequested();
                var chapter = chapters[index];
                Status = YouTubeFlowShortsStatus =
                    $"Narrating section {index + 1}/{chapters.Count}...";
                var generated = localVoice
                    ? await _omniVoice.GenerateChapterAsync(chapter, project, Settings, Log, _cts.Token)
                    : await _clip.GenerateChapterAsync(chapter, project, Settings, Log, _cts.Token);
                if (string.IsNullOrWhiteSpace(generated))
                    throw new InvalidDataException("Voice generation did not return audio.");
                // The very last TTS chunk can be under eight seconds; the
                // complete merged narration receives the stronger duration check.
                if (chapter.Narration.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length < 40)
                    await _ffmpeg.ValidateAudibleAudioAsync(
                        generated, Settings, $"YouTube Flow Shorts short part {index + 1}",
                        Log, _cts.Token);
                else
                    await _ffmpeg.ValidateNarrationAudioAsync(
                        generated, Settings, $"YouTube Flow Shorts part {index + 1}",
                        chapter.Narration, Log, _cts.Token);
                narrationFiles.Add(generated);
                chapter.AudioPath=generated;
            }
            _ = await renderer.CombineNarrationAsync(
                narrationFiles, voiceover,
                Settings, Log, _cts.Token);
            await _ffmpeg.ValidateNarrationAudioAsync(
                voiceover, Settings, "YouTube Flow Shorts complete voiceover",
                YouTubeFlowShortsScript, Log, _cts.Token);
            captionSections=chapters;
            var voiceInfo=new FileInfo(voiceover);
            if(chapters.All(c=>!string.IsNullOrWhiteSpace(c.AudioPath) &&
                string.Equals(Path.GetFullPath(Path.GetDirectoryName(c.AudioPath)!),Path.GetFullPath(Path.Combine(folder,"audio")),StringComparison.OrdinalIgnoreCase)))
            {
                var metadata=new FlowCaptionSections(voiceInfo.Length,voiceInfo.LastWriteTimeUtc.Ticks,
                    chapters.Select(c=>new FlowCaptionPart(c.Narration,Path.GetFileName(c.AudioPath)!)).ToArray());
                await File.WriteAllTextAsync(sectionManifest,JsonSerializer.Serialize(metadata),_cts.Token);
            }
            }
            // Scale footage to the real narration duration, not merely the
            // duration dropdown (a hand-edited script can be shorter/longer).
            var originalSeconds = await _ffmpeg.ProbeDurationAsync(voiceover, Settings, _cts.Token);
            var fittedVoice = Path.Combine(folder,"audio","shorts-voiceover-"+targetSeconds+"s.wav");
            await YouTubeFlowShortsProductionPolicy.FitNarrationAsync(_runner, Settings, voiceover, fittedVoice,
                originalSeconds, targetSeconds, _cts.Token);
            voiceover = fittedVoice;
            // Original section durations no longer match retimed narration.
            // The existing caption engine falls back to pause-aware timing.
            captionSections.Clear();
            var narrationSeconds = await _ffmpeg.ProbeDurationAsync(voiceover, Settings, _cts.Token);
            if (Math.Abs(narrationSeconds-targetSeconds)>0.12)
                throw new InvalidDataException("Shorts narration did not fit the requested duration.");
            var targetClips = PixabayVideoService.TargetClipCount(
                TimeSpan.FromSeconds(narrationSeconds));
            var desiredQueries = PixabayVideoService.SuggestedQueryCount(targetClips);
            Log($"YouTube Flow Shorts: narration {narrationSeconds:0}s; aiming for {targetClips} unique six-second stock clips from ~{desiredQueries} specific searches.");

            Progress = 35;
            Status = YouTubeFlowShortsStatus = $"Storyboarding {desiredQueries} script scenes and their visual tone...";
            var scenePlanFile = Path.Combine(folder, "pixabay-scenes-v4.json");
            List<PixabayFootageScene>? scenes = null;
            if (File.Exists(scenePlanFile))
            {
                try
                {
                    scenes = JsonSerializer.Deserialize<List<PixabayFootageScene>>(
                        await File.ReadAllTextAsync(scenePlanFile, _cts.Token));
                    if (scenes?.Count != desiredQueries ||
                        scenes.Any(x => string.IsNullOrWhiteSpace(x.SearchQuery)))
                        scenes = null;
                    else Log("YouTube Flow Shorts: reusing storyboard and scene moods from previous attempt.");
                }
                catch (JsonException) { scenes = null; }
            }
            if (scenes is null)
            {
                scenes = await GenerateYouTubeFlowShortsScenesAsync(desiredQueries);
                await File.WriteAllTextAsync(scenePlanFile,
                    JsonSerializer.Serialize(scenes, new JsonSerializerOptions { WriteIndented = true }),
                    _cts.Token);
            }
            var queries = scenes.Select(scene => scene.SearchQuery).ToList();
            Log($"YouTube Flow Shorts: {scenes.Count} narration-matched scenes ready. Incompatible visual moods or unrelated tags will be rejected.");
            var screencapWorkspace = mediaImportWorkspace;
            await YouTubeFlowScreencapReviewService.WriteReviewQueueAsync(
                screencapWorkspace, YouTubeFlowShortsTitle, scenes,
                mediaSourceOrder, _cts.Token);
            if (!Path.GetFullPath(folder).Equals(
                    Path.GetFullPath(screencapWorkspace), StringComparison.OrdinalIgnoreCase))
                await YouTubeFlowScreencapReviewService.WriteReviewQueueAsync(
                    folder, YouTubeFlowShortsTitle, scenes, mediaSourceOrder, _cts.Token);

            Progress = 45;
            Status = YouTubeFlowShortsStatus = $"Selecting {targetClips} script-relevant Pixabay clips...";
            var pixabay = new PixabayVideoService();
            var commons = new WikimediaCommonsImageService();
            var commonsVideos = new WikimediaCommonsVideoService();
            var documentaryProject = new VideoProject
            {
                Title = YouTubeFlowShortsTitle,
                Topic = YouTubeFlowShortsTitle,
                AspectRatio = YouTubeFlowShortsRatio,
                ProjectDirectory = folder,
                Style = "Documentary explainer"
            };
            // Mix a small, bounded number of ChatGPT-made scene illustrations
            // with stock footage and Wikimedia Commons photos. Never generate
            // a new image for a scene if its previously saved file is usable.
            var maxAiImages = scenes.Count;
            var aiImagesAttempted = 0;
            var mandatoryAiRescues = 0;
            var imageProviderRefusedThisProject = false;
            var refusedScenes=new HashSet<int>();
            var localSetupFailed=false;
            localSettings.FfmpegPath=Settings.FfmpegPath;
            localSettings.FfprobePath=Settings.FfprobePath;
            async Task<PixabayFlowClip?> TryLocalImageAsync(PixabayFootageScene scene,CancellationToken cancellation)
            {
                if(refusedScenes.Contains(scene.SceneNumber))return null;
                var fingerprint=YouTubeFlowVisualPromptService.LocalSceneFingerprint(
                    YouTubeFlowShortsTitle,YouTubeFlowShortsRatio,scene,localSettings);
                var destination=Path.Combine(folder,"stock-images","local",
                    $"scene-{scene.SceneNumber:00}-{fingerprint}.png");
                var expected=LocalImageResolutionService.ResolveOutput(
                    YouTubeFlowShortsRatio=="9:16",localSettings.LocalImageResolutionPreset);
                var usable=false;
                if(File.Exists(destination))
                {
                    try
                    {
                        await LocalImageService.VerifyPngDimensionsAsync(destination,expected,cancellation);
                        usable=new FileInfo(destination).Length>1024;
                    }
                    catch(OperationCanceledException){throw;}
                    catch(Exception){usable=false;}
                }
                if(!usable)
                {
                    if(localSetupFailed)return null;
                    var model=localSettings.LocalImageCheckpointFile;
                    // Check installed assets before starting a local generation job.
                    var installed=model switch
                    {
                        LocalImageService.FluxGgufFileName=>_localImages.HasFluxSchnell,
                        LocalImageService.QwenTurboChoice=>_localImages.HasQwenTurbo,
                        LocalImageService.IllustratedFileName=>_localImages.HasIllustratedCheckpoint,
                        LocalImageService.SdxlFileName=>_localImages.HasCheckpoint,
                        _=>false
                    };
                    if(!installed)
                    {
                        localSetupFailed=true;
                        Log("Local image source unavailable: selected model is not installed. Use the Local Images tab to install it. Trying other enabled sources.");
                        return null;
                    }
                    Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                    using var timeout=CancellationTokenSource.CreateLinkedTokenSource(cancellation);
                    timeout.CancelAfter(TimeSpan.FromMinutes(15));
                    var temporary=Path.Combine(Path.GetDirectoryName(destination)!,
                        ".local-"+Guid.NewGuid().ToString("N")+".png");
                    try
                    {
                        Status=YouTubeFlowShortsStatus=$"Local AI: generating illustration for scene {scene.SceneNumber}/{scenes.Count}...";
                        var direction=YouTubeFlowVisualPromptService.BuildLocalSceneDirection(YouTubeFlowShortsTitle,scene,localSettings.YouTubeFlowLocalImageStyle);
                        var query=YouTubeFlowVisualPromptService.SafeDocumentaryContext(scene.SearchQuery);
                        await _localImages.GenerateToPathAsync(
                            "Original documentary visual","Documentary scene reconstruction",
                            localSettings.YouTubeFlowLocalImageStyle,YouTubeFlowShortsRatio,"Scene "+scene.SceneNumber,
                            direction,direction,query,temporary,localSettings,Log,timeout.Token,
                            Math.Abs(YouTubeFlowVisualPromptService.LocalSceneMediaId(fingerprint)));
                        await LocalImageService.VerifyPngDimensionsAsync(temporary,expected,cancellation);
                        File.Move(temporary,destination,true);
                    }
                    catch(OperationCanceledException) when(!cancellation.IsCancellationRequested)
                    {
                        Log("Local AI image generation timed out for scene "+scene.SceneNumber+". Trying the next source.");
                        return null;
                    }
                    catch(OperationCanceledException){throw;}
                    catch(LocalImageSetupException ex)
                    {
                        localSetupFailed=true;
                        Log("Local image setup unavailable: "+ex.Message+". Trying other enabled sources.");
                        return null;
                    }
                    catch(Exception ex)
                    {
                        Log("Local AI scene "+scene.SceneNumber+" unavailable: "+ex.Message);
                        return null;
                    }
                    finally{if(File.Exists(temporary))File.Delete(temporary);}
                }
                else Log("Local AI: reusing saved scene "+scene.SceneNumber+" illustration.");
                return new PixabayFlowClip(
                    YouTubeFlowVisualPromptService.LocalSceneMediaId(fingerprint),destination,
                    "Local AI-generated illustration (not archival footage)",
                    scene.SearchQuery,scene.NarrationExcerpt,true,
                    "ZeroVideo local AI / "+localSettings.LocalImageCheckpointFile,
                    "AI-generated illustration","", "Local AI");
            }
            async Task<PixabayFlowClip?> TryAiImageAsync(
                PixabayFootageScene scene, CancellationToken cancellation,
                bool mandatory = false)
            {
                // The optional illustration budget is separate from mandatory
                // rescue. Missing scenes must not fail just because earlier
                // scenes used the decorative AI slots.
                // After an explicit content refusal, do not send repeated
                // near-identical prompts or attempt to evade the guardrail.
                // Wikimedia and local truthful text cards remain available.
                if (imageProviderRefusedThisProject) return null;
                if (mandatory)
                {
                    if (mandatoryAiRescues >= 10) return null;
                    mandatoryAiRescues++;
                }
                else
                {
                    if (aiImagesAttempted >= maxAiImages) return null;
                    aiImagesAttempted++;
                }
                // Bind the saved illustration to its exact script content.
                // Replanned narration cannot accidentally reuse the wrong art.
                var fingerprint = Convert.ToHexString(SHA256.HashData(
                    Encoding.UTF8.GetBytes("contextual-nonfranchise-v5\n" +
                        YouTubeFlowShortsTitle + "\n" + scene.NarrationExcerpt + "\n" +
                        scene.SearchQuery + "\n" + scene.Mood)))[..12];
                var destination = Path.Combine(folder, "stock-images", "chatgpt",
                    $"scene-{scene.SceneNumber:00}-{fingerprint}.png");
                try
                {
                    var saved = await _chat.GenerateYouTubeFlowIllustrationAsync(
                        documentaryProject, scene, Settings, destination, Log, cancellation);
                    // Distinct from Commons page IDs (negative): use the long
                    // minimum value plus scene number for AI media identifiers.
                    return new PixabayFlowClip(long.MinValue + scene.SceneNumber,
                        saved, "Generated with ChatGPT (not archival footage)",
                        scene.SearchQuery, scene.NarrationExcerpt, true,
                        "ChatGPT-generated by ZeroVideo", "AI-generated illustration", "", "ChatGPT");
                }
                catch (OperationCanceledException) { throw; }
                catch (ChatGptImageRefusedException ex)
                {
                    imageProviderRefusedThisProject = true;
                    refusedScenes.Add(scene.SceneNumber);
                    Log($"ChatGPT refused scene {scene.SceneNumber}: {ex.Message} " +
                        "AI generation is disabled for the rest of this render; " +
                        "continuing with licensed Commons photos or a local narration card.");
                    return null;
                }
                catch (Exception ex)
                {
                    Log($"ChatGPT scene {scene.SceneNumber} unavailable: " +
                        ex.Message + ". Continuing automatically with Wikimedia or a narration card.");
                    return null;
                }
            }

            async Task<IReadOnlyList<PixabayFlowClip>> AcquireFromPrioritySource(
                string source, PixabayFootageScene scene, int maximum,
                CancellationToken cancellation)
            {
                if (source == YouTubeFlowSourceRouter.YouTube)
                    return await new YouTubeFlowClipService(_runner).AcquireAsync(scene, maximum, folder, Settings.FfmpegPath, YouTubeFlowShortsTitle, Log, cancellation);
                if (source == YouTubeFlowSourceRouter.CommonsVideo)
                    return await commonsVideos.FindVideosAsync(
                        scene, maximum,
                        async (file, token) => await StockVideoQualityService
                            .ContainsChromaScreenAsync(file, Settings.FfmpegPath, token),
                        Log, cancellation);
                if (source == YouTubeFlowSourceRouter.CommonsPhoto)
                    return await commons.FindImagesAsync(scene, maximum, Log, cancellation);
                if(source==YouTubeFlowSourceRouter.LocalImage)
                {
                    var local=await TryLocalImageAsync(scene,cancellation);
                    return local is null?[]:[local];
                }
                if (source == YouTubeFlowSourceRouter.ChatGpt)
                {
                    var image = await TryAiImageAsync(scene, cancellation);
                    return image is null ? [] : [image];
                }
                if (YouTubeFlowSourceRouter.IsReviewOnly(source))
                {
                    var fromProject = YouTubeFlowScreencapReviewService
                        .FindApprovedImages(folder, scene, source);
                    return fromProject.Count > 0 ? fromProject :
                        YouTubeFlowScreencapReviewService.FindApprovedImages(
                            screencapWorkspace, scene, source);
                }
                return [];
            }

            async Task<PixabayFlowClip> CreateSceneRescueAsync(
                PixabayFootageScene scene, CancellationToken cancellation)
            {
                if (mediaSourceOrder.Contains(YouTubeFlowSourceRouter.ChatGpt))
                {
                    var ai = await TryAiImageAsync(scene, cancellation, mandatory: true);
                    if (ai is not null) return ai;
                }
                cancellation.ThrowIfCancellationRequested();
                var file = SceneFactCardService.Create(scene,
                    Path.Combine(folder, "stock-images", "scene-cards"));
                return new PixabayFlowClip(
                    long.MinValue / 2 + scene.SceneNumber, file,
                    "Generated from the actual narration by ZeroVideo",
                    scene.SearchQuery, scene.NarrationExcerpt, true,
                    "ZeroVideo editorial card", "Original narration text card",
                    "", "ZeroVideo");
            }

            var clips = await YouTubeFlowSourceRouter.AssembleAsync(
                scenes, targetClips, mediaSourceOrder,
                async (budgets, cancellation) => await pixabay.AcquireAsync(
                    queries, Settings.PixabayApiKey, YouTubeFlowShortsRatio,
                    Log, cancellation, budgets.Sum(),
                    (ready, total) =>
                    {
                        Progress = 45 + (int)Math.Round(15d * ready / Math.Max(1,total));
                        Status = YouTubeFlowShortsStatus =
                            $"Pixabay: {ready}/{total} video slots filled with narration-grounded clips...";
                    },
                    scenes,
                    async (file, token) => await StockVideoQualityService
                        .ContainsChromaScreenAsync(file, Settings.FfmpegPath, token),
                    null, null, budgets, true, YouTubeFlowShortsTitle),
                AcquireFromPrioritySource, CreateSceneRescueAsync, Log, _cts.Token);
            var shotShortfall = Math.Max(0, targetClips - clips.Count);
            var reviewedScreencaps = clips.Where(c =>
                YouTubeFlowSourceRouter.IsReviewOnly(c.MediaSource)).ToArray();
            if (reviewedScreencaps.Length > 0)
            {
                var credits = new StringBuilder(
                    "USER-APPROVED CARTOON SCREENSHOT SOURCES\n" +
                    "These screenshots are not automatically licensed by ZeroVideo. " +
                    "The user supplied a per-file use justification; verify permissions " +
                    "and rights before publishing.\n\n");
                foreach (var screen in reviewedScreencaps)
                    credits.AppendLine("Gallery: " + screen.MediaSource)
                        .AppendLine("File: " + screen.FilePath)
                        .AppendLine("Source URL: " + screen.SourcePage)
                        .AppendLine("Credit: " + screen.Attribution)
                        .AppendLine("User's use basis: " + screen.License)
                        .AppendLine();
                await File.WriteAllTextAsync(
                    Path.Combine(folder, "Approved-screencap-credits.txt"),
                    credits.ToString(), _cts.Token);
            }
            var photos = clips.Where(c => c.IsStillImage).ToArray();
            var commonsVideoClips = clips.Where(c =>
                !c.IsStillImage && c.MediaSource == "Wikimedia Commons").ToArray();
            var pixabayVideoClips = clips.Where(c =>
                !c.IsStillImage && c.MediaSource == "Pixabay").ToArray();
            var commonsPhotos = photos.Where(c => c.License != "AI-generated illustration" &&
                c.License != "Original narration text card").ToArray();
            var editorialCards = photos.Where(c => c.License == "Original narration text card").ToArray();
            var aiIllustrations = photos.Where(c => c.License == "AI-generated illustration").ToArray();
            if (commonsPhotos.Length > 0)
            {
                var credits = new StringBuilder(
                    "WIKIMEDIA COMMONS IMAGE CREDITS — Add these credits to the YouTube description.\n" +
                    "Images have cinematic crop, zoom/pan and fade effects. Check each file page " +
                    "for any extra depicted-person, trademark or jurisdiction restrictions.\n\n");
                foreach (var photo in commonsPhotos)
                    credits.AppendLine(photo.SourcePage)
                        .AppendLine("Author: " + photo.Attribution)
                        .AppendLine("License: " + photo.License +
                            (string.IsNullOrWhiteSpace(photo.LicenseUrl) ? "" :
                                " — " + photo.LicenseUrl))
                        .AppendLine("Edits: cropped, animated, graded and faded")
                        .AppendLine();
                await File.WriteAllTextAsync(
                    Path.Combine(folder, "Wikimedia-image-credits.txt"),
                    credits.ToString(), _cts.Token);
            }
            // Unified per-file attribution covering BOTH Commons still images
            // and Commons video derivatives. CC BY licenses require author,
            // link, license reference and a note about changes.
            if (commonsVideoClips.Length > 0 || commonsPhotos.Length > 0)
            {
                var credits = new StringBuilder(
                    "WIKIMEDIA COMMONS DOCUMENTARY MEDIA CREDITS\n" +
                    "Include these credits in the YouTube description or another " +
                    "prominently linked credits page. Each source file is individually " +
                    "licensed; verify depicted-person and other non-copyright restrictions.\n\n");
                foreach (var item in commonsVideoClips.Concat(commonsPhotos))
                {
                    credits.AppendLine(item.IsStillImage ? "PHOTO" : "VIDEO")
                        .AppendLine("Source: " + item.SourcePage)
                        .AppendLine("Creator: " + item.Attribution)
                        .AppendLine("License: " + item.License)
                        .AppendLine("License URL: " + item.LicenseUrl)
                        .AppendLine(item.IsStillImage
                            ? "Changes: crop, pan/zoom, color grading and fades"
                            : "Changes: trim, crop, color grading and original audio muted")
                        .AppendLine();
                }
                await File.WriteAllTextAsync(Path.Combine(folder,
                    "Wikimedia-media-credits.txt"), credits.ToString(), _cts.Token);
            }
            if (aiIllustrations.Length > 0)
            {
                var provenance = new StringBuilder(
                    "AI-GENERATED DOCUMENTARY ILLUSTRATIONS\n" +
                    "These visuals were created with ChatGPT or local AI from the user-provided script. " +
                    "They are imaginative illustrations, NOT authentic historical or archival " +
                    "photographs and NOT recordings of real incidents.\n\n");
                foreach (var image in aiIllustrations)
                    provenance.AppendLine("Provider: "+image.Attribution)
                        .AppendLine("Scene: " + image.SearchQuery)
                        .AppendLine("File: " + image.FilePath)
                        .AppendLine("Narration: " + image.Tags)
                        .AppendLine();
                await File.WriteAllTextAsync(Path.Combine(folder, "AI-generated-images.txt"),
                    provenance.ToString(), _cts.Token);
            }
            Log($"YouTube Flow Shorts media: {clips.Count(c => c.MediaSource == "YouTube")} YouTube videos, {pixabayVideoClips.Length} Pixabay videos, " +
                $"{commonsVideoClips.Length} Wikimedia Commons videos, " +
                $"{commonsPhotos.Length} Commons photographs, " +
                $"{aiIllustrations.Count(c=>c.MediaSource=="ChatGPT")} ChatGPT illustrations, " +
                $"{aiIllustrations.Count(c=>c.MediaSource=="Local AI")} local AI illustrations, " +
                $"{editorialCards.Length} narration cards.");
            var captionProject=YouTubeFlowRenderService.CreateCaptionProject(
                YouTubeFlowShortsTitle,YouTubeFlowShortsRatio,YouTubeFlowShortsScript,voiceover,scenes,exportOptions);
            var narrationTiming=await _ffmpeg.PlanNarratedChapterAsync(
                captionProject.Chapters[0],narrationSeconds,Settings,Log,_cts.Token);
            if(exportOptions.GenerateCaptions||exportOptions.BurnInBoldCaptions)
                narrationTiming=await _ffmpeg.AnchorFlowCaptionsAsync(captionProject.Chapters[0],
                    narrationTiming,captionSections,Settings,Log,_cts.Token);
            var sceneDurations=narrationTiming.Scenes.Select(beat=>beat.Duration).ToArray();
            var manifest = new
            {
                title = YouTubeFlowShortsTitle,
                aspect_ratio = YouTubeFlowShortsRatio,
                target_seconds = targetSeconds,
                provider = "Priority-ordered optional sources",
                media_source_priority = mediaSourceOrder,
                reviewed_screencap_count = reviewedScreencaps.Length,
                captions = exportOptions.BurnInBoldCaptions,
                srt_sidecar = exportOptions.GenerateCaptions,
                background_music = exportOptions.AddBackgroundMusic,
                music_file = exportOptions.AddBackgroundMusic?Path.GetFileName(exportOptions.BackgroundMusicPath):null,
                music_gain = exportOptions.AddBackgroundMusic?(double?)exportOptions.BackgroundMusicVolume:null,
                opening_sfx = exportOptions.AddSoundEffects,
                footage_complete = true,
                target_clip_count = targetClips,
                matched_clip_count = clips.Count,
                video_clip_count = clips.Count(c => !c.IsStillImage),
                youtube_video_count = clips.Count(c => c.MediaSource == "YouTube"),
                pixabay_video_count = pixabayVideoClips.Length,
                wikimedia_video_count = commonsVideoClips.Length,
                wikimedia_photo_count = commonsPhotos.Length,
                licensed_still_image_count = commonsPhotos.Length,
                ai_generated_image_count = aiIllustrations.Length,
                local_ai_image_count = aiIllustrations.Count(c=>c.MediaSource=="Local AI"),
                local_ai_model = mediaSourceOrder.Contains(YouTubeFlowSourceRouter.LocalImage)
                    ?localSettings.LocalImageCheckpointFile:null,
                local_ai_style = mediaSourceOrder.Contains(YouTubeFlowSourceRouter.LocalImage)
                    ?localSettings.YouTubeFlowLocalImageStyle:null,
                narration_card_count = editorialCards.Length,
                shortfall_compensated_by_scene_duration = shotShortfall,
                narration_seconds = narrationSeconds,
                searches = queries,
                scenes = scenes.Select(scene => new
                {
                    scene.SceneNumber, scene.NarrationExcerpt, scene.SearchQuery, scene.Mood,
                    start_seconds = Math.Round(sceneDurations.Take(scene.SceneNumber - 1).Sum(), 2),
                    end_seconds = Math.Round(sceneDurations.Take(scene.SceneNumber).Sum(), 2),
                    matching_clips = clips.Count(c => c.SearchQuery == scene.SearchQuery)
                }).ToArray(),
                clips = clips.Select(c => new
                {
                    c.Id, c.SourcePage, c.SearchQuery, c.Tags,
                    is_still_image = c.IsStillImage,
                    provider = c.MediaSource,
                    attribution = c.Attribution,
                    license = c.License,
                    license_url = c.LicenseUrl,
                    local_file = c.FilePath
                }).ToArray()
            };
            Progress = 65;
            Status = YouTubeFlowShortsStatus = "FFmpeg is stitching the footage and applying selected output options...";
            await renderer.RenderAsync(clips,voiceover,output,
                YouTubeFlowShortsRatio,Settings,Log,_cts.Token,scenes,captionProject,narrationTiming);
            var validation = await YouTubeFlowShortsProductionPolicy.ValidateExportAsync(output, Settings.FfprobePath, targetSeconds, _cts.Token);
            if (validation is not null) throw new InvalidDataException(validation);
            var sourceManifestJson = JsonSerializer.Serialize(manifest,
                new JsonSerializerOptions { WriteIndented = true });
            await File.WriteAllTextAsync(Path.Combine(folder, "stock-sources.json"),
                sourceManifestJson, _cts.Token);
            await File.WriteAllTextAsync(Path.Combine(folder,
                $"stock-sources-{mediaFingerprint}.json"),
                sourceManifestJson, _cts.Token);

            Progress = 100;
            YouTubeFlowShortsOutput = output;
            Status = YouTubeFlowShortsStatus = shotShortfall > 0
                ? $"Complete: {clips.Count}/{targetClips} prioritized scene-matched assets; " +
                    $"{shotShortfall} shot slots covered by extending relevant footage: " + output
                : $"Complete: {pixabayVideoClips.Length} Pixabay videos, " +
                    $"{commonsVideoClips.Length} Commons videos, " +
                    $"{commonsPhotos.Length} Commons photos, " +
                    $"{aiIllustrations.Length} AI illustrations: " + output;
            Log("YouTube Flow Shorts finished with scene-aligned stock video and cinematic photo transitions. Output: " + output);
            try { File.Delete(resumeFile); } catch { /* Finished output remains safe. */ }
            await _settingsService.SaveAsync(Settings);
        }
        catch (OperationCanceledException) { YouTubeFlowShortsStatus = "Stopped. Completed files remain saved."; throw; }
        catch (Exception ex) { YouTubeFlowShortsStatus = "Video failed: " + ex.Message; if (_youTubeFlowShortsQueueFolder is not null) throw; Fail(ex); }
        finally
        {
            WaitingForTtsContinue = false;
            _ttsContinueGate = null;
        }
    }

    private async Task<List<PixabayFootageScene>> GenerateYouTubeFlowShortsScenesAsync(int desiredQueries)
    {
        var narrationSegments = SplitNarrationIntoScenes(YouTubeFlowShortsScript, desiredQueries);
        // Scary/horror titles have a genre-wide dark art direction. Other
        // narratives can shift mood naturally with each scene.
        var scaryTitle = Regex.IsMatch(YouTubeFlowShortsTitle,
            @"\b(horror|haunted|haunting|scary|creepy|ghost|exorcism|demon|nightmare|curse|darkest|terrifying|paranormal|sinister|chilling)\b",
            RegexOptions.IgnoreCase);
        var storyboard = string.Join("\n", narrationSegments.Select((segment, i) =>
            $"SCENE {i + 1} (narration in this exact order): {segment}"));
        var prompt =
            "You are a documentary stock-footage storyboard editor. Produce EXACTLY " +
            desiredQueries + " chronological Pixabay VIDEO searches, ONE for each numbered script scene. " +
            "Each search MUST depict a visible person/object/action/place actually appropriate to its " +
            "corresponding narration segment. INCLUDE the actual objects, subjects, actions or locations " +
            "named in that segment; avoid vague symbolic imagery if the script names something concrete. " +
            "STRICT TOPIC GROUNDING: every search MUST contain at least one important concrete noun " +
            "or named place/object explicitly spoken in the corresponding numbered narration. " +
            "Do not invent substitute nouns, random nature shots, food, pets, stock cityscape, " +
            "or a generally similar mood when the video actually narrates a specific cartoon, " +
            "episode, broadcaster, controversy, object or location. Prefer the exact subject " +
            "over visual variety. If the narration discusses a television controversy, " +
            "show a television/broadcasting subject actually mentioned there, not a random " +
            "person talking, woodland animal or suburban house. " +
            "Avoid irrelevant cats, food, squirrels, people on phones, generic party scenes or random " +
            "landscapes unless the exact narration segment calls for them. Do not request green-screen, " +
            "blue-screen, chroma-key, isolated character, VFX template or blank TV-screen footage. " +
            "Keep the video's genre and EMOTIONAL MOOD consistent. " +
            "For scary, haunted, creepy or suspenseful material use genuinely dark/eerie/ominous " +
            "visuals (night, shadows, fog, abandoned places, etc.). Never choose bright, happy, " +
            "sunny vacation or party footage for a scary narration. For positive stories, use " +
            "positive imagery. Match changes in mood only when the narration changes. " +
            "Every search must be 2–5 ordinary searchable English words, concrete and specific, " +
            "with visual mood where helpful (e.g. 'dark abandoned hallway', not 'interesting history'). " +
            "Make all queries DIFFERENT while keeping each relevant to its numbered segment. " +
            "Use one mood from: ominous, tense, somber, neutral, calm, upbeat. " +
            "Do NOT invent eyewitness videos, archival recordings, or authentic footage of " +
            "historical crimes. Symbolic B-roll is symbolic, not evidence. " +
            "Return ONLY one valid fenced JSON object: " +
            "{\"response_type\":\"youtube_flow_scenes_v2\",\"scenes\":[" +
            "{\"query\":\"dark empty hallway\",\"mood\":\"ominous\"}]}." +
            " The scenes array MUST contain exactly " + desiredQueries + " entries in " +
            "the SAME ORDER as the numbered narration. No extra keys or explanation. " +
            "VIDEO TITLE: " + YouTubeFlowShortsTitle +
            (scaryTitle ? "\nGLOBAL VISUAL TONE: DARK / OMINOUS across all scenes." : "") +
            "\nNUMBERED NARRATION SCENES:\n" + storyboard;
        var raw = await _chat.GenerateTextAsync(
            new VideoProject { Title = YouTubeFlowShortsTitle, Topic = YouTubeFlowShortsTitle },
            Settings, prompt, Log, _cts.Token);
        using var doc = JsonDocument.Parse(raw);
        if (GetString(doc.RootElement, "response_type") != "youtube_flow_scenes_v2" ||
            !doc.RootElement.TryGetProperty("scenes", out var array) ||
            array.ValueKind != JsonValueKind.Array ||
            array.GetArrayLength() != desiredQueries)
            throw new InvalidDataException(
                $"Storyboard must return exactly {desiredQueries} ordered scenes. Please retry.");

        var allowedMoods = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            { "ominous", "tense", "somber", "neutral", "calm", "upbeat" };
        var usedQueries = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var scenes = new List<PixabayFootageScene>(desiredQueries);
        for (int i = 0; i < desiredQueries; i++)
        {
            var entry = array[i];
            var query = Regex.Replace(GetString(entry, "query"), @"\s+", " ").Trim();
            var mood = GetString(entry, "mood").ToLowerInvariant();
            if (scaryTitle) mood = "ominous";
            if (query.Length < 5 || query.Length > 100 ||
                query.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length is < 2 or > 6 ||
                !usedQueries.Add(query) || !allowedMoods.Contains(mood))
                throw new InvalidDataException(
                    $"Storyboard scene {i + 1} has an invalid/repeated visual query or mood. Retry the storyboard.");
            scenes.Add(new PixabayFootageScene(i + 1, narrationSegments[i], query, mood));
        }
        return scenes;
    }

}
