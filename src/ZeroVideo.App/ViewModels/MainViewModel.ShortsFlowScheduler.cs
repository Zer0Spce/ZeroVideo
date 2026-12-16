using System.Collections.ObjectModel;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using ZeroVideo.App.Infrastructure;
using ZeroVideo.App.Models;
using ZeroVideo.App.Services;

namespace ZeroVideo.App.ViewModels;

public sealed class ShortsFlowSchedulerItem : ObservableObject
{
    public string VideoPath { get; init; } = "";
    public string Title { get; init; } = "";
    public int TargetSeconds { get; init; }
    public string StateFile => VideoPath + ".shorts-scheduler.json";
    public string DeletedMarker => VideoPath + ".shorts-scheduler-removed";
    public string ThumbnailPath { get; private set; } = "";
    public string SeoTitle { get; set; } = "";
    public string Description { get; set; } = "";
    public string Tags { get; set; } = "";
    public string Hashtags { get; set; } = "";
    public string PinnedComment { get; set; } = "";
    public DateTimeOffset? AssignedSlot { get; set; }
    public string ChannelId { get; set; } = "";
    private string _status = "Ready";
    public string Status
    {
        get => _status;
        set
        {
            if (!Set(ref _status, value)) return;
            Raise(nameof(CanSelect));
        }
    }
    // Status is informational, never a permanent retry or selection lock.
    public bool CanSelect => true;
    private bool _isChecked;
    public bool IsChecked { get => _isChecked; set => Set(ref _isChecked, value && CanSelect); }
    private ImageSource? _preview;
    [JsonIgnore]
    public ImageSource? ThumbnailPreview { get => _preview; private set => Set(ref _preview, value); }
    public bool HasSeo => !string.IsNullOrWhiteSpace(SeoTitle) && !string.IsNullOrWhiteSpace(Description) &&
        !string.IsNullOrWhiteSpace(Tags) && !string.IsNullOrWhiteSpace(Hashtags);
    public string SeoSummary => HasSeo ? SeoTitle : "SEO not written";
    public string SeoDetails => HasSeo ? Description + "\n\nTags: " + Tags + "\n\n" + Hashtags : "Write SEO to generate this video's metadata.";
    public string SlotDisplay => AssignedSlot.HasValue ? YouTubeFlowSchedulePolicy.Format(AssignedSlot.Value) : "Not assigned";
    public string UploadDescription => Description.Trim() + "\n\n" + string.Join(" ", Hashtags.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries));
    public void NotifyDetails()
    {
        Raise(nameof(SeoSummary));
        Raise(nameof(SeoDetails));
        Raise(nameof(SlotDisplay));
        Raise(nameof(HasSeo));
    }
    public void SetThumbnail(string path)
    {
        ThumbnailPath = path;
        Raise(nameof(ThumbnailPath));
        ThumbnailPreview = null;
        if (!File.Exists(path)) return;
        using var stream = File.OpenRead(path);
        var bitmap = new BitmapImage();
        bitmap.BeginInit();
        bitmap.CacheOption = BitmapCacheOption.OnLoad;
        bitmap.DecodePixelWidth = 320;
        bitmap.StreamSource = stream;
        bitmap.EndInit();
        bitmap.Freeze();
        ThumbnailPreview = bitmap;
    }
    // Preserve the image when it is already portrait; otherwise fit it
    // to a true 9:16 canvas with black padding rather than clipping headline text.
    public static void PreparePortraitThumbnail(string source,string destination)
    {
        using var input=File.OpenRead(source);
        var decoder=BitmapDecoder.Create(input,BitmapCreateOptions.PreservePixelFormat,BitmapCacheOption.OnLoad);
        var frame=decoder.Frames[0];
        var scale=Math.Min(1080d/frame.PixelWidth,1920d/frame.PixelHeight);
        var width=frame.PixelWidth*scale;
        var height=frame.PixelHeight*scale;
        var drawing=new DrawingVisual();
        using(var dc=drawing.RenderOpen())
        {
            dc.DrawRectangle(Brushes.Black,null,new Rect(0,0,1080,1920));
            dc.DrawImage(frame,new Rect((1080-width)/2,(1920-height)/2,width,height));
        }
        var bitmap=new RenderTargetBitmap(1080,1920,96,96,PixelFormats.Pbgra32);
        bitmap.Render(drawing);
        var encoder=new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var output=File.Create(destination);
        encoder.Save(output);
    }
    public sealed record SavedState(string ThumbnailPath, string SeoTitle, string Description, string Tags,
        string Hashtags, string PinnedComment, string Status, DateTimeOffset? AssignedSlot, string ChannelId);
    public void Save()
    {
        // Persist before crossing the upload boundary; a crash must not cause
        // automatic duplicate uploads. Never silently ignore a write failure.
        var temp = StateFile + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(new SavedState(ThumbnailPath, SeoTitle, Description,
            Tags, Hashtags, PinnedComment, Status, AssignedSlot, ChannelId)));
        File.Move(temp, StateFile, true);
    }
    public void Restore()
    {
        if (!File.Exists(StateFile)) return;
        var state = JsonSerializer.Deserialize<SavedState>(File.ReadAllText(StateFile))
            ?? throw new InvalidDataException("Invalid scheduler state.");
        SeoTitle = state.SeoTitle ?? "";
        Description = state.Description ?? "";
        Tags = state.Tags ?? "";
        Hashtags = state.Hashtags ?? "";
        PinnedComment = state.PinnedComment ?? "";
        Status = string.IsNullOrWhiteSpace(state.Status) ? "Ready" :
            state.Status.StartsWith("Uploading", StringComparison.OrdinalIgnoreCase) ? "Previous upload interrupted" : state.Status;
        AssignedSlot = state.AssignedSlot;
        ChannelId = state.ChannelId ?? "";
        SetThumbnail(state.ThumbnailPath ?? "");
        NotifyDetails();
    }
}

