using System.Globalization;

namespace ZeroVideo.App.Services;

public static class YouTubeFlowQueuePolicy
{
    public static string[] ParseTitles(string input) =>
        input.Split(new[] { "\r\n", "\n", "\r" }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(title => !string.IsNullOrWhiteSpace(title)).ToArray();

    public static string SafeTitle(string title)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var clean = new string(title.Where(c => !invalid.Contains(c) && !char.IsControl(c)
            && !"<>:\"/\\|?*".Contains(c)).Take(70).ToArray()).Trim().TrimEnd('.');
        if (string.IsNullOrWhiteSpace(clean)) clean = "Untitled";
        // Also safe when this helper is used for a standalone SEO folder.
        var stem = clean.Split('.')[0].ToUpperInvariant();
        if (stem is "CON" or "PRN" or "AUX" or "NUL" ||
            (stem.Length == 4 && (stem.StartsWith("COM") || stem.StartsWith("LPT")) &&
                stem[3] >= '1' && stem[3] <= '9'))
            clean = "_" + clean;
        return clean;
    }

    public static string ItemFolder(string batchRoot, int index, string title)
    {
        if (index < 1) throw new ArgumentOutOfRangeException(nameof(index));
        return Path.Combine(batchRoot, index.ToString("D2", CultureInfo.InvariantCulture) + "-" + SafeTitle(title));
    }
}
