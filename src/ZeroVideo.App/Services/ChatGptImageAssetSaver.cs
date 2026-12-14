using System.Text.Json;
using Microsoft.Playwright;

namespace ZeroVideo.App.Services;

public static class ChatGptImageAssetSaver
{
    public static async Task<bool> TrySaveFullResolutionPngAsync(
        ILocator image,
        string destination,
        string sceneLabel,
        Action<string>? log = null)
    {
        try
        {
            // Do NOT screenshot the DOM element. ChatGPT overlays Edit/download controls and
            // the composer on top of the rendered image, so a locator screenshot can capture
            // browser UI and is limited to the displayed size. Instead, fetch the actual
            // image resource inside the authenticated ChatGPT page, decode it at its native
            // resolution, and export only those pixels to a lossless PNG.
            var raw = await image.EvaluateAsync<string>("""
async el => {
  try {
    const src = el.currentSrc || el.src || '';
    if (!src) return '';
    const response = await fetch(src, { credentials: 'include', cache: 'no-store' });
    if (!response.ok) return '';
    const blob = await response.blob();
    if (!blob || !blob.size || !blob.type.startsWith('image/')) return '';
    const bitmap = await createImageBitmap(blob);
    const width = bitmap.width || el.naturalWidth || 0;
    const height = bitmap.height || el.naturalHeight || 0;
    if (!width || !height) return '';
    const canvas = document.createElement('canvas');
    canvas.width = width;
    canvas.height = height;
    const ctx = canvas.getContext('2d', { alpha: true });
    ctx.drawImage(bitmap, 0, 0, width, height);
    if (bitmap.close) bitmap.close();
    const dataUrl = canvas.toDataURL('image/png');
    return JSON.stringify({ dataUrl, width, height, sourceBytes: blob.size, sourceType: blob.type });
  } catch {
    return '';
  }
}
""");

            if (string.IsNullOrWhiteSpace(raw)) return false;
            var payload = JsonSerializer.Deserialize<ImageAssetPayload>(raw, new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
            if (payload is null || string.IsNullOrWhiteSpace(payload.DataUrl)) return false;

            // Refuse thumbnail/preview-sized captures. A scene visual should be suitable for
            // 1080p rendering without relying on a tiny browser preview.
            if ((long)payload.Width * payload.Height < 700_000 || Math.Max(payload.Width, payload.Height) < 1000)
            {
                log?.Invoke($"{sceneLabel}: rejected low-resolution ChatGPT preview ({payload.Width}x{payload.Height}); waiting for the full image asset.");
                return false;
            }

            var comma = payload.DataUrl.IndexOf(',');
            if (comma < 0) return false;
            var bytes = Convert.FromBase64String(payload.DataUrl[(comma + 1)..]);
            if (bytes.Length < 50_000) return false;

            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            var temp = destination + ".tmp";
            await File.WriteAllBytesAsync(temp, bytes);
            File.Move(temp, destination, true);

            var sizeMb = bytes.Length / 1024d / 1024d;
            log?.Invoke($"{sceneLabel}: saved original ChatGPT image pixels at {payload.Width}x{payload.Height} ({sizeMb:0.0} MB PNG). No webpage screenshot used.");
            return true;
        }
        catch
        {
            try { if (File.Exists(destination + ".tmp")) File.Delete(destination + ".tmp"); } catch { }
            return false;
        }
    }

    // Scheduler-only recovery path. Keep the existing scene-image saver
    // unchanged. Prefer the original resource, then the browser-decoded
    // pixels, then a clearly logged image-element capture as a last resort.
    internal static async Task<bool> TrySaveSchedulerThumbnailAsync(
        IPage page, ILocator image, string destination, Action<string>? log,
        CancellationToken ct, bool allowScreenshot = false, Action? requireThread = null)
    {
        ct.ThrowIfCancellationRequested();
        requireThread?.Invoke();
        var temp = destination + ".capture-" + Guid.NewGuid().ToString("N") + ".png";
        try
        {
            // Bound the resource fetch so a stalled image URL cannot hold
            // the entire scheduler batch indefinitely.
            var originalData = await image.EvaluateAsync<string>(
                """
                async el => {
                    const controller=new AbortController();
                    const timer=setTimeout(()=>controller.abort(),12000);
                    try {
                        const src=el.currentSrc||el.src||'';
                        if(!src)return '';
                        const response=await fetch(src,{credentials:'include',signal:controller.signal});
                        if(!response.ok)return '';
                        const bitmap=await createImageBitmap(await response.blob());
                        const canvas=document.createElement('canvas');
                        canvas.width=bitmap.width;canvas.height=bitmap.height;
                        canvas.getContext('2d').drawImage(bitmap,0,0);
                        bitmap.close();
                        return canvas.toDataURL('image/png');
                    } catch {return '';}
                    finally {clearTimeout(timer);}
                }
                """);
            if (originalData.StartsWith("data:image/png;base64,", StringComparison.Ordinal))
            {
                var bytes = Convert.FromBase64String(originalData["data:image/png;base64,".Length..]);
                if (await WriteSchedulerPngAsync(bytes, temp, ct))
                {
                    ct.ThrowIfCancellationRequested();
                    requireThread?.Invoke();
                    File.Move(temp, destination, true);
                    log?.Invoke("Scheduler thumbnail: downloaded and saved the original image resource.");
                    return true;
                }
            }
            // The browser may already have decoded a blob even if a second
            // authenticated fetch fails. Read the loaded image's pixels.
            ct.ThrowIfCancellationRequested();
            requireThread?.Invoke();
            var canvasData = await image.EvaluateAsync<string>(
                """
                el => {
                    try {
                        if(!el.complete||!el.naturalWidth||!el.naturalHeight)return '';
                        const canvas=document.createElement('canvas');
                        canvas.width=el.naturalWidth;canvas.height=el.naturalHeight;
                        const ctx=canvas.getContext('2d');
                        ctx.drawImage(el,0,0);
                        return canvas.toDataURL('image/png');
                    } catch {return '';}
                }
                """);
            if (canvasData.StartsWith("data:image/png;base64,", StringComparison.Ordinal))
            {
                var bytes = Convert.FromBase64String(canvasData["data:image/png;base64,".Length..]);
                if (await WriteSchedulerPngAsync(bytes, temp, ct))
                {
                    requireThread?.Invoke();
                    File.Move(temp, destination, true);
                    log?.Invoke("Scheduler thumbnail: saved the browser-decoded original image pixels.");
                    return true;
                }
            }

            // Use the same signed-in browser context's normal HTTP client
            // for the actual HTTPS image resource when canvas is blocked by CORS.
            ct.ThrowIfCancellationRequested();
            requireThread?.Invoke();
            var source = await image.EvaluateAsync<string>("el => el.currentSrc || el.src || ''");
            if (Uri.TryCreate(source, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps)
            {
                try
                {
                    var response = await page.Context.APIRequest.GetAsync(source, new() { Timeout = 15000 });
                    try
                    {
                        if (response.Ok && await WriteSchedulerPngAsync(await response.BodyAsync(), temp, ct))
                        {
                            requireThread?.Invoke();
                            File.Move(temp, destination, true);
                            log?.Invoke("Scheduler thumbnail: downloaded original image through the signed-in browser context.");
                            return true;
                        }
                    }
                    finally { await response.DisposeAsync(); }
                }
                catch (PlaywrightException ex)
                {
                    log?.Invoke("Scheduler thumbnail: original image request failed: " + ex.Message.Split('\n')[0]);
                }
            }

            if (allowScreenshot)
            {
                if (await TryDownloadSchedulerImageAsync(page, image, temp, log, ct, requireThread))
                {
                    requireThread?.Invoke();
                    File.Move(temp, destination, true);
                    return true;
                }
                ct.ThrowIfCancellationRequested();
                requireThread?.Invoke();
                // User-requested final fallback: only the matched image,
                // never a full-page screenshot or an unrelated prior image.
                await image.ScrollIntoViewIfNeededAsync(new() { Timeout = 8000 });
                await page.Mouse.MoveAsync(1, 1);
                var bytes = await image.ScreenshotAsync(new() { Timeout = 10000 });
                if (await WriteSchedulerPngAsync(bytes, temp, ct))
                {
                    requireThread?.Invoke();
                    File.Move(temp, destination, true);
                    log?.Invoke("Scheduler thumbnail: saved image-element capture fallback (display resolution, not original asset).");
                    return true;
                }
            }
            log?.Invoke("Scheduler thumbnail: image save methods did not yield a decodable image yet.");
            return false;
        }
        catch (Exception ex) when (ex is PlaywrightException or IOException or FormatException or NotSupportedException or ArgumentException)
        {
            log?.Invoke("Scheduler thumbnail: image save failed: " + ex.Message.Split('\n')[0]);
            return false;
        }
        finally
        {
            try { if (File.Exists(temp)) File.Delete(temp); } catch (IOException) { }
        }
    }

    // Use ChatGPT's own image download action when the rendered image
    // resource cannot be fetched. Scope to the matched image's reply or
    // the viewer opened from that image, not a page-wide Download button.
    internal static async Task<bool> TryDownloadSchedulerImageAsync(
        IPage page, ILocator image, string destination, Action<string>? log,
        CancellationToken ct, Action? requireThread = null)
    {
        var rawPath = destination + ".download-" + Guid.NewGuid().ToString("N");
        var openedViewer = false;
        try
        {
            requireThread?.Invoke();
            ct.ThrowIfCancellationRequested();
            var downloadSelector = "button[aria-label='Download' i], button[aria-label='Download image' i], button[aria-label='Save image' i], button[title='Download' i], button[title='Download image' i], [data-testid='download-image-button'], [data-testid='image-download-button'], a[download]";
            async Task<ILocator?> FindButtonAsync(ILocator scope)
            {
                var controls = scope.Locator(downloadSelector);
                var found = new List<ILocator>();
                for (var i = 0; i < await controls.CountAsync(); i++)
                {
                    var c = controls.Nth(i);
                    if (await c.IsVisibleAsync() && await c.IsEnabledAsync()) found.Add(c);
                }
                if (found.Count == 1) return found[0];
                var named = scope.GetByRole(AriaRole.Button, new() { NameRegex = new System.Text.RegularExpressions.Regex(@"^\s*(Download|Download image|Save image)\s*$", System.Text.RegularExpressions.RegexOptions.IgnoreCase) });
                return await named.CountAsync() == 1 && await named.IsVisibleAsync() && await named.IsEnabledAsync() ? named : null;
            }

            await image.ScrollIntoViewIfNeededAsync(new() { Timeout = 5000 });
            await image.HoverAsync(new() { Timeout = 5000 });
            ILocator? control = null;
            // Nearest parent first; stop before common conversation/page roots.
            for (var depth = 1; depth <= 6 && control is null; depth++)
            {
                var parent = image.Locator("xpath=" + string.Join("/", Enumerable.Repeat("..", depth)));
                if (await parent.CountAsync() != 1) break;
                if (await parent.EvaluateAsync<bool>("e => ['MAIN','BODY','HTML'].includes(e.tagName)")) break;
                if (await parent.Locator("img").CountAsync() != 1) break;
                control = await FindButtonAsync(parent);
            }
            if (control is null)
            {
                // Generated images commonly expose Download only in their
                // expanded image viewer. Open just the selected image.
                var existing = page.Locator("[role=dialog]:visible, [aria-modal=true]:visible");
                if (await existing.CountAsync() > 0) return false;
                await image.ClickAsync(new() { Timeout = 5000 });
                openedViewer = true;
                requireThread?.Invoke();
                for (var i = 0; i < 12 && control is null; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    requireThread?.Invoke();
                    var dialogs = page.Locator("[role=dialog]:visible, [aria-modal=true]:visible");
                    for (var j = 0; j < await dialogs.CountAsync(); j++)
                    {
                        var d = dialogs.Nth(j);
                        if (await d.Locator("img:visible").CountAsync() == 0) continue;
                        control = await FindButtonAsync(d);
                        if (control is not null) break;
                    }
                    if (control is null) await Task.Delay(250, ct);
                }
            }
            if (control is null) return false;
            requireThread?.Invoke();
            ct.ThrowIfCancellationRequested();
            var download = await page.RunAndWaitForDownloadAsync(
                () => control.ClickAsync(new() { Timeout = 5000 }),
                new() { Timeout = 15000 });
            await download.SaveAsAsync(rawPath);
            ct.ThrowIfCancellationRequested();
            requireThread?.Invoke();
            if (!await WriteSchedulerPngAsync(await File.ReadAllBytesAsync(rawPath, ct), destination, ct)) return false;
            log?.Invoke("Scheduler thumbnail: downloaded the matched image using ChatGPT's own Download control.");
            return true;
        }
        catch (Exception ex) when (ex is PlaywrightException or IOException or TimeoutException or NotSupportedException)
        {
            log?.Invoke("Scheduler thumbnail: native image download unavailable: " + ex.Message.Split('\n')[0]);
            return false;
        }
        finally
        {
            if (openedViewer)
            {
                try { requireThread?.Invoke(); await page.Keyboard.PressAsync("Escape"); } catch (Exception ex) when (ex is PlaywrightException or InvalidOperationException) { }
            }
            try { if (File.Exists(rawPath)) File.Delete(rawPath); } catch (IOException) { }
        }
    }

    private static async Task<bool> WriteSchedulerPngAsync(byte[] bytes, string destination, CancellationToken ct)
    {
        if (bytes.Length == 0) return false;
        try
        {
            using var input = new MemoryStream(bytes);
            var decoder = System.Windows.Media.Imaging.BitmapDecoder.Create(input,
                System.Windows.Media.Imaging.BitmapCreateOptions.PreservePixelFormat,
                System.Windows.Media.Imaging.BitmapCacheOption.OnLoad);
            if (decoder.Frames.Count == 0) return false;
            var frame = decoder.Frames[0];
            if (frame.PixelWidth < 320 || frame.PixelHeight < 180) return false;
            var encoder = new System.Windows.Media.Imaging.PngBitmapEncoder();
            encoder.Frames.Add(frame);
            using var output = new MemoryStream();
            encoder.Save(output);
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            await File.WriteAllBytesAsync(destination, output.ToArray(), ct);
            return true;
        }
        catch (Exception ex) when (ex is IOException or NotSupportedException or ArgumentException or FormatException)
        { return false; }
    }

    private sealed class ImageAssetPayload
    {
        public string DataUrl { get; set; } = "";
        public int Width { get; set; }
        public int Height { get; set; }
        public long SourceBytes { get; set; }
        public string SourceType { get; set; } = "";
    }
}
