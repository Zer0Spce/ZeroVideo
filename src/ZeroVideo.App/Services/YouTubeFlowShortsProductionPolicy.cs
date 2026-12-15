using System.Globalization;
using System.Text.Json;
using ZeroVideo.App.Models;

namespace ZeroVideo.App.Services;

public static class YouTubeFlowShortsProductionPolicy
{
    public static int Seconds(string duration) => duration switch
    {
        "1:00" => 60, "1:30" => 90, "2:00" => 120,
        _ => throw new ArgumentException("Choose 1:00, 1:30 or 2:00.", nameof(duration))
    };

    public static bool IsExport(double duration, int width, int height, int targetSeconds) =>
        targetSeconds is 60 or 90 or 120 && width == 1080 && height == 1920 &&
        double.IsFinite(duration) && Math.Abs(duration - targetSeconds) <= 0.15;

    public static double NarrationTempo(double actual, int targetSeconds)
    {
        if (targetSeconds is not (60 or 90 or 120) || !double.IsFinite(actual) || actual <= 0)
            throw new InvalidDataException("Invalid Shorts narration or target duration.");
        var tempo = actual / targetSeconds;
        if (tempo < 0.75 || tempo > 1.35)
            throw new InvalidDataException($"Narration is {actual:F1}s for a {targetSeconds}s Short. Shorten or expand the script, then regenerate narration; excessive speed changes are not allowed.");
        return tempo;
    }

    private static string Q(string path) => "\"" + path.Replace("\"", "\\\"") + "\"";

    internal static async Task FitNarrationAsync(ProcessRunner runner, ZeroVideoSettings settings,
        string source, string output, double actual, int targetSeconds, CancellationToken ct)
    {
        var tempo = NarrationTempo(actual, targetSeconds);
        var temp = output + ".part.wav";
        try
        {
            // A slight margin prevents the atempo filter's frame rounding
            // from clipping the last spoken syllable; pad remaining silence.
            var filter = "atempo=" + (tempo * 1.002).ToString("0.00000000",CultureInfo.InvariantCulture) +
                ",apad,atrim=duration=" + targetSeconds.ToString(CultureInfo.InvariantCulture);
            var result = await runner.RunAsync(settings.FfmpegPath,
                "-hide_banner -loglevel error -y -i " + Q(source) + " -af " + Q(filter) +
                " -c:a pcm_s16le " + Q(temp), ct:ct);
            if (result.ExitCode != 0 || !File.Exists(temp) || new FileInfo(temp).Length == 0)
                throw new InvalidDataException("Could not fit Shorts narration: " + result.StdErr);
            File.Move(temp, output, true);
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }

    public static async Task<string?> ValidateExportAsync(string path,string ffprobe,int targetSeconds,CancellationToken ct)
    {
        if (!File.Exists(path) || new FileInfo(path).Length == 0 || !File.Exists(ffprobe))
            return "A completed MP4 and configured FFprobe are required.";
        var result = await new ProcessRunner().RunAsync(ffprobe,
            "-v error -select_streams v:0 -show_entries stream=width,height:format=duration -of json " + Q(path), ct:ct);
        if (result.ExitCode != 0) return "FFprobe failed to inspect the Short.";
        try
        {
            using var doc=JsonDocument.Parse(result.StdOut);
            var stream=doc.RootElement.GetProperty("streams")[0];
            var width=stream.GetProperty("width").GetInt32();
            var height=stream.GetProperty("height").GetInt32();
            var duration=double.Parse(doc.RootElement.GetProperty("format").GetProperty("duration").GetString()!,
                CultureInfo.InvariantCulture);
            return IsExport(duration,width,height,targetSeconds) ? null :
                $"Short must be 1080x1920 and {targetSeconds}s; found {width}x{height}, {duration:F2}s.";
        }
        catch (Exception ex) when(ex is JsonException or InvalidOperationException or KeyNotFoundException or FormatException or IndexOutOfRangeException)
        { return "Could not read Short dimensions/duration: " + ex.Message; }
    }
}

public static class YouTubeFlowShortsSchedulePolicy
{
    public static DateTimeOffset NextSlot(DateTimeOffset now,DateTimeOffset? latest)
    {
        var floor=now.AddMinutes(20);
        if(latest.HasValue && latest.Value>floor)floor=latest.Value;
        var offset=YouTubeFlowSchedulePolicy.Offset;
        var day=floor.ToOffset(offset).Date;
        foreach(var date in new[]{day.AddHours(10),day.AddHours(20),day.AddDays(1).AddHours(10)})
        {
            var slot=new DateTimeOffset(date,offset);
            if(slot>floor)return slot;
        }
        throw new InvalidOperationException("Unable to calculate the next Shorts posting slot.");
    }
}
