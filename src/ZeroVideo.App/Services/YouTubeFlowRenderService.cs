using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using ZeroVideo.App.Models;

namespace ZeroVideo.App.Services;

/// <summary>
/// Stock-video renderer with optional shared Long Form captions and audio finishing.
/// Source footage stays muted; the verified narration is always the master clock.
/// </summary>
public sealed class YouTubeFlowRenderService(ProcessRunner runner, FfmpegService ffmpeg)
{
    public async Task<string> CombineNarrationAsync(
        IReadOnlyList<string> parts, string output,
        ZeroVideoSettings settings, Action<string>? log, CancellationToken ct)
    {
        if (parts.Count == 0) throw new InvalidDataException("No voiceover sections were generated.");
        await ffmpeg.ValidateAsync(settings, log, ct);
        if (parts.Count == 1)
        {
            if (!File.Exists(parts[0]))
                throw new FileNotFoundException("Missing narration part.", parts[0]);
            var args = "-hide_banner -loglevel error -y -i " + Quote(parts[0]) +
                " -vn -map 0:a:0 -ac 2 -ar 48000 -c:a pcm_s16le " + Quote(output);
            var one = await runner.RunAsync(settings.FfmpegPath, args, ct: ct);
            if (one.ExitCode != 0 || !File.Exists(output))
                throw new InvalidOperationException("Could not normalize narration: " + Tail(one.StdErr));
            return output;
        }
        // Normalize the audio format to WAV even for a single Clipchamp section.
        var arguments = new StringBuilder("-hide_banner -loglevel error -y ");
        for (var i = 0; i < parts.Count; i++)
        {
            if (!File.Exists(parts[i]))
                throw new FileNotFoundException("Missing narration part.", parts[i]);
            arguments.Append("-i ").Append(Quote(parts[i])).Append(' ');
        }
        var filters = new List<string>();
        for (var i = 0; i < parts.Count; i++)
            filters.Add($"[{i}:a:0]aresample=48000,aformat=sample_fmts=fltp:channel_layouts=stereo,asetpts=PTS-STARTPTS[a{i}]");
        filters.Add(string.Join("", Enumerable.Range(0, parts.Count).Select(i => $"[a{i}]")) +
            $"concat=n={parts.Count}:v=0:a=1[out]");
        arguments.Append("-filter_complex ").Append(Quote(string.Join(";", filters)))
            .Append(" -map [out] -c:a pcm_s16le -ar 48000 ")
            .Append(Quote(output));
        log?.Invoke($"FFmpeg: joining {parts.Count} voiceover section(s).");
        var result = await runner.RunAsync(settings.FfmpegPath, arguments.ToString(), ct: ct);
        if (result.ExitCode != 0 || !File.Exists(output))
            throw new InvalidOperationException("Could not join narration: " + Tail(result.StdErr));
        return output;
    }

    public static double[] PlanSceneDurations(
        IReadOnlyList<PixabayFootageScene> scenes, double narrationSeconds)
    {
        if (scenes.Count == 0 || narrationSeconds <= 0) return [];
        // Without a word-aligned speech transcript, spoken word count is a
        // better approximation than assigning identical durations to a short
        // sentence and a much longer paragraph.
        var weights = scenes.Select(scene =>
            Math.Max(1, Regex.Matches(scene.NarrationExcerpt,
                @"\b[\p{L}\p{N}]+\b").Count)).ToArray();
        var sum = weights.Sum();
        return weights.Select(w => narrationSeconds * w / sum).ToArray();
    }

    public static ProjectOptions ExportOptions(ZeroVideoSettings settings) => new()
    {
        GenerateCaptions=settings.YouTubeFlowExportSrt,
        BurnInBoldCaptions=settings.YouTubeFlowBurnCaptions,
        AddBackgroundMusic=settings.YouTubeFlowAddMusic,
        BackgroundMusicPath=settings.YouTubeFlowMusicPath,
        BackgroundMusicVolume=Math.Pow(10,Math.Clamp(settings.YouTubeFlowMusicDb,-60,0)/20),
        AddSoundEffects=settings.YouTubeFlowSfxHook
    };