public sealed partial class MainViewModel
{
    public ObservableCollection<ShortsFlowSchedulerItem> ShortsFlowSchedulerItems { get; } = [];
    private string _shortsFlowSchedulerStatus = "Refresh the list to find completed YouTube Flow Shorts videos.";
    public string ShortsFlowSchedulerStatus { get => _shortsFlowSchedulerStatus; private set => Set(ref _shortsFlowSchedulerStatus, value); }
    private string _shortsFlowSchedulerChannel = "Channel schedule not read yet.";
    public string ShortsFlowSchedulerChannel { get => _shortsFlowSchedulerChannel; private set => Set(ref _shortsFlowSchedulerChannel, value); }
    private bool _shortsFlowSchedulerBusy;
    public bool ShortsFlowSchedulerEditable => !_shortsFlowSchedulerBusy;
    private string _shortsFlowSchedulerSelectedChannel = "Uncharted History";
    public string ShortsFlowSchedulerSelectedChannel
    {
        get => _shortsFlowSchedulerSelectedChannel;
        set
        {
            if (_shortsFlowSchedulerBusy || JobRunning || !SchedulerChannelOptions.Contains(value)) return;
            Set(ref _shortsFlowSchedulerSelectedChannel, value);
        }
    }

    public string ShortsFlowSchedulerReadToken { private get; set; } = "";
    private bool _shortsFlowSchedulerAudienceConfirmed;
    public bool ShortsFlowSchedulerAudienceConfirmed { get => _shortsFlowSchedulerAudienceConfirmed; set => Set(ref _shortsFlowSchedulerAudienceConfirmed, value); }
    public bool AllShortsFlowSchedulerChecked
    {
        get => ShortsFlowSchedulerItems.Any(i => i.CanSelect) && ShortsFlowSchedulerItems.Where(i => i.CanSelect).All(i => i.IsChecked);
        set
        {
            if (_shortsFlowSchedulerBusy || JobRunning) return;
            foreach (var item in ShortsFlowSchedulerItems) item.IsChecked = value;
            Raise(nameof(AllShortsFlowSchedulerChecked));
        }
    }
    public ICommand RefreshShortsFlowSchedulerCommand { get; private set; } = null!;
    public ICommand ReadShortsFlowChannelCommand { get; private set; } = null!;
    public ICommand CheckShortsFlowSchedulerCommand { get; private set; } = null!;
    public ICommand ClearShortsFlowSchedulerCommand { get; private set; } = null!;
    public ICommand DeleteCheckedShortsFlowSchedulerCommand { get; private set; } = null!;
    public ICommand WriteShortsFlowSeoCommand { get; private set; } = null!;
    public ICommand RetryShortsFlowSeoCommand { get; private set; } = null!;
    public ICommand ChooseShortsFlowThumbnailCommand { get; private set; } = null!;
    public ICommand AddShortsFlowThumbnailsCommand { get; private set; } = null!;
    public ICommand StartShortsFlowSchedulingCommand { get; private set; } = null!;

