using System.Collections.ObjectModel;
using System.Text.Json;
using System.Windows.Input;
using ZeroVideo.App.Infrastructure;

namespace ZeroVideo.App.ViewModels;

public sealed partial class MainViewModel
{
    private string _seriesTheme = "Celebrity Horror Stories";
    private int _seriesEpisodeCount = 10;
    private string _seriesStatus = "Enter a series theme, generate distinct episodes, then choose Short Form or Long Form.";
    public string SeriesTheme
    {
        get => _seriesTheme; set => Set(ref _seriesTheme,value);
    }
    public int SeriesEpisodeCount
    {
        get => _seriesEpisodeCount; set => Set(ref _seriesEpisodeCount,Math.Clamp(value,3,30));
    }
    public string SeriesStatus
    {
        get => _seriesStatus; private set => Set(ref _seriesStatus,value);
    }
    public ObservableCollection<VideoIdea> SeriesEpisodes { get; } = [];
    public ICommand GenerateContentSeriesCommand { get; private set; } = null!;
    public ICommand AddContentSeriesToShortsCommand { get; private set; } = null!;
    public ICommand AddContentSeriesToLongFormCommand { get; private set; } = null!;

    private void InitializeContentSeriesCommands()
    {
        GenerateContentSeriesCommand = new AsyncCommand(()=>RunManagedJobAsync("Content Series",GenerateContentSeriesAsync));
        AddContentSeriesToLongFormCommand = new RelayCommand(QueueCheckedSeriesToLongForm);
        AddContentSeriesToShortsCommand = new RelayCommand(() =>
        {
            var chosen=SeriesEpisodes.Where(x=>x.IsChecked).ToList();
            if(chosen.Count==0)
            {
                SeriesStatus="Check the episodes you want to send to Automation Shorts.";
                return;
            }
            var titles=new HashSet<string>(
                ShortQueue.Select(x=>x.Idea.Trim()),StringComparer.OrdinalIgnoreCase);
            var added=0;
            foreach(var episode in chosen)
            {
                if(!titles.Add(episode.Title))continue;
                if(ShortQueue.Count==1&&string.IsNullOrWhiteSpace(ShortQueue[0].Idea))
                    ShortQueue[0].Idea=episode.Title;
                else ShortQueue.Add(new ShortQueueEntry{Idea=episode.Title});
                added++;
            }
            SeriesStatus=$"Queued {added} series episode(s) in their planned order. " +
                "Existing duplicate titles were skipped. Video generation has not started.";
        });
    }

    private void QueueCheckedSeriesToLongForm()
    {
        var chosen=SeriesEpisodes.Where(x=>x.IsChecked).ToList();
        if(chosen.Count==0)
        {
            SeriesStatus="Check one or more episodes to add to Long Form Automation.";
            return;
        }
        var added=AddTitlesToLongFormQueue(chosen.Select(x=>x.Title));
        SeriesStatus=$"Added {added} series episode(s) in order to Long Form Automation "+
            "(16:9). Existing duplicate titles were skipped. Nothing has published.";
    }

    private async Task GenerateContentSeriesAsync()
    {
        var theme=SeriesTheme.Trim();
        if(theme.Length<3)
        {
            SeriesStatus="Enter a descriptive series theme first.";
            return;
        }
        try
        {
            SeriesStatus=$"Planning {SeriesEpisodeCount} distinct episodes about {theme}...";
            await PrepareIdeaGenerationAsync();
            var context="Plan a cohesive series of standalone episodes. Give the topics a sensible progression " +
                "from broad appeal to specialized stories, but make each one stand alone. " +
                "Do not number the titles; ZeroVideo will number them. If this is a retry, " +
                "continue the series with distinct topics rather than starting it again.";
            var raw=await _chat.GenerateVideoIdeasAsync(theme,SeriesEpisodeCount,Settings,Log,_cts.Token,context);
            using var doc=JsonDocument.Parse(raw);
            var root=doc.RootElement;
            if(root.GetProperty("response_type").GetString()!="zerovideo_ideas_v1")
                throw new InvalidDataException("Wrong series response format.");
            var ideas=root.GetProperty("ideas");
            if(ideas.ValueKind!=JsonValueKind.Array ||
               ideas.GetArrayLength()!=SeriesEpisodeCount)
                throw new InvalidDataException($"Expected exactly {SeriesEpisodeCount} episode ideas.");
            var generated=new List<VideoIdea>();
            var titles=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach(var (idea,index) in ideas.EnumerateArray().Select((x,i)=>(x,i)))
            {
                var title=idea.GetProperty("title").GetString()?.Trim()??"";
                var hook=idea.GetProperty("hook").GetString()?.Trim()??"";
                if(title.Length==0||hook.Length==0||!titles.Add(title))
                    throw new InvalidDataException("Episode titles/hooks are missing or duplicated.");
                // Consistent ordering even if the AI used unusual numbering.
                var stripped=System.Text.RegularExpressions.Regex.Replace(title,
                    @"^(?:Episode|EP)\s*\d+\s*[-:.–]\s*","",
                    System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                generated.Add(new VideoIdea
                {
                    Title=$"Episode {index+1:00}: {stripped}",
                    Hook=hook,Niche=theme,IsChecked=true
                });
            }
            SeriesEpisodes.Clear();
            foreach(var episode in generated)SeriesEpisodes.Add(episode);
            SeriesStatus=$"{SeriesEpisodes.Count} distinct episodes ready. " +
                "Uncheck unwanted episodes, then choose Add Checked Episodes to Automation.";
        }
        catch(Exception ex)
        {
            SeriesStatus="Content Series generation failed: "+ex.Message;
            Log(SeriesStatus);
        }
    }
}