    public static string ExportFingerprint(string ratio,IEnumerable<string> sources,ProjectOptions options)
    {
        var music=options.AddBackgroundMusic?new FileInfo(options.BackgroundMusicPath??
            throw new InvalidDataException("Choose a background music file.")):null;
        if(music is not null&&!music.Exists)
            throw new FileNotFoundException("Selected YouTube Flow background music is missing.",music.FullName);
        var key=string.Join("|","flow-finish-v2-phrase-captions",ratio,string.Join(">",sources),
            options.GenerateCaptions,options.BurnInBoldCaptions,options.AddBackgroundMusic,
            options.AddSoundEffects,music?.FullName??"",
            music?.Length.ToString(CultureInfo.InvariantCulture)??"",
            music?.LastWriteTimeUtc.Ticks.ToString(CultureInfo.InvariantCulture)??"",
            options.AddBackgroundMusic?options.BackgroundMusicVolume.ToString("R",CultureInfo.InvariantCulture):"");
        return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(key)))[..12];
    }

    public static VideoProject CreateCaptionProject(string title,string ratio,string narration,
        string voiceover,IReadOnlyList<PixabayFootageScene> scenes,ProjectOptions options)
    {
        return new VideoProject
        {
            Title=title,Topic=title,AspectRatio=ratio,Options=options,
            Chapters=[new ProjectChapter
            {
                Number=1,Title=title,Narration=narration,AudioPath=voiceover,
                Scenes=scenes.Select((scene,index)=>new ProjectScene
                {
                    Number=index+1,Narration=scene.NarrationExcerpt,
                    TargetSeconds=Math.Max(1,NarrationTimelineService.SplitWords(scene.NarrationExcerpt).Count)
                }).ToList()
            }]
        };
    }

    // Generate a short, quiet rising tonal cue with FFmpeg; no external SFX asset,
    // no looping sound effect and no additional time before narration.
    // Music loops to voice duration; source clip audio never enters the mix.
    public static string BuildFinalMuxArgs(string concatList,string voiceover,string output,
        double duration,ProjectOptions options)
    {
        var args="-hide_banner -loglevel error -nostdin -y -safe 0 -f concat "+
            "-i "+Quote(concatList)+" -i "+Quote(voiceover);
        var filters=new List<string>();
        var tracks=new List<string>();
        var index=2;
        if(options.AddBackgroundMusic)
        {
            if(string.IsNullOrWhiteSpace(options.BackgroundMusicPath)||
                !File.Exists(options.BackgroundMusicPath))
                throw new FileNotFoundException("YouTube Flow background music is enabled but its file is missing.",options.BackgroundMusicPath);
            args+=" -stream_loop -1 -i "+Quote(options.BackgroundMusicPath);
            var gain=Math.Clamp(options.BackgroundMusicVolume,0,1).ToString("0.######",CultureInfo.InvariantCulture);
            filters.Add($"[{index++}:a:0]aresample=48000,aformat=sample_fmts=fltp:channel_layouts=stereo,asetpts=PTS-STARTPTS,volume={gain}[bg]");
            tracks.Add("[bg]");
        }
        if(options.AddSoundEffects)
        {
            args+=" -f lavfi -i "+Quote("aevalsrc=0.065*sin(2*PI*(240*t+360*t*t)):s=48000:d=0.7");
            filters.Add($"[{index}:a:0]aformat=sample_fmts=fltp:channel_layouts=stereo,afade=t=in:st=0:d=0.06,afade=t=out:st=0.24:d=0.46[hook]");
            tracks.Add("[hook]");
        }
        if(tracks.Count>0)
        {
            filters.Insert(0,"[1:a:0]aresample=48000,aformat=sample_fmts=fltp:channel_layouts=stereo,asetpts=PTS-STARTPTS[voice]");
            filters.Add("[voice]"+string.Concat(tracks)+$"amix=inputs={tracks.Count+1}:duration=first:dropout_transition=0:normalize=0,alimiter=limit=0.95:level=false:latency=true[a]");
            args+=" -filter_complex "+Quote(string.Join(";",filters))+" -map 0:v:0 -map "+Quote("[a]");
        }
        else args+=" -map 0:v:0 -map 1:a:0";
        return args+" -t "+duration.ToString("0.000",CultureInfo.InvariantCulture)+
            " -c:v copy -c:a aac -b:a 192k -movflags +faststart "+Quote(output);
    }

    public async Task<string> RenderAsync(
        IReadOnlyList<PixabayFlowClip> clips, string voiceover, string output,
        string ratio, ZeroVideoSettings settings,
        Action<string>? log, CancellationToken ct,
        IReadOnlyList<PixabayFootageScene>? scenes = null,
        VideoProject? captionProject = null,
        NarrationTimelineService.ChapterTiming? narrationTiming = null)
    {
        if (clips.Count == 0) throw new InvalidOperationException("No Pixabay video clips available.");
        if (!File.Exists(voiceover)) throw new FileNotFoundException("Narration file missing.", voiceover);
        await ffmpeg.ValidateAsync(settings, log, ct);
        var duration = await ffmpeg.ProbeDurationAsync(voiceover, settings, ct);
        if (duration < 3 || duration > 3600)
            throw new InvalidOperationException("The voiceover must be between 3 seconds and 60 minutes.");
        var width = ratio == "9:16" ? 1080 : 1920;
        var height = ratio == "9:16" ? 1920 : 1080;
        var work = Path.Combine(Path.GetDirectoryName(output)!, "rendered");
        Directory.CreateDirectory(work);
        const double shotLength = 6d;
        var shotDurations = new List<double>(clips.Count);
        if (scenes is not null && scenes.Count > 0)
        {
            // Distribute narration time across its chronological script segments.
            // A group's video shots fill only that segment, preventing the next
            // subject from starting 5-10 seconds before/after its spoken lines.
            var sceneDurations = narrationTiming is null?PlanSceneDurations(scenes,duration):
                narrationTiming.Scenes.Select(beat=>beat.Duration).ToArray();
            if(sceneDurations.Length!=scenes.Count)
                throw new InvalidDataException("Caption and visual scene timing counts differ.");
            var orderedSceneClips = scenes.SelectMany(scene =>
                clips.Where(c => c.SearchQuery.Equals(scene.SearchQuery,
                    StringComparison.OrdinalIgnoreCase))).ToList();
            if (orderedSceneClips.Count != clips.Count ||
                !orderedSceneClips.Select(x => x.Id).SequenceEqual(clips.Select(x => x.Id)))
                throw new InvalidDataException("Pixabay footage is not in the order of the narration storyboard.");
            for (var sceneIndex = 0; sceneIndex < scenes.Count; sceneIndex++)
            {
                var scene = scenes[sceneIndex];
                var count = clips.Count(c => c.SearchQuery.Equals(scene.SearchQuery,
                    StringComparison.OrdinalIgnoreCase));
                if (count == 0) throw new InvalidDataException(
                    $"No relevant footage for narration scene {scene.SceneNumber}.");
                for (var k = 0; k < count; k++)
                    shotDurations.Add(sceneDurations[sceneIndex] / count);
            }
        }
        else
        {
            shotDurations.AddRange(Enumerable.Repeat(shotLength, clips.Count));
        }
        var rendered = new List<string>();
        for (var i = 0; i < clips.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            // A resumed project can insert newly recovered clips earlier in the plan.
            // Key the normalized shot by its real Pixabay ID and aspect dimensions,
            // not just the position (shot-01), or we would reuse unrelated footage.
            var seconds = shotDurations[i];
            var frames = Math.Max(1, (int)Math.Round(seconds * 30d));
            var creditSuffix = clips[i].MediaSource == "YouTube" ? "-credit-v1" : "";
            var file = Path.Combine(work, $"shot-{i + 1:00}-{clips[i].Id}-{width}x{height}-{frames}f-{(clips[i].IsStillImage ? "photo-v2" : "video")}{creditSuffix}.mp4");
            if (!File.Exists(file) || new FileInfo(file).Length < 4096)
            {
                var isPhoto = clips[i].IsStillImage;
                var baseFilter = $"scale={width}:{height}:force_original_aspect_ratio=increase," +
                    $"crop={width}:{height},setsar=1";
                string filter;
                if (isPhoto)
                {
                    // Ken Burns: alternate gentle zoom-in, zoom-out and lateral drift.
                    // Fade on photo boundaries; real stock video stays unmodified.
                    var variant = i % 3;
                    var zoom = variant == 1
                        ? "1.11-on*0.00015" : "1.035+on*0.00017";
                    var x = variant == 2
                        ? $"(iw-iw/zoom)*on/{Math.Max(1, frames)}"
                        : "(iw-iw/zoom)/2";
                    var y = "(ih-ih/zoom)/2";
                    var mood = scenes?.FirstOrDefault(x =>
                        x.SearchQuery.Equals(clips[i].SearchQuery,
                            StringComparison.OrdinalIgnoreCase))?.Mood ?? "neutral";
                    var color = mood is "ominous" or "tense" or "somber"
                        ? ",eq=brightness=-0.055:saturation=0.72:contrast=1.12"
                        : mood == "upbeat" ? ",eq=saturation=1.06" : "";
                    var fadeOutAt = Math.Max(0, seconds - 0.23)
                        .ToString("0.000", CultureInfo.InvariantCulture);
                    filter = baseFilter +
                        $",zoompan=z={zoom}:x={x}:y={y}:d=1:s={width}x{height}:fps=30" +
                        color + ",fade=t=in:st=0:d=0.23" +
                        $",fade=t=out:st={fadeOutAt}:d=0.23,format=yuv420p";
                }
                else filter = baseFilter + ",fps=30,format=yuv420p";
                if (clips[i].MediaSource == "YouTube")
                {
                    var creditFile = $"credit-{i:0000}.txt";
                    var credit = Regex.Replace(clips[i].Attribution, @"[\r\n\p{C}]+", " ").Trim();
                    if (credit.Length > 100) credit = credit[..100];
                    await File.WriteAllTextAsync(Path.Combine(work, creditFile), "Source: " + credit, new UTF8Encoding(false), ct);
                    filter += $",drawtext=fontfile=C\\\\:/Windows/Fonts/arial.ttf:textfile={creditFile}:expansion=none:fontsize={Math.Max(20, width / 75)}:fontcolor=white:box=1:boxcolor=black@0.55:boxborderw=7:x=w-tw-24:y=h-th-24";
                }
                var inputMode = isPhoto
                    ? "-loop 1 -framerate 30 "
                    : "-stream_loop -1 ";
                var args = "-hide_banner -loglevel error -y " + inputMode +
                    "-i " + Quote(clips[i].FilePath) + " -t " +
                    seconds.ToString("0.000", CultureInfo.InvariantCulture) + " -an " +
                    "-vf " + Quote(filter) +
                    " -c:v libx264 -preset veryfast -crf 22 " +
                    "-pix_fmt yuv420p -r 30 " + Quote(file);
                log?.Invoke($"FFmpeg: rendering footage shot {i + 1}/{clips.Count}.");
                var result = await runner.RunAsync(settings.FfmpegPath, args, workingDirectory: work, ct: ct);
                if (result.ExitCode != 0)
                    throw new InvalidOperationException(
                        $"FFmpeg could not normalize stock clip {clips[i].Id}: " + Tail(result.StdErr));
            }
            rendered.Add(file);
        }

        // Short shots provide movement while the exact narration duration is
        // the master clock. Reusing downloaded clips avoids bulk downloads.
        // Exactly one six-second segment per shot. No extra trailing repeat.
        var segments = scenes is null ? (int)Math.Ceiling(duration / shotLength) : rendered.Count;
        var concatList = Path.Combine(work, "shots.txt");
        var sb = new StringBuilder("ffconcat version 1.0\n");
        for (var i = 0; i < segments; i++)
        {
            var path = Path.GetFullPath(rendered[i % rendered.Count])
                .Replace('\\', '/').Replace("'", "'\\''");
            sb.Append("file '").Append(path).Append("'\n");
        }
        await File.WriteAllTextAsync(concatList, sb.ToString(), ct);

        var temp = Path.Combine(work, "youtube-flow-output.part.mp4");
        var tempSrt=Path.Combine(work,"youtube-flow-output.part.srt");
        var options=captionProject?.Options??new ProjectOptions
        { GenerateCaptions=false,BurnInBoldCaptions=false };
        try
        {
            var muxArgs=BuildFinalMuxArgs(concatList,voiceover,temp,duration,options);
            log?.Invoke($"FFmpeg: stitching muted clips with narration; music {(options.AddBackgroundMusic?"ON":"OFF")}, opening SFX {(options.AddSoundEffects?"ON":"OFF")}.");
            var mux=await runner.RunAsync(settings.FfmpegPath,muxArgs,ct:ct);
            if(mux.ExitCode!=0)
                throw new InvalidOperationException("FFmpeg final merge failed: "+Tail(mux.StdErr));
            if(!File.Exists(temp)||new FileInfo(temp).Length<8192)
                throw new InvalidDataException("FFmpeg returned an empty video. Original footage remains saved.");
            if(captionProject is not null && (options.GenerateCaptions||options.BurnInBoldCaptions))
            {
                if(narrationTiming is null)throw new InvalidDataException("Missing narration caption timeline.");
                await ffmpeg.ApplyYouTubeFlowCaptionsAsync(captionProject,narrationTiming,temp,
                    tempSrt,work,settings,log,ct);
            }
            await ffmpeg.ValidateAudibleAudioAsync(temp,settings,"YouTube Flow final video",log,ct);
            File.Move(temp,output,true);
            if(options.GenerateCaptions && File.Exists(tempSrt))
                File.Move(tempSrt,Path.ChangeExtension(output,".srt"),true);
        }
        finally
        {
            if(File.Exists(temp))File.Delete(temp);
            if(File.Exists(tempSrt))File.Delete(tempSrt);
        }
        log?.Invoke("YouTube Flow MP4 ready: " + output);
        return output;
    }

    private static string Quote(string text) => "\"" + text.Replace("\"", "\\\"") + "\"";
    private static string Tail(string value)
        => value.Length > 1000 ? value[^1000..] : value;
}