    private void InitializeShortsFlowSchedulerCommands()
    {
        RefreshShortsFlowSchedulerCommand = new RelayCommand(RefreshShortsFlowScheduler);
        CheckShortsFlowSchedulerCommand = new RelayCommand(() => AllShortsFlowSchedulerChecked = true);
        ClearShortsFlowSchedulerCommand = new RelayCommand(() => AllShortsFlowSchedulerChecked = false);
        DeleteCheckedShortsFlowSchedulerCommand = new RelayCommand(DeleteCheckedShortsFlowSchedulerItems);
        ReadShortsFlowChannelCommand = new AsyncCommand(() => RunShortsFlowSchedulerJobAsync("Read YouTube channel", async () =>
        {
            var result = await ReadShortsFlowChannelAsync();
            ShortsFlowSchedulerStatus = result.Latest.HasValue ? "Latest scheduled upload verified." : "No scheduled uploads found; first slot will be the next future 10 AM or 8 PM.";
        }));
        WriteShortsFlowSeoCommand = new AsyncCommand(() => RunShortsFlowSchedulerJobAsync("Write scheduler SEO", () => WriteShortsFlowSeoAsync(false)));
        RetryShortsFlowSeoCommand = new AsyncCommand(() => RunShortsFlowSchedulerJobAsync("Retry scheduler SEO", () => WriteShortsFlowSeoAsync(true)));
        ChooseShortsFlowThumbnailCommand = new AsyncItemCommand<ShortsFlowSchedulerItem>(item =>
        {
            if (_shortsFlowSchedulerBusy || JobRunning || !item.CanSelect) return Task.CompletedTask;
            try
            {
                var dialog = new Microsoft.Win32.OpenFileDialog { Title = "Select a custom YouTube thumbnail", Filter = "PNG or JPEG|*.png;*.jpg;*.jpeg", CheckFileExists = true };
                if (dialog.ShowDialog() != true) return Task.CompletedTask;
                var source = dialog.FileName;
                var size = new FileInfo(source).Length;
                if (size <= 0)
                    throw new InvalidDataException("Choose a non-empty PNG or JPG thumbnail.");
                var extension = Path.GetExtension(source).ToLowerInvariant();
                if (!new[] { ".png", ".jpg", ".jpeg" }.Contains(extension))
                    throw new InvalidDataException("Choose a PNG or JPEG file.");
                // Decode before replacing the previous selection.
                var test = new ShortsFlowSchedulerItem();
                test.SetThumbnail(source);
                if (test.ThumbnailPreview is null) throw new InvalidDataException("Cannot decode thumbnail.");
                var dest = item.VideoPath + ".shorts-scheduler-thumbnail-" + Guid.NewGuid().ToString("N")[..8] + ".png";
                ShortsFlowSchedulerItem.PreparePortraitThumbnail(source, dest);
                item.SetThumbnail(dest);
                if (item.ThumbnailPreview is null) throw new InvalidDataException("Cannot decode thumbnail.");
                item.Save();
                ShortsFlowSchedulerStatus = "Custom thumbnail saved for " + item.Title;
            }
            catch (Exception ex) { ShortsFlowSchedulerStatus = "Thumbnail not saved: " + ex.Message; Log(ShortsFlowSchedulerStatus); }
            return Task.CompletedTask;
        });
        AddShortsFlowThumbnailsCommand = new AsyncCommand(() => RunShortsFlowSchedulerJobAsync("Generate checked thumbnails", AddShortsFlowThumbnailsAsync));
        StartShortsFlowSchedulingCommand = new AsyncCommand(() => RunShortsFlowSchedulerJobAsync("YouTube Flow Shorts scheduling", StartShortsFlowSchedulingAsync));
    }

    private async Task RunShortsFlowSchedulerJobAsync(string name, Func<Task> operation)
    {
        if (JobRunning || _shortsFlowSchedulerBusy)
        {
            ShortsFlowSchedulerStatus = "Another ZeroVideo job is running. Stop or finish it first.";
            return;
        }
        await RunManagedJobAsync(name, async () =>
        {
            _shortsFlowSchedulerBusy = true;
            Raise(nameof(ShortsFlowSchedulerEditable));
            try { await operation(); }
            catch (OperationCanceledException)
            {
                ShortsFlowSchedulerStatus = "Canceled. Any interrupted upload is locked for Studio review.";
                throw;
            }
            catch (Exception ex) { ShortsFlowSchedulerStatus = name + " stopped: " + ex.Message; Log(ShortsFlowSchedulerStatus); throw; }
            finally
            {
                _shortsFlowSchedulerBusy = false;
                Raise(nameof(ShortsFlowSchedulerEditable));
                Raise(nameof(AllShortsFlowSchedulerChecked));
            }
        });
    }

    private void DeleteCheckedShortsFlowSchedulerItems()
    {
        if (JobRunning || _shortsFlowSchedulerBusy) return;
        var checkedItems = ShortsFlowSchedulerItems.Where(i => i.IsChecked).ToArray();
        if (checkedItems.Length == 0) { ShortsFlowSchedulerStatus = "Check the videos you want to remove."; return; }
        if (MessageBox.Show("Remove " + checkedItems.Length + " checked video(s) from the Scheduler list?\n\n" +
            "Original videos, thumbnails, SEO files and YouTube uploads/drafts will NOT be deleted.\n" +
            "Removed entries stay hidden on refresh.", "Delete checked scheduler entries",
            MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        var removed = 0;
        var failed = 0;
        foreach (var item in checkedItems)
        {
            try
            {
                // Persist removal so a directory rescan cannot re-add it.
                File.WriteAllText(item.DeletedMarker, DateTimeOffset.Now.ToString("O"));
                ShortsFlowSchedulerItems.Remove(item);
                removed++;
            }
            catch (Exception ex) { failed++; Log("Scheduler remove failed: " + ex.Message); }
        }
        Raise(nameof(AllShortsFlowSchedulerChecked));
        ShortsFlowSchedulerStatus = $"Removed {removed} checked entries from the Scheduler. Original files and YouTube uploads were retained." +
            (failed > 0 ? $" {failed} entries could not be removed." : "");
    }

    public void RefreshShortsFlowScheduler()
    {
        if (JobRunning || _shortsFlowSchedulerBusy) return;
        try
        {
            var root = Path.Combine(Settings.ProjectsRoot, "YouTube Flow Shorts");
            var checks = ShortsFlowSchedulerItems.Where(i => i.IsChecked).Select(i => i.VideoPath).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var found = new List<ShortsFlowSchedulerItem>();
            if (Directory.Exists(root))
            {
                var options = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint };
                foreach (var video in Directory.EnumerateFiles(root, "youtube-flow-sources-*.mp4", options).OrderBy(p => p, StringComparer.OrdinalIgnoreCase))
                {
                    try
                    {
                        if (new FileInfo(video).Length == 0 || File.Exists(video + ".shorts-scheduler-removed")) continue;
                        var name = Path.GetFileNameWithoutExtension(video);
                        var fingerprint = name["youtube-flow-sources-".Length..];
                        var manifest = Path.Combine(Path.GetDirectoryName(video)!, "stock-sources-" + fingerprint + ".json");
                        // The manifest is saved only AFTER FFmpeg completes.
                        // Never treat a partial render or an intermediate clip as uploadable.
                        if (!File.Exists(manifest)) continue;
                        using var doc = JsonDocument.Parse(File.ReadAllText(manifest));
                        if (!doc.RootElement.TryGetProperty("footage_complete", out var complete) || complete.ValueKind != JsonValueKind.True) continue;
                        var title = GetString(doc.RootElement, "title");
                        if (string.IsNullOrWhiteSpace(title)) continue;
                        if (GetString(doc.RootElement, "aspect_ratio") != "9:16" ||
                            !doc.RootElement.TryGetProperty("target_seconds", out var target) ||
                            !target.TryGetInt32(out var seconds) || seconds is not (60 or 90 or 120)) continue;
                        var item = new ShortsFlowSchedulerItem { VideoPath = Path.GetFullPath(video), Title = title, TargetSeconds = seconds };
                        try
                        {
                            item.Restore();
                            if (!File.Exists(item.StateFile))
                            {
                                var thumb = Directory.EnumerateFiles(Path.GetDirectoryName(video)!, "thumbnail*.png")
                                    .OrderByDescending(File.GetLastWriteTimeUtc).FirstOrDefault();
                                if (thumb is not null) item.SetThumbnail(thumb);
                            }
                            // Publishing history is informational; do not lock
                            // a scheduler item based on another tab's status.
                            if (item.Status == "Ready" && PublishingQueue.Any(q => q.VideoPath.Equals(item.VideoPath, StringComparison.OrdinalIgnoreCase) &&
                                (q.YouTubeStatus == "Scheduled" || q.YouTubeStatus == "Published" ||
                                 q.YouTubeStatus.StartsWith("Submission attempted", StringComparison.OrdinalIgnoreCase))))
                                item.Status = "Previously submitted in Publishing";
                        }
                        catch (Exception ex)
                        {
                            item.Status = "Review required";
                            Log("Flow Scheduler state/thumbnail could not be restored: " + ex.Message);
                        }
                        item.IsChecked = checks.Contains(item.VideoPath);
                        item.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(ShortsFlowSchedulerItem.IsChecked)) Raise(nameof(AllShortsFlowSchedulerChecked)); };
                        found.Add(item);
                    }
                    catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
                    { Log("Flow Scheduler skipped an unreadable manifest: " + ex.Message); }
                }
            }
            ShortsFlowSchedulerItems.Clear();
            foreach (var item in found) ShortsFlowSchedulerItems.Add(item);
            Raise(nameof(AllShortsFlowSchedulerChecked));
            ShortsFlowSchedulerStatus = $"{found.Count} completed YouTube Flow Shorts export(s). All entries are selectable. Click a thumbnail to replace it.";
        }
        catch (Exception ex) { ShortsFlowSchedulerStatus = "Video scan failed: " + ex.Message; Log(ShortsFlowSchedulerStatus); }
    }

    private async Task<YouTubeFlowChannelSchedule> ReadShortsFlowChannelAsync()
    {
        ShortsFlowSchedulerChannel = "Reading the currently signed-in YouTube Studio channel...";
        try
        {
            var schedule = await new YouTubeFlowShortsChannelReader(_browser).ReadAsync(Settings, Log, _cts.Token, ShortsFlowSchedulerReadToken);
            ShortsFlowSchedulerChannel = "Channel " + schedule.ChannelId + " | Latest: " +
                (schedule.Latest.HasValue ? YouTubeFlowSchedulePolicy.Format(schedule.Latest.Value) : "None scheduled") +
                " | Next: " + YouTubeFlowSchedulePolicy.Format(YouTubeFlowShortsSchedulePolicy.NextSlot(DateTimeOffset.Now, schedule.Latest));
            return schedule;
        }
        catch { ShortsFlowSchedulerChannel = "Channel schedule not verified. No upload authorized."; throw; }
    }

    private async Task WriteShortsFlowSeoAsync(bool force)
    {
        var items = ShortsFlowSchedulerItems.Where(i => i.CanSelect && i.IsChecked).ToArray();
        if (items.Length == 0) { ShortsFlowSchedulerStatus = "Check the videos to write SEO for."; return; }
        var count = await GenerateShortsFlowSeoBatchAsync(items, force);
        ShortsFlowSchedulerStatus = $"SEO saved for {count} video(s). Existing SEO was {(force ? "replaced" : "preserved")}.";
    }

    // Every invocation (Write SEO, Retry SEO or automatic missing SEO)
    // uses one fresh conversation and the same project instance for all
    // requests. A fresh project for each video would start separate chats.
    private async Task<int> GenerateShortsFlowSeoBatchAsync(IEnumerable<ShortsFlowSchedulerItem> items, bool force)
    {
        var pending = items.Where(item => force || !item.HasSeo).ToArray();
        if (pending.Length == 0) return 0;
        _cts.Token.ThrowIfCancellationRequested();
        var batchProject = new VideoProject { Title = "YouTube Shorts Scheduler SEO batch", Topic = "YouTube SEO Winner Mode" };
        _chat.RequestNewChat();
        string? conversation = null;
        for (var i = 0; i < pending.Length; i++)
        {
            _cts.Token.ThrowIfCancellationRequested();
            if (i > 0 && string.IsNullOrWhiteSpace(batchProject.ChatGptConversationUrl))
                throw new InvalidOperationException("The SEO batch conversation URL was not captured. Stopping rather than starting a second chat.");
            ShortsFlowSchedulerStatus = $"Writing Winner Mode SEO {i + 1}/{pending.Length}: {pending[i].Title}";
            await GenerateShortsFlowSchedulerSeoAsync(pending[i], batchProject);
            var current = batchProject.ChatGptConversationUrl;
            if (i == 0) conversation = current;
            else if (!string.Equals(conversation?.TrimEnd('/'), current?.TrimEnd('/'), StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("The SEO conversation changed unexpectedly. Stopping the batch to preserve the single-chat workflow.");
        }
        return pending.Length;
    }

    private async Task GenerateShortsFlowSchedulerSeoAsync(ShortsFlowSchedulerItem item, VideoProject batchProject)
    {
        var inputTitle = item.Title.Trim();
            var prompt = "YouTube SHORTS SEO WINNER MODE. Create a high-CTR, accurate, copy-ready SEO pack " +
                "from the supplied video title alone. Rewrite it into one compelling curiosity-driven clickbait " +
                "title, maximum 100 characters, that stays faithful to the topic and does not mislead. " +
                "Prefer a strong specific hook and natural search terms; no invented facts, false claims, " +
                "fake sources, guaranteed outcomes or invented footage. No script is supplied; do not claim " +
                "that the video covers details not established by the title. Write a concise 40-100 word " +
                "description with a strong opening, relevant keywords and a natural call to action. " +
                "Provide 8-15 distinct relevant search tags (combined comma-separated length at most 450 " +
                "characters), 3-5 relevant hashtags including #Shorts and one engaging pinned question. No thumbnail, no image " +
                "generation, no thumbnail concept. Return exactly one JSON object in a fenced JSON block " +
                "with schema {\"response_type\":\"youtube_flow_seo_v1\",\"title\":\"...\",\"description\":\"...\"," +
                "\"tags\":[\"...\"],\"hashtags\":[\"#...\"],\"pinned_comment\":\"...\"}. " +
                "VIDEO TITLE: " + inputTitle;
            // The prompt still describes only this video's title; metadata
            // and results remain separate even though the thread is shared.
            var raw = await _chat.GenerateTextAsync(
                batchProject, Settings, prompt, Log, _cts.Token);
            using var doc = JsonDocument.Parse(raw);
            var root = doc.RootElement;
            if (GetString(root, "response_type") != "youtube_flow_seo_v1")
                throw new InvalidDataException("SEO response was not in the expected format.");
            var newTitle = GetString(root, "title");
            var newDescription = GetString(root, "description");
            if (string.IsNullOrWhiteSpace(newTitle) || newTitle.Length > 100 ||
                string.IsNullOrWhiteSpace(newDescription))
                throw new InvalidDataException("SEO title or description is missing/invalid.");
            static string ListField(JsonElement obj, string key)
            {
                if (!obj.TryGetProperty(key, out var array) ||
                    array.ValueKind != JsonValueKind.Array)
                    throw new InvalidDataException($"SEO '{key}' must be an array.");
                return string.Join(", ", array.EnumerateArray()
                    .Where(x => x.ValueKind == JsonValueKind.String)
                    .Select(x => x.GetString()?.Trim())
                    .Where(x => !string.IsNullOrWhiteSpace(x)));
            }
            var tags = ListField(root, "tags");
            var hashtags = ListField(root, "hashtags");
            var hashList = hashtags.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
                .Where(h => h.StartsWith("#") && h.Length>1 && !h.Any(char.IsWhiteSpace))
                .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            if (!hashList.Contains("#Shorts", StringComparer.OrdinalIgnoreCase)) hashList.Insert(0,"#Shorts");
            hashtags=string.Join(", ",hashList.Take(5));
            if (string.IsNullOrWhiteSpace(tags) || tags.Length > 450 || string.IsNullOrWhiteSpace(hashtags))
                throw new InvalidDataException("SEO tags or hashtags are missing, or tags exceed 500 characters.");

        // Validate the entire pack before replacing previously saved SEO.
        var descriptionWithHashtags = newDescription.Trim() + "\n\n" +
            string.Join(" ", hashtags.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries));
        var error = YouTubeShortsPolicy.ValidateMetadata(newTitle, descriptionWithHashtags);
        if (error is not null) throw new InvalidDataException(error);
        item.SeoTitle = newTitle;
        item.Description = newDescription;
        item.Tags = tags;
        item.Hashtags = hashtags;
        item.PinnedComment = GetString(root, "pinned_comment");
        item.NotifyDetails();
        item.Save();
    }

    private async Task AddShortsFlowThumbnailsAsync()
    {
        var everydaySecrets = ShortsFlowSchedulerSelectedChannel == "Everyday Secrets";
        var items = ShortsFlowSchedulerItems.Where(i => i.IsChecked).ToArray();
        if (items.Length == 0) { ShortsFlowSchedulerStatus = "Check the videos that need thumbnails."; return; }
        var completed = 0;
        foreach (var item in items)
        {
            _cts.Token.ThrowIfCancellationRequested();
            if (!File.Exists(item.VideoPath))
                throw new FileNotFoundException("Completed video missing: " + item.Title);
            ShortsFlowSchedulerStatus = $"Generating thumbnail {completed + 1}/{items.Length} in the designated ChatGPT thread: {item.Title}";
            var destination = item.VideoPath + ".shorts-scheduler-thumbnail-" + Guid.NewGuid().ToString("N")[..8] + ".png";
            // Generate from the original YouTube Flow Shorts video title, not the
            // rewritten SEO title. Do not modify the user's previous image
            // until a new full-resolution thumbnail has been saved.
            await _chat.GenerateChannelSchedulerThumbnailAsync(item.Title, Settings, destination, message =>
            {
                Log(message);
                ShortsFlowSchedulerStatus = $"Thumbnail {completed + 1}/{items.Length}: {message}";
            }, _cts.Token, recoverUnassigned: item.ThumbnailPreview is null, everydaySecrets: everydaySecrets, shorts: true);
            ShortsFlowSchedulerStatus = $"Thumbnail {completed + 1}/{items.Length}: downloaded; assigning to {item.Title}.";
            var fitted = Path.ChangeExtension(destination, ".portrait.png");
            ShortsFlowSchedulerItem.PreparePortraitThumbnail(destination, fitted);
            destination=fitted;
            var test = new ShortsFlowSchedulerItem();
            test.SetThumbnail(destination);
            if (test.ThumbnailPreview is null)
                throw new InvalidDataException("ChatGPT thumbnail could not be decoded for " + item.Title);
            item.SetThumbnail(destination);
            item.Save();
            completed++;
            Log("Scheduler thumbnail saved for " + item.Title + ": " + destination);
            ShortsFlowSchedulerStatus = $"Thumbnail {completed}/{items.Length} saved and assigned: {item.Title}";
        }
        ShortsFlowSchedulerStatus = $"Thumbnails saved for {completed}/{items.Length} checked videos using the designated conversation only.";
    }

    private async Task StartShortsFlowSchedulingAsync()
    {
        var items = ShortsFlowSchedulerItems.Where(i => i.IsChecked && i.CanSelect).ToArray();
        if (items.Length == 0) { ShortsFlowSchedulerStatus = "Check one or more ready videos."; return; }
        if (!ShortsFlowSchedulerAudienceConfirmed)
        {
            ShortsFlowSchedulerStatus = "Confirm the selected videos are not made for kids and you have publishing rights.";
            return;
        }
        foreach (var item in items)
        {
            if (!File.Exists(item.VideoPath) || new FileInfo(item.VideoPath).Length == 0)
                throw new FileNotFoundException("Completed video missing: " + item.Title);
            var videoError=await YouTubeFlowShortsProductionPolicy.ValidateExportAsync(item.VideoPath,Settings.FfprobePath,item.TargetSeconds,_cts.Token);
            if(videoError is not null) throw new InvalidDataException(item.Title + ": " + videoError);
            if (!File.Exists(item.ThumbnailPath) || new FileInfo(item.ThumbnailPath).Length <= 0 || item.ThumbnailPreview is null)
                throw new InvalidOperationException("Select a valid PNG/JPG custom thumbnail for " + item.Title);
        }
        // Generate missing metadata first, in a single chat for this batch,
        // so an SEO failure cannot leave a draft.
        await GenerateShortsFlowSeoBatchAsync(items, false);
        foreach(var item in items)
        {
            var error=YouTubeShortsPolicy.ValidateMetadata(item.SeoTitle,item.UploadDescription);
            if(error is not null || item.Tags.Length>500) throw new InvalidDataException(item.Title + ": " + (error ?? "Tags exceed 500 characters."));
        }
        var schedule = await ReadShortsFlowChannelAsync();
        var titles = schedule.ScheduledTitles.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var possibleDuplicates = items.Any(i => i.Status != "Ready" || titles.Contains(i.SeoTitle) || titles.Contains(i.Title)) ||
            items.Select(i => i.SeoTitle).Distinct(StringComparer.OrdinalIgnoreCase).Count() != items.Length;
        var latest = schedule.Latest;
        foreach (var item in items)
        {
            item.AssignedSlot = YouTubeFlowShortsSchedulePolicy.NextSlot(DateTimeOffset.Now, latest);
            latest = item.AssignedSlot;
            item.NotifyDetails();
            item.Save();
        }
        var preview = string.Join("\n", items.Take(12).Select(i => i.SlotDisplay + " — " + i.SeoTitle));
        if (items.Length > 12) preview += "\n... and " + (items.Length - 12) + " more";
        if (MessageBox.Show("Schedule " + items.Length + " selected videos on channel " + schedule.ChannelId +
            "?\n\n" + preview + "\n\nYou confirm the audience setting, metadata, thumbnails and rights. " +
            "Each video will remain private until its scheduled time. The batch continues after Studio acknowledges each Schedule action, without reopening Content." +
            (possibleDuplicates ? "\n\nSome items have previous attempts or matching titles. Continuing starts a new upload; review or delete old drafts/uploads in Studio yourself to avoid duplicates." : ""),
            "Confirm YouTube Flow Shorts scheduling", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
        { ShortsFlowSchedulerStatus = "Scheduling canceled before any upload."; return; }

        var service = new YouTubeShortsPublishService(_browser);
        var completed = 0;
        try
        {
            foreach (var item in items)
            {
                _cts.Token.ThrowIfCancellationRequested();
                if (item.AssignedSlot is not { } slot || slot <= DateTimeOffset.Now.AddMinutes(20))
                    throw new InvalidOperationException("Assigned posting time is now too close. Refresh the channel and start again for remaining videos.");
                item.ChannelId = schedule.ChannelId;
                item.Status = "Uploading";
                // Persist progress before starting the browser operation; the
                // user may explicitly select and retry any item afterward.
                item.Save();
                ShortsFlowSchedulerStatus = $"Scheduling {completed + 1}/{items.Length}: {item.SeoTitle} → {item.SlotDisplay}";
                string result;
                try
                {
                    result = await service.PublishFlowVideoAsync(Settings, schedule.ChannelId,
                        item.VideoPath, item.SeoTitle, item.UploadDescription, item.Tags,
                        item.ThumbnailPath, slot, Log, _cts.Token);
                    var receiptConfirmed = result.StartsWith("YouTube: SUBMISSION_CONFIRMED", StringComparison.Ordinal);
                    var acknowledged = result.StartsWith("YouTube: SUBMISSION_ACKNOWLEDGED", StringComparison.Ordinal);
                    if (!receiptConfirmed && !acknowledged)
                        throw new InvalidOperationException(result);
                    // The schedule was read once before this batch. Do not
                    // open Content again after each successful UI handoff.
                    // Retain the distinction between a receipt and an
                    // acknowledgement, which is not independent verification.
                    item.Status = receiptConfirmed ? "Scheduled" : "Schedule acknowledged";
                    item.Save();
                    completed++;
                    Log("Flow Scheduler accepted: " + item.SeoTitle + " — " + item.SlotDisplay + " — " + result);
                }
                catch
                {
                    item.Status = "Upload incomplete — retry available";
                    item.Save();
                    throw;
                }
            }
            ShortsFlowSchedulerStatus = $"Scheduling finished: {completed}/{items.Length} accepted by Studio (no additional Content scans).";
        }
        finally
        {
            ShortsFlowSchedulerAudienceConfirmed = false;
            Raise(nameof(AllShortsFlowSchedulerChecked));
        }
    }
}
