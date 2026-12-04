using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using ZeroVideo.App.Models;

namespace ZeroVideo.App.Services;

/// <summary>
/// Optional, local-only ComfyUI bridge. Legacy ChatGPT image automation is
/// untouched and stays the default in settings. Only communicates with
/// loopback, and downloads solely from official ComfyUI / Stability AI URLs.
/// </summary>
/// <summary>Configuration or startup error that cannot be fixed by rerunning a scene.</summary>
public sealed class LocalImageSetupException(string message) : InvalidOperationException(message);

public sealed class LocalImageService
{
    public const string ComfyUiArchiveUrl =
        "https://github.com/Comfy-Org/ComfyUI/releases/latest/download/ComfyUI_windows_portable_nvidia.7z";
    public const string SdxlUrl =
        "https://huggingface.co/stabilityai/stable-diffusion-xl-base-1.0/resolve/main/sd_xl_base_1.0.safetensors";
    public const string SdxlFileName = "sd_xl_base_1.0.safetensors";
    public const string SdxlSha256 =
        "31e35c80fc4829d14f90153f4c74cd59c90b779f6afe05a74cd6120b893f7e5b";
    // A fine-tuned illustrated SDXL checkpoint. File and checksum are taken
    // from the creator's public Hugging Face model file metadata.
    public const string IllustratedFileName =
        "DreamShaperXL1.0Alpha2_fixedVae_half_00001_.safetensors";
    public const string IllustratedUrl =
        "https://huggingface.co/Lykon/DreamShaper/resolve/3bfe5f4614b38c17975e06a2094c2b99381bda7b/" +
        IllustratedFileName;
    public const string IllustratedSha256 =
        "0f1b80cfe81b9c3bde7fdcbf6898897b2811b27be1df684583c3d85cbc9b1fa4";
    // Optional FLUX.1-schnell GGUF Q4_K_S (~6.78 GB) for 8 GB GPUs.
    // All four assets have SHA-256 verified by Hugging Face LFS metadata.
    // FLUX.1-schnell is Apache-2.0; FLUX.1-dev is deliberately excluded.
    public const string QwenTurboChoice = "Qwen-Image 2.1 Turbo Q4 (Research)";
    private const string QwenRelease = "master-1169-8bd8e0c";
    private const string QwenModelFile = "Qwen-Image-2.1-Turbo-AD-Q4_K.gguf";
    private const string QwenEncoderFile = "Qwen3VL-8B-Instruct-Q4_K_M.gguf";
    private const string QwenVaeFile = "qwen_image_2.1_vae_bf16.safetensors";
    private const string QwenSigmas = "1.0,0.978453,0.95418,0.926626,0.89508,0.845148,0.704534,0.414568,0.0";
    private static string QwenRoot => Path.Combine(Root,"QwenImage21Turbo");
    private static string QwenRuntime => Path.Combine(QwenRoot,"runtime-"+QwenRelease);
    public static string QwenModelPath => Path.Combine(QwenRoot,QwenModelFile);
    private static string QwenEncoderPath => Path.Combine(QwenRoot,QwenEncoderFile);
    private static string QwenVaePath => Path.Combine(QwenRoot,QwenVaeFile);
    private static string? QwenCli => Directory.Exists(QwenRuntime)?
        Directory.EnumerateFiles(QwenRuntime,"sd-cli.exe",SearchOption.AllDirectories).FirstOrDefault():null;
    private static bool QwenAssetExists(string path,long minimum) =>
        File.Exists(path) && new FileInfo(path).Length>=minimum;
    public bool HasQwenTurbo => QwenCli is not null &&
        File.Exists(Path.Combine(QwenRuntime,".verified")) &&
        QwenAssetExists(QwenModelPath,4_000_000_000L) &&
        QwenAssetExists(QwenEncoderPath,5_000_000_000L) &&
        QwenAssetExists(QwenVaePath,600_000_000L) &&
        File.Exists(Path.Combine(QwenRoot,"LICENSE.txt"));

    public const string FluxGgufFileName="flux1-schnell-Q4_K_S.gguf";
    private const string FluxGgufUrl=
        "https://huggingface.co/city96/FLUX.1-schnell-gguf/resolve/main/"+FluxGgufFileName;
    private const string FluxGgufHash=
        "4fd16477b3a5296d0cf722c4b92a9fd7f30d09ac7495826e4465d8de9c9fd973";
    private const string FluxT5FileName="t5xxl_fp8_e4m3fn.safetensors";
    private const string FluxT5Url=
        "https://huggingface.co/comfyanonymous/flux_text_encoders/resolve/main/"+FluxT5FileName;
    private const string FluxT5Hash=
        "7d330da4816157540d6bb7838bf63a0f02f573fc48ca4d8de34bb0cbfd514f09";
    private const string FluxClipFileName="clip_l.safetensors";
    private const string FluxClipUrl=
        "https://huggingface.co/comfyanonymous/flux_text_encoders/resolve/main/"+FluxClipFileName;
    private const string FluxClipHash=
        "660c6f5b1abae9dc498ac2d21e1347d2abdb0cf6c0c0c8576cd796491d9a6cdd";
    private const string FluxVaeFileName="ae.safetensors";
    private const string FluxVaeUrl=
        "https://huggingface.co/Comfy-Org/Lumina_Image_2.0_Repackaged/resolve/main/split_files/vae/"+FluxVaeFileName;
    private const string FluxVaeHash=
        "afc8e28272cd15db3919bacdb6918ce9c1ed22e96cb12c4d5ed0fba823529e38";
    private const string GgufNodeCommit="6ea2651e7df66d7585f6ffee804b20e92fb38b8a";
    // Optional face-only PuLID-FLUX identity adapter assets. User explicitly
    // opts in. These models are separate from all FLUX image checkpoints.
    private const string PulidFile = "pulid_flux_v0.9.1.safetensors";
    private const string EvaFile = "EVA02_CLIP_L_336_psz14_s6B.pt";
    private const string PulidUrl =
        "https://huggingface.co/guozinan/PuLID/resolve/main/" + PulidFile;
    private const string EvaUrl =
        "https://huggingface.co/QuanSun/EVA-CLIP/resolve/main/" + EvaFile;
    private const string PulidSha256 =
        "92c41c3af322b02e58e1b32842e4601e08c8f16ec1fe80089dbe957df510f51d";
    private const string EvaSha256 =
        "84c3a17a228c567a155259b2245b0b59072bf7da510260a0a02ec54de6d50b05";




    public static string Root => Path.Combine(AppPaths.DataDirectory, "LocalAI");
    public static string PortableRoot => Path.Combine(Root,"ComfyUI_windows_portable");
    public static string CheckpointPath => Path.Combine(
        PortableRoot,"ComfyUI","models","checkpoints",SdxlFileName);
    public static string IllustratedCheckpointPath => Path.Combine(
        PortableRoot,"ComfyUI","models","checkpoints",IllustratedFileName);
    public static string FluxModelPath =>
        Path.Combine(PortableRoot,"ComfyUI","models","unet",FluxGgufFileName);
    public static string FluxT5Path =>
        Path.Combine(PortableRoot,"ComfyUI","models","text_encoders",FluxT5FileName);
    public static string FluxClipPath =>
        Path.Combine(PortableRoot,"ComfyUI","models","text_encoders",FluxClipFileName);
    public static string FluxVaePath =>
        Path.Combine(PortableRoot,"ComfyUI","models","vae",FluxVaeFileName);
    public static string PulidModelPath => Path.Combine(
        PortableRoot, "ComfyUI", "models", "pulid", PulidFile);
    public static string PulidEvaPath => Path.Combine(
        PortableRoot, "ComfyUI", "models", "clip", EvaFile);
    public bool HasPulidIdentityWeights =>
        File.Exists(PulidModelPath) && File.Exists(PulidEvaPath) &&
        new FileInfo(PulidModelPath).Length > 1_000_000_000 &&
        new FileInfo(PulidEvaPath).Length > 800_000_000;

    private static string GgufNodeFolder =>
        Path.Combine(PortableRoot,"ComfyUI","custom_nodes","ComfyUI-GGUF");
    public bool HasFluxSchnell =>
        File.Exists(FluxModelPath) && File.Exists(FluxT5Path) &&
        File.Exists(FluxClipPath) && File.Exists(FluxVaePath) &&
        Directory.Exists(GgufNodeFolder);

    private static readonly Uri Server = new("http://127.0.0.1:8188/");
    private static readonly HttpClient Http = new(new HttpClientHandler
    {
        AllowAutoRedirect = true, AutomaticDecompression = DecompressionMethods.All
    }) { Timeout=Timeout.InfiniteTimeSpan };
    private Process? _serverProcess;
    private string? _activePromptId;
    private readonly ConcurrentDictionary<int,Process> _activeInstallTools=new();

    /// <summary>
    /// Force-stop only work initiated by ZeroVideo. An unrelated ComfyUI
    /// server is never terminated; if we launched ComfyUI, its process tree
    /// can be stopped. A pending job is interrupted before process shutdown.
    /// </summary>
    public async Task InterruptOwnedGenerationAsync()
    {
        var active=_activePromptId;
        foreach(var child in _activeInstallTools.Values)
            try { if(!child.HasExited)child.Kill(entireProcessTree:true); }
            catch { /* The child may have already completed. */ }
        if(active is not null)
        {
            try
            {
                using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(3));
                using var request=await Http.PostAsync(new Uri(Server,"interrupt"),
                    new StringContent("{}"),timeout.Token);
            }
            catch { /* The engine may already have exited. */ }
            finally { _activePromptId=null; }
        }
        var process=_serverProcess;
        // Never kill an idle ComfyUI instance simply because a TikTok or
        // ChatGPT job was force-stopped. Only a managed active image prompt
        // justifies terminating the engine.
        if(active is not null && process is not null)
        {
            try { if(!process.HasExited)process.Kill(entireProcessTree:true); }
            catch(InvalidOperationException) { }
            catch(System.ComponentModel.Win32Exception) { }
            _serverProcess=null;
        }
    }

    static LocalImageService()
    {
        Http.DefaultRequestHeaders.UserAgent.ParseAdd("ZeroVideo-LocalAI/1.0");
    }

    private static async Task DownloadAsync(string url, string destination,
        string? expectedSha,Action<string>? log,CancellationToken ct)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        var partial=destination+".partial";
        var resume=File.Exists(partial)?new FileInfo(partial).Length:0;
        using var req=new HttpRequestMessage(HttpMethod.Get,url);
        if(resume>0)req.Headers.Range=new RangeHeaderValue(resume,null);
        using var response=await Http.SendAsync(req,
            HttpCompletionOption.ResponseHeadersRead,ct);
        response.EnsureSuccessStatusCode();
        var appending=resume>0&&response.StatusCode==HttpStatusCode.PartialContent &&
            response.Content.Headers.ContentRange?.From==resume;
        if(!appending)resume=0;
        var total=response.Content.Headers.ContentLength.GetValueOrDefault()+resume;
        await using(var input=await response.Content.ReadAsStreamAsync(ct))
        await using(var output=new FileStream(partial,appending?
            FileMode.Append:FileMode.Create,FileAccess.Write,FileShare.None,1024*1024,true))
        {
            var buffer=new byte[1024*1024];long done=resume,logged=done;
            while(true)
            {
                var read=await input.ReadAsync(buffer,ct);
                if(read==0)break;
                await output.WriteAsync(buffer.AsMemory(0,read),ct);
                done+=read;
                if(done-logged>=200L*1024*1024)
                {
                    logged=done;
                    log?.Invoke($"Downloaded {done/1073741824.0:N2} GB"+
                        (total>0?$" / {total/1073741824.0:N2} GB":""));
                }
            }
            await output.FlushAsync(ct);
        }
        if(total>0&&new FileInfo(partial).Length!=total)
            throw new IOException("Incomplete download. Click Install Everything to resume.");
        if(expectedSha is not null)
        {
            log?.Invoke("Verifying SHA-256 for "+Path.GetFileName(destination));
            await using var stream=File.OpenRead(partial);
            var sha=Convert.ToHexString(await SHA256.HashDataAsync(stream,ct));
            if(!sha.Equals(expectedSha,StringComparison.OrdinalIgnoreCase))
            {
                File.Delete(partial);
                throw new InvalidDataException("Model SHA-256 mismatch. Download rejected.");
            }
        }
        File.Move(partial,destination,true);
    }

    private static string? FindArchiveExtractor()
    {
        // Recent Windows tar.exe includes libarchive and handles .7z; do not
        // require a Python or third-party archiver installation.
        var windows=Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        var tar=Path.Combine(windows,"System32","tar.exe");
        if(File.Exists(tar))return tar;
        return new[]{Path.Combine(Environment.GetFolderPath(
                Environment.SpecialFolder.ProgramFiles),"7-Zip","7z.exe"),
            Path.Combine(Environment.GetFolderPath(
                Environment.SpecialFolder.ProgramFilesX86),"7-Zip","7z.exe")}
            .FirstOrDefault(File.Exists);
    }

    private async Task<string> RunToolAsync(string program,
        IEnumerable<string> arguments,string workingDirectory,CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        using var process=new Process();
        process.StartInfo=new ProcessStartInfo(program)
        {
            WorkingDirectory=workingDirectory,
            UseShellExecute=false,CreateNoWindow=true,
            RedirectStandardError=true,RedirectStandardOutput=true
        };
        foreach(var arg in arguments)process.StartInfo.ArgumentList.Add(arg);
        if(!process.Start())throw new IOException("Could not start "+program);
        _activeInstallTools[process.Id]=process;
        using var registration=ct.Register(()=>
        {
            try { if(!process.HasExited)process.Kill(entireProcessTree:true); }
            catch { }
        });
        try
        {
            var stdout=process.StandardOutput.ReadToEndAsync(ct);
            var stderr=process.StandardError.ReadToEndAsync(ct);
            await process.WaitForExitAsync(ct);
            var (o,e)=(await stdout,await stderr);
            if(process.ExitCode!=0)
                throw new IOException(Path.GetFileName(program)+" exited "+process.ExitCode+
                    ": "+e[..Math.Min(700,e.Length)]);
            return o;
        }
        finally
        {
            _activeInstallTools.TryRemove(process.Id,out _);
            if(ct.IsCancellationRequested)
                try { if(!process.HasExited)process.Kill(entireProcessTree:true); }
                catch { }
        }
    }

    private static string PortablePython =>
        new[]{Path.Combine(PortableRoot,"python_embeded","python.exe"),
            Path.Combine(PortableRoot,"python_embedded","python.exe")}
            .FirstOrDefault(File.Exists)??"";

    public bool HasComfyUi =>
        File.Exists(Path.Combine(PortableRoot,"ComfyUI","main.py")) &&
        PortablePython.Length>0;
    public bool HasCheckpoint => File.Exists(CheckpointPath) &&
        new FileInfo(CheckpointPath).Length>6_000_000_000;
    public bool HasIllustratedCheckpoint =>
        File.Exists(IllustratedCheckpointPath) &&
        new FileInfo(IllustratedCheckpointPath).Length>6_000_000_000;

    public async Task InstallIllustratedCheckpointAsync(Action<string>? log,CancellationToken ct)
    {
        if(!HasComfyUi)
            throw new InvalidOperationException(
                "ComfyUI is not installed. Use Install Everything first.");
        Directory.CreateDirectory(Path.GetDirectoryName(IllustratedCheckpointPath)!);
        if(!HasIllustratedCheckpoint)
        {
            var drive=new DriveInfo(Path.GetPathRoot(IllustratedCheckpointPath)!);
            if(drive.AvailableFreeSpace<8L*1024*1024*1024)
                throw new IOException("Need at least 8 GB available for DreamShaper XL.");
            log?.Invoke("Downloading creator-published DreamShaper XL illustrated checkpoint (6.94 GB).");
            await DownloadAsync(IllustratedUrl,IllustratedCheckpointPath,
                IllustratedSha256,log,ct);
        }
        else
        {
            log?.Invoke("Verifying already downloaded DreamShaper XL image model...");
            await using var stream=File.OpenRead(IllustratedCheckpointPath);
            var actual=Convert.ToHexString(await SHA256.HashDataAsync(stream,ct));
            if(!actual.Equals(IllustratedSha256,StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException(
                    "Existing DreamShaper XL checksum mismatch. Do not use the model. " +
                    "Remove the invalid checkpoint from the local model folder before reinstalling.");
        }
        log?.Invoke("DreamShaper XL verified and ready in ComfyUI/checkpoints.");
    }


    private static async Task EnsureVerifiedModelAsync(
        string url,string path,string expectedSha,Action<string>? log,CancellationToken ct)
    {
        if(File.Exists(path))
        {
            await using var existing=File.OpenRead(path);
            var digest=Convert.ToHexString(await SHA256.HashDataAsync(existing,ct));
            if(!digest.Equals(expectedSha,StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Existing model checksum does not match published SHA-256: "+
                    Path.GetFileName(path)+". Please move the invalid file away before retrying.");
            log?.Invoke("Verified existing file: "+Path.GetFileName(path));
            return;
        }
        await DownloadAsync(url,path,expectedSha,log,ct);
    }

    private async Task InstallGgufNodesAsync(Action<string>? log,CancellationToken ct)
    {
        if(Directory.Exists(GgufNodeFolder))
        {
            log?.Invoke("ComfyUI-GGUF files already present. "+
                "The Repair button verifies Python dependencies and the live node registry.");
            return;
        }
        var uri="https://github.com/city96/ComfyUI-GGUF/archive/"+GgufNodeCommit+".zip";
        var zipPath=Path.Combine(Root,"ComfyUI-GGUF-"+GgufNodeCommit+".zip");
        if(!File.Exists(zipPath))
            await DownloadAsync(uri,zipPath,null,log,ct);
        var temporary=GgufNodeFolder+".installing";
        if(Directory.Exists(temporary))Directory.Delete(temporary,true);
        Directory.CreateDirectory(temporary);
        try
        {
            using var archive=ZipFile.OpenRead(zipPath);
            var expectedRoot="ComfyUI-GGUF-"+GgufNodeCommit;
            var extractionRoot=Path.GetFullPath(temporary)
                .TrimEnd(Path.DirectorySeparatorChar,Path.AltDirectorySeparatorChar)+
                Path.DirectorySeparatorChar;
            foreach(var entry in archive.Entries)
            {
                ct.ThrowIfCancellationRequested();
                var archiveName=entry.FullName.Replace('\\','/');
                // GitHub ZIPs contain a harmless top-level directory entry:
                // "ComfyUI-GGUF-<commit>/". It resolves to the extraction
                // root itself, so skip it instead of calling it a traversal.
                if(archiveName.Equals(expectedRoot+"/",StringComparison.OrdinalIgnoreCase))
                    continue;
                var prefix=expectedRoot+"/";
                if(!archiveName.StartsWith(prefix,StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("Unexpected ComfyUI-GGUF archive root.");
                var relative=archiveName[prefix.Length..];
                if(relative.Length==0)continue;
                var segments=relative.Split('/',StringSplitOptions.RemoveEmptyEntries);
                if(relative.StartsWith('/') ||
                   segments.Any(x=>x=="."||x==".."||x.Contains(':')) ||
                   segments.Length==0)
                    throw new InvalidDataException("Unsafe ComfyUI node archive path.");
                var finalPath=Path.GetFullPath(Path.Combine(temporary,
                    Path.Combine(segments)));
                if(!finalPath.StartsWith(extractionRoot,StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("ComfyUI node ZIP path escaped its install folder.");
                if(archiveName.EndsWith('/'))
                {
                    Directory.CreateDirectory(finalPath);
                    continue;
                }
                Directory.CreateDirectory(Path.GetDirectoryName(finalPath)!);
                entry.ExtractToFile(finalPath,true);
            }
            var required=Path.Combine(temporary,"requirements.txt");
            if(!File.Exists(required))
                throw new InvalidDataException("ComfyUI-GGUF installer lacks requirements.txt.");
            log?.Invoke("Installing the GGUF Python dependency in ComfyUI's bundled Python...");
            await RunToolAsync(PortablePython,
                new[]{"-s","-m","pip","install","--disable-pip-version-check","-r",required},
                PortableRoot,ct);
            Directory.Move(temporary,GgufNodeFolder);
            log?.Invoke("ComfyUI-GGUF nodes installed. Restart ComfyUI to load them.");
        }
        catch
        {
            try{if(Directory.Exists(temporary))Directory.Delete(temporary,true);}catch{}
            throw;
        }
    }

    /// <summary>
    /// Download only the two verified official identity models. The optional
    /// ComfyUI_PuLID_Flux_ll extension/FaceNet dependencies are installed
    /// separately and validated before any identity rendering starts.
    /// </summary>
    public async Task InstallPulidIdentityAssetsAsync(
        Action<string>? log, CancellationToken ct)
    {
        if (!HasComfyUi)
            throw new InvalidOperationException(
                "Install the local ComfyUI engine before PuLID assets.");
        log?.Invoke("Downloading PuLID-FLUX (~1.14 GB) and EVA-CLIP (~856 MB). " +
            "These verified identity weights are optional. FLUX/SDXL remain untouched.");
        await EnsureVerifiedModelAsync(PulidUrl, PulidModelPath,
            PulidSha256, log, ct);
        await EnsureVerifiedModelAsync(EvaUrl, PulidEvaPath,
            EvaSha256, log, ct);
        log?.Invoke("PuLID identity model files verified. Install the compatible " +
            "ComfyUI_PuLID_Flux_ll custom nodes and FaceNet dependencies, " +
            "restart ComfyUI, then click Test Identity Adapter. " +
            "Do not install insightface research-only pretrained face models.");
    }

    public async Task TestPulidIdentityAdapterAsync(
        Action<string>? log, CancellationToken ct)
    {
        if (!HasPulidIdentityWeights)
            throw new LocalImageSetupException(
                "PuLID model files are missing. Click Download Identity Models (~2 GB).");
        if (!HasFluxSchnell)
            throw new LocalImageSetupException(
                "FLUX.1-schnell Q4 is not installed; set up FLUX under Local Images first.");
        if (!await IsOnlineAsync(ct))
            throw new LocalImageSetupException(
                "ComfyUI is not running. Start or restart the local image engine.");
        if (PuLidSetupService.NeedsComfyFluxCompatibilityRepair())
            throw new LocalImageSetupException(
                "PuLID is installed but its old FLUX forward_orig wrapper is " +
                "incompatible with the current ComfyUI timestep_zero_index API. " +
                "Click Identity Studio > Install & Set Up PuLID-FLUX again " +
                "(existing models are reused), then restart ComfyUI.");
        foreach (var node in new[] {
            "PulidFluxModelLoader", "PulidFluxEvaClipLoader",
            "PulidFluxFaceNetLoader", "ApplyPulidFlux"})
        {
            using var response = await Http.GetAsync(
                new Uri(Server, "object_info/" + node), ct);
            if (!response.IsSuccessStatusCode)
                throw new LocalImageSetupException(
                    "ComfyUI cannot query " + node + ". Install " +
                    "lldacing/ComfyUI_PuLID_Flux_ll with its dependencies " +
                    "through ComfyUI Manager, then restart ComfyUI.");
            using var json = JsonDocument.Parse(
                await response.Content.ReadAsStringAsync(ct));
            if (!json.RootElement.TryGetProperty(node, out _))
                throw new LocalImageSetupException(
                    "ComfyUI is missing node " + node + ". " +
                    "Use the lldacing PuLID-FLUX extension with FaceNet support. " +
                    "Reload the ComfyUI Python server after installing it. " +
                    "Existing FLUX images remain unaffected.");
        }
        log?.Invoke("PuLID face identity nodes and model files are present. " +
            "FLUX.1-schnell Q4 compatibility and 8 GB GPU memory are experimental; " +
            "actual identity synthesis is not guaranteed.");
    }

    // Qwen uses its own pinned CUDA runtime. No ComfyUI or FLUX dependencies
    // are updated, overwritten or removed by this optional installer.
    public async Task InstallQwenTurboAsync(Action<string>? log,CancellationToken ct)
    {
        if(!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("Qwen Turbo installer requires Windows x64 NVIDIA.");
        Directory.CreateDirectory(QwenRoot);
        // Count existing and partial model bytes toward the required disk budget.
        // Do not demand another full 15 GB just to resume a late-stage download.
        static long SavedBytes(string path) => File.Exists(path)?new FileInfo(path).Length:
            File.Exists(path+".partial")?new FileInfo(path+".partial").Length:0;
        var remaining=Math.Max(0,4_300_000_000L-SavedBytes(QwenModelPath))+
            Math.Max(0,5_030_000_000L-SavedBytes(QwenEncoderPath))+
            Math.Max(0,680_000_000L-SavedBytes(QwenVaePath))+
            (QwenCli is null?4L*1024*1024*1024:256L*1024*1024);
        if(!HasQwenTurbo && new DriveInfo(Path.GetPathRoot(QwenRoot)!).AvailableFreeSpace < remaining)
            throw new IOException("Not enough disk space for the remaining Qwen model/runtime downloads.");
        if(QwenCli is null || !File.Exists(Path.Combine(QwenRuntime,".verified")))
        {
            var stage=QwenRuntime+".installing";
            if(Directory.Exists(stage))Directory.Delete(stage,true);
            Directory.CreateDirectory(stage);
            try
            {
                // Verify the official release asset digests before extracting code.
                using var response=await Http.GetAsync(
                    "https://api.github.com/repos/leejet/stable-diffusion.cpp/releases/tags/"+QwenRelease,ct);
                response.EnsureSuccessStatusCode();
                using var release=JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
                foreach(var name in new[]{"sd-master-8bd8e0c-bin-win-cuda12-x64.zip",
                    "cudart-sd-bin-win-cu12-x64.zip"})
                {
                    var asset=release.RootElement.GetProperty("assets").EnumerateArray()
                        .FirstOrDefault(a=>a.GetProperty("name").GetString()==name);
                    if(asset.ValueKind!=JsonValueKind.Object ||
                       !asset.TryGetProperty("digest",out var d) ||
                       d.GetString() is not string digest ||
                       !digest.StartsWith("sha256:",StringComparison.OrdinalIgnoreCase) ||
                       digest.Length!=71)
                        throw new LocalImageSetupException("Official SHA-256 is unavailable for "+name+". Installation stopped.");
                    var zip=Path.Combine(QwenRoot,name);
                    log?.Invoke("Downloading isolated Qwen CUDA runtime: "+name);
                    await EnsureVerifiedModelAsync(
                        "https://github.com/leejet/stable-diffusion.cpp/releases/download/"+QwenRelease+"/"+name,
                        zip,digest[7..],log,ct);
                    // .NET ZipFile rejects paths outside the destination.
                    ZipFile.ExtractToDirectory(zip,stage,overwriteFiles:true);
                    ct.ThrowIfCancellationRequested();
                }
                var cli=Directory.EnumerateFiles(stage,"sd-cli.exe",SearchOption.AllDirectories)
                    .FirstOrDefault()??throw new IOException("Qwen CUDA archive did not contain sd-cli.exe.");
                var cliDir=Path.GetDirectoryName(cli)!;
                foreach(var dll in Directory.EnumerateFiles(stage,"*.dll",SearchOption.AllDirectories).ToArray())
                {
                    var target=Path.Combine(cliDir,Path.GetFileName(dll));
                    if(!File.Exists(target))File.Copy(dll,target);
                }
                var help=await RunToolAsync(cli,new[]{"--help"},cliDir,ct);
                if(!help.Contains("--sigmas",StringComparison.Ordinal) ||
                   !help.Contains("--llm",StringComparison.Ordinal))
                    throw new LocalImageSetupException("Qwen runtime lacks required Turbo sampling options.");
                await File.WriteAllTextAsync(Path.Combine(stage,".verified"),QwenRelease,ct);
                if(Directory.Exists(QwenRuntime))Directory.Delete(QwenRuntime,true);
                Directory.Move(stage,QwenRuntime);
                foreach(var name in new[]{"sd-master-8bd8e0c-bin-win-cuda12-x64.zip",
                    "cudart-sd-bin-win-cu12-x64.zip"})
                    File.Delete(Path.Combine(QwenRoot,name));
            }
            finally { if(Directory.Exists(stage))Directory.Delete(stage,true); }
        }
        log?.Invoke("Downloading Qwen-Image 2.1 Turbo Q4, encoder and VAE (~9.9 GB; SHA-256 verified).");
        await EnsureVerifiedModelAsync(
            "https://huggingface.co/AtomicChat/Qwen-Image-2.1-Turbo-GGUF/resolve/e059153/"+QwenModelFile,
            QwenModelPath,"4bb73c53cbe284bbd6d69b9fdc59539c531f0389dd2aa567663d777f8130bc59",log,ct);
        await EnsureVerifiedModelAsync(
            "https://huggingface.co/Qwen/Qwen3-VL-8B-Instruct-GGUF/resolve/00e7d63/"+QwenEncoderFile,
            QwenEncoderPath,"67d1659bfe71b89d50b45a4ad1a9e5b997e5bb16ce5da66a6a6167abd569e9e2",log,ct);
        await EnsureVerifiedModelAsync(
            "https://huggingface.co/Comfy-Org/Qwen-Image-2.1/resolve/8150226/vae/"+QwenVaeFile,
            QwenVaePath,"bb21f7473051e1ac368515dd3f2e15cd44d7a11748ee8823e1ddca3e4876b7c9",log,ct);
        await DownloadAsync("https://huggingface.co/Qwen/Qwen-Image-2.1-Turbo/resolve/main/LICENSE",
            Path.Combine(QwenRoot,"LICENSE.txt"),null,log,ct);
        await File.WriteAllTextAsync(Path.Combine(QwenRoot,"Notice.txt"),
            "Qwen is licensed under the Qwen RESEARCH LICENSE AGREEMENT, Copyright (c) 2026 Hangzhou Tongyi Laboratory Technology Co., Ltd. See LICENSE.txt. Noncommercial research/evaluation unless separately licensed.",ct);
        log?.Invoke("Qwen Turbo research model installed. FLUX and ComfyUI are unchanged.");
    }

    public async Task EnsureQwenReadyAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if(!HasQwenTurbo)
            throw new LocalImageSetupException("Qwen Turbo is not installed. Open Local Images and click Install Qwen-Image 2.1 Turbo.");
        var cli=QwenCli!;
        await RunToolAsync(cli,new[]{"--help"},Path.GetDirectoryName(cli)!,ct);
    }

    // Pure argument construction, also exercised by the Windows offline smoke test.
    public static string[] BuildQwenTurboArguments(string prompt,long seed,bool portrait,string output)
    {
        var working=LocalImageResolutionService.ResolveOutput(portrait,LocalImageResolutionService.Fast);
        var boundedSeed=seed & 0x7fffffffL;
        return new[]{"--diffusion-model",QwenModelPath,"--llm",QwenEncoderPath,
            "--vae",QwenVaePath,"-p",prompt,"--steps","8","--cfg-scale","1.0",
            "--sampling-method","euler","--sigmas",QwenSigmas,
            "-W",working.Width.ToString(),"-H",working.Height.ToString(),
            "-s",(boundedSeed==0?1:boundedSeed).ToString(),
            "--backend","diffusion=cuda0,te=cpu,vae=cpu",
            "--offload-to-cpu","--auto-fit","on","--max-vram","cuda0=5",
            "--flash-attn","off,diffusion=on","--vae-tiling","-o",output};
    }

    private async Task GenerateQwenAsync(string prompt,long seed,bool portrait,
        string destination,ZeroVideoSettings settings,Action<string>? log,CancellationToken ct)
    {
        if(!HasQwenTurbo)
            throw new LocalImageSetupException("Qwen Turbo is not installed. Use its one-click installer in Local Images.");
        var cli=QwenCli!;
        // Release only an idle engine owned by ZeroVideo to make room on 6 GB GPUs.
        if(_activePromptId is not null)
            throw new LocalImageSetupException("Wait for the active ComfyUI image to finish before switching models.");
        if(_serverProcess is { HasExited:false } owned)
        {
            owned.Kill(entireProcessTree:true);
            await owned.WaitForExitAsync(ct);
            _serverProcess=null;
        }
        if(await IsOnlineAsync(ct))
            log?.Invoke("An external ComfyUI is running. Close it if Qwen runs out of GPU memory; ZeroVideo will not stop it.");
        var working=LocalImageResolutionService.ResolveOutput(portrait,LocalImageResolutionService.Fast);
        var output=LocalImageResolutionService.ResolveOutput(portrait,settings.LocalImageResolutionPreset);
        if(output!=working && (string.IsNullOrWhiteSpace(settings.FfmpegPath)||!File.Exists(settings.FfmpegPath)))
            throw new LocalImageSetupException("Qwen's 6 GB profile needs FFmpeg for larger output sizes; select Fast or configure FFmpeg.");
        var folder=Path.GetDirectoryName(Path.GetFullPath(destination))!;
        Directory.CreateDirectory(folder);
        var temporary=Path.Combine(folder,".qwen-"+Guid.NewGuid().ToString("N")+".png");
        var scaled=temporary+".scaled.png";
        try
        {
            log?.Invoke("Qwen Turbo Q4: 8-step fixed schedule, 6 GB GPU profile, CPU text encoder/VAE, "+working+".");
            var args=BuildQwenTurboArguments(prompt,seed,portrait,temporary);
            await RunToolAsync(cli,args,Path.GetDirectoryName(cli)!,ct);
            await VerifyPngDimensionsAsync(temporary,working,ct);
            if(output!=working)
            {
                await RunToolAsync(settings.FfmpegPath,new[]{"-y","-nostdin","-hide_banner","-loglevel","error",
                    "-i",temporary,"-frames:v","1","-vf",$"scale={output.Width}:{output.Height}:flags=lanczos,setsar=1",
                    "-pix_fmt","rgb24","-f","image2","-update","1",scaled},folder,ct);
                await VerifyPngDimensionsAsync(scaled,output,ct);
                File.Move(scaled,destination,true);
            }
            else File.Move(temporary,destination,true);
            log?.Invoke("Qwen local image saved at "+output+": "+destination);
        }
        finally
        {
            if(File.Exists(temporary))File.Delete(temporary);
            if(File.Exists(scaled))File.Delete(scaled);
        }
    }

    public async Task InstallFluxSchnellAsync(Action<string>? log,CancellationToken ct)
    {
        if(!HasComfyUi)
            throw new InvalidOperationException(
                "Install the ComfyUI NVIDIA portable runtime first using Install Everything.");
        var drive=new DriveInfo(Path.GetPathRoot(Path.GetFullPath(Root))!);
        if(drive.AvailableFreeSpace<14L*1024*1024*1024&&!HasFluxSchnell)
            throw new IOException("Need approximately 14 GB of free space for quantized FLUX, "+
                "its text encoders and VAE. Existing SDXL/DreamShaper files are kept.");
        await InstallGgufNodesAsync(log,ct);
        log?.Invoke("Downloading FLUX.1-schnell Q4_K_S and required encoders. "+
            "All downloads resume after interruptions and are SHA-256 verified.");
        await EnsureVerifiedModelAsync(FluxGgufUrl,FluxModelPath,FluxGgufHash,log,ct);
        await EnsureVerifiedModelAsync(FluxT5Url,FluxT5Path,FluxT5Hash,log,ct);
        await EnsureVerifiedModelAsync(FluxClipUrl,FluxClipPath,FluxClipHash,log,ct);
        await EnsureVerifiedModelAsync(FluxVaeUrl,FluxVaePath,FluxVaeHash,log,ct);
        log?.Invoke("FLUX.1-schnell Q4 and its three supporting model files verified. "+
            "Restart any running ComfyUI instance to load the new GGUF nodes. "+
            "On 8 GB GPUs, CPU/RAM offloading can still make generation slow.");
    }

    public async Task InstallEverythingAsync(Action<string>? log,CancellationToken ct)
    {
        if(!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("Windows NVIDIA portable installer only.");
        Directory.CreateDirectory(Root);
        var drive=new DriveInfo(Path.GetPathRoot(Path.GetFullPath(Root))!);
        // Archive + extracted portable Python/PyTorch + 7GB checkpoint.
        if(!HasComfyUi && drive.AvailableFreeSpace<18L*1024*1024*1024)
            throw new IOException("The first installation needs at least 18 GB free on "+
                drive.Name+". Free space or move LocalAppData to a larger drive.");
        if(!HasComfyUi)
        {
            var archiver=FindArchiveExtractor() ??
                throw new IOException("Windows tar/7-Zip was not found. Update Windows or install 7-Zip.");
            var archive=Path.Combine(Root,"ComfyUI_windows_portable_nvidia.7z");
            if(!File.Exists(archive))
            {
                log?.Invoke("Downloading official ComfyUI NVIDIA portable package. Large download; partial data is resumable.");
                await DownloadAsync(ComfyUiArchiveUrl,archive,null,log,ct);
            }
            log?.Invoke("Checking archive paths before extraction...");
            var is7Zip=Path.GetFileName(archiver).Equals("7z.exe",StringComparison.OrdinalIgnoreCase);
            var list=await RunToolAsync(archiver,
                is7Zip?new[]{"l","-slt",archive}:new[]{"-tf",archive},Root,ct);
            if(!is7Zip)
            {
                foreach(var line in list.Split('\n',StringSplitOptions.RemoveEmptyEntries))
                {
                    var entry=line.Trim().Replace('\\','/');
                    if(entry.StartsWith('/')||entry.Contains("../",StringComparison.Ordinal)||
                       entry.Contains(":/",StringComparison.Ordinal) ||
                       entry.StartsWith("..",StringComparison.Ordinal))
                        throw new InvalidDataException("Unsafe path in downloaded ComfyUI archive.");
                }
            }
            var extract=Path.Combine(Root,"ComfyUI_extract");
            if(Directory.Exists(extract))Directory.Delete(extract,true);
            Directory.CreateDirectory(extract);
            log?.Invoke("Extracting ComfyUI and bundled CUDA/Python files...");
            await RunToolAsync(archiver,is7Zip?
                new[]{"x","-y","-o"+extract,archive}:
                new[]{"-xf",archive,"-C",extract},Root,ct);
            var candidate=Directory.EnumerateFiles(extract,"main.py",
                SearchOption.AllDirectories)
                .Select(x=>Directory.GetParent(Path.GetDirectoryName(x)!)?.FullName)
                .FirstOrDefault(folder=>folder is not null&&
                    (File.Exists(Path.Combine(folder,"python_embeded","python.exe")) ||
                     File.Exists(Path.Combine(folder,"python_embedded","python.exe"))));
            if(candidate is null)
                throw new InvalidDataException("Downloaded ComfyUI portable package has an unknown layout.");
            if(Directory.Exists(PortableRoot))
                throw new IOException("Existing ComfyUI folder found but incomplete. Back it up before retrying.");
            Directory.Move(candidate,PortableRoot);
            // Only discard downloads after successful extraction.
            try{File.Delete(archive);}catch{}
            try{Directory.Delete(extract,true);}catch{}
            log?.Invoke("ComfyUI NVIDIA portable installed in "+PortableRoot);
        }
        else log?.Invoke("ComfyUI already installed; reusing it.");
        if(!HasCheckpoint)
        {
            var modelsDir=Path.GetDirectoryName(CheckpointPath)!;
            Directory.CreateDirectory(modelsDir);
            var driveModel=new DriveInfo(Path.GetPathRoot(CheckpointPath)!);
            if(driveModel.AvailableFreeSpace<8L*1024*1024*1024)
                throw new IOException("Need at least 8 GB free for the SDXL checkpoint.");
            log?.Invoke("Downloading official Stability AI SDXL base model (6.94 GB), resumable...");
            await DownloadAsync(SdxlUrl,CheckpointPath,SdxlSha256,log,ct);
        }
        else
        {
            log?.Invoke("SDXL checkpoint found; validating existing model checksum...");
            await using var stream=File.OpenRead(CheckpointPath);
            var hash=Convert.ToHexString(await SHA256.HashDataAsync(stream,ct));
            if(!hash.Equals(SdxlSha256,StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Installed SDXL model checksum differs from official SHA-256.");
        }
        log?.Invoke("Local image engine fully installed. No additional Python, CUDA or model downloads needed.");
    }

    /// <summary>
    /// ComfyUI being online does NOT mean an optional GGUF custom node loaded.
    /// Query the live node registry before submitting any FLUX workflow.
    /// </summary>
    public async Task<bool> IsGgufLoaderRegisteredAsync(CancellationToken ct)
    {
        try
        {
            using var timeout=CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(7));
            using var response=await Http.GetAsync(
                new Uri(Server,"object_info/UnetLoaderGGUF"),timeout.Token);
            if(!response.IsSuccessStatusCode)return false;
            using var doc=JsonDocument.Parse(
                await response.Content.ReadAsStringAsync(timeout.Token));
            return doc.RootElement.ValueKind==JsonValueKind.Object &&
                doc.RootElement.TryGetProperty("UnetLoaderGGUF",out var definition) &&
                definition.ValueKind==JsonValueKind.Object;
        }
        catch(OperationCanceledException) when(!ct.IsCancellationRequested){return false;}
        catch(HttpRequestException){return false;}
        catch(JsonException){return false;}
    }

    public async Task EnsureFluxLoaderReadyAsync(
        Action<string>? log,CancellationToken ct)
    {
        if(!HasFluxSchnell)
            throw new LocalImageSetupException(
                "FLUX model files or ComfyUI-GGUF extension are incomplete. " +
                "Open Local Images and click Install FLUX.1-schnell Q4 again.");
        if(!await IsOnlineAsync(ct))
            await StartAsync(log,ct);
        if(!await IsGgufLoaderRegisteredAsync(ct))
            throw new LocalImageSetupException(
                "ComfyUI is running but does not recognize UnetLoaderGGUF. " +
                "Go to Local Images > Repair FLUX GGUF Nodes. " +
                "If ComfyUI was started outside ZeroVideo, close that ComfyUI " +
                "server first, then start it again after repair. " +
                "ZeroVideo will not retry this same invalid workflow.");
    }

    public async Task RepairGgufNodesAsync(Action<string>? log,CancellationToken ct)
    {
        if(!HasComfyUi)
            throw new LocalImageSetupException(
                "Install ComfyUI using Install Everything before repairing GGUF.");
        log?.Invoke("Checking ComfyUI-GGUF custom node files and Python module...");
        await InstallGgufNodesAsync(log,ct);
        var init=Path.Combine(GgufNodeFolder,"__init__.py");
        var nodes=Path.Combine(GgufNodeFolder,"nodes.py");
        var requirements=Path.Combine(GgufNodeFolder,"requirements.txt");
        if(!File.Exists(init)||!File.Exists(nodes)||!File.Exists(requirements))
            throw new LocalImageSetupException(
                "ComfyUI-GGUF folder exists but is incomplete. " +
                "Preserve the folder and repair its contents manually before retrying.");
        try
        {
            await RunToolAsync(PortablePython,
                new[]{"-s","-c","import gguf; print('GGUF Python module OK')"},
                PortableRoot,ct);
            log?.Invoke("GGUF Python dependency loads successfully.");
        }
        catch(OperationCanceledException){throw;}
        catch(Exception ex)
        {
            log?.Invoke("GGUF Python import failed ("+ex.Message+
                "). Reinstalling the extension's required Python dependencies...");
            await RunToolAsync(PortablePython,
                new[]{"-s","-m","pip","install","--disable-pip-version-check",
                      "-r",requirements},PortableRoot,ct);
            // Fail visibly if pip reported success but the module still cannot import.
            await RunToolAsync(PortablePython,
                new[]{"-s","-c","import gguf; print('GGUF Python module OK')"},
                PortableRoot,ct);
        }
        // If we own the running server, restart it. A ComfyUI instance
        // launched by another process may have active work: never kill it.
        if(await IsOnlineAsync(ct))
        {
            if(_serverProcess is not null && !_serverProcess.HasExited)
            {
                log?.Invoke("Restarting ZeroVideo-owned ComfyUI so the custom "+
                    "GGUF node can register...");
                await RestartOwnedServerAsync(log,ct);
            }
            else
            {
                if(await IsGgufLoaderRegisteredAsync(ct))
                {
                    log?.Invoke("GGUF node is already registered by the running ComfyUI server.");
                    return;
                }
                throw new LocalImageSetupException(
                    "GGUF dependency and files are installed, but an already " +
                    "running ComfyUI server on 127.0.0.1:8188 has not loaded " +
                    "the node. Close that external ComfyUI server manually, " +
                    "then click Start Local Engine in ZeroVideo. Do not delete " +
                    "models or re-download anything.");
            }
        }
        else
            await StartAsync(log,ct);

        if(!await IsGgufLoaderRegisteredAsync(ct))
            throw new LocalImageSetupException(
                "ComfyUI restarted but UnetLoaderGGUF is still not registered. " +
                "The extension may have failed to import or your ComfyUI version " +
                "may be incompatible. Check ComfyUI startup logs for the " +
                "ComfyUI-GGUF import traceback; do not retry scene generation yet.");

        log?.Invoke("GGUF loader verified in ComfyUI's live node registry. "+
            "FLUX is ready for a test image.");
    }

    public async Task<bool> IsOnlineAsync(CancellationToken ct)
    {
        try
        {
            using var timeout=CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(4));
            using var resp=await Http.GetAsync(new Uri(Server,"system_stats"),timeout.Token);
            return resp.IsSuccessStatusCode;
        }
        catch(OperationCanceledException) when(!ct.IsCancellationRequested){return false;}
        catch(HttpRequestException){return false;}
    }

    /// <summary>
    /// Restart the dedicated ComfyUI for LivePortrait. A previous ZeroVideo
    /// session can leave its Python server on :8188 after _serverProcess is
    /// lost. Reclaim only a verified instance using our exact embedded
    /// Python, running ComfyUI/main.py and owning the port, and only after
    /// user confirmation. Never kill all python.exe processes.
    /// </summary>
    public async Task<string> RestartForLivePortraitAsync(
        Action<string>? log, Func<string,bool> confirmOldInstance,
        CancellationToken ct)
    {
        if (_serverProcess is { HasExited: false })
        {
            log?.Invoke("Restarting the ComfyUI Python process owned by this ZeroVideo session...");
            await RestartOwnedServerAsync(log,ct);
            return "Restarted ZeroVideo-owned ComfyUI at http://127.0.0.1:8188.";
        }

        if (!await IsOnlineAsync(ct))
        {
            log?.Invoke("ComfyUI is offline; starting a new local instance...");
            await StartAsync(log,ct);
            return "Started new ZeroVideo ComfyUI at http://127.0.0.1:8188.";
        }

        var pid = await FindStaleOwnedComfyUiOnPortAsync(ct);
        if (pid is null)
            throw new InvalidOperationException(
                "ComfyUI is already responding at 127.0.0.1:8188, but it is not " +
                "a verifiable ZeroVideo-managed Python instance. The restart " +
                "button will not terminate unrelated Python processes. Close " +
                "that ComfyUI server using its own window/Task Manager, then " +
                "click Start / Restart ComfyUI again.");

        var warning =
            "An older ZeroVideo ComfyUI process (PID " + pid.Value +
            ") is still listening on port 8188. ZeroVideo can safely " +
            "restart this specific Python instance to reload LivePortrait nodes." +
            Environment.NewLine + Environment.NewLine +
            "Running ComfyUI generations in that process will be interrupted. " +
            "Other Python processes and OmniVoice will remain untouched." +
            Environment.NewLine + Environment.NewLine +
            "Restart this ZeroVideo ComfyUI process?";
        if (!confirmOldInstance(warning))
        {
            log?.Invoke("ComfyUI restart canceled; no Python process was stopped.");
            return "Restart canceled; existing ComfyUI was not changed.";
        }

        // Reconfirm ownership immediately before termination, protecting
        // against stale PIDs and unrelated processes taking over the port.
        if (await FindStaleOwnedComfyUiOnPortAsync(ct) != pid)
            throw new IOException(
                "The ComfyUI process changed during confirmation. Nothing was " +
                "terminated. Click Restart again to inspect the current process.");

        using (var oldProcess = Process.GetProcessById(pid.Value))
        {
            log?.Invoke("Stopping only verified stale ZeroVideo ComfyUI PID " +
                pid.Value + "...");
            if (!oldProcess.HasExited)
            {
                oldProcess.Kill(entireProcessTree:true);
                await oldProcess.WaitForExitAsync(ct);
            }
        }
        // The old port can remain bound briefly while its child processes exit.
        for (var i=0; i<15 && await IsOnlineAsync(ct); i++)
            await Task.Delay(500,ct);
        if (await IsOnlineAsync(ct))
            throw new IOException(
                "Port 8188 is still occupied after stopping the old ZeroVideo " +
                "process. ZeroVideo will not start another GPU-heavy server. " +
                "Inspect the ComfyUI process in Task Manager.");

        await StartAsync(log,ct);
        return "Restarted the older ZeroVideo ComfyUI process at " +
               "http://127.0.0.1:8188. LivePortrait nodes can now reload.";
    }

    private async Task<int?> FindStaleOwnedComfyUiOnPortAsync(CancellationToken ct)
    {
        // Built-in Windows commands identify the TCP LISTENING owner
        // *and* the executable/command line; no extra NuGet dependencies.
        // EncodedCommand avoids quoting user-supplied paths in the shell.
        const string script =
            "$owners = @(Get-NetTCPConnection -State Listen -LocalPort 8188 " +
            "-ErrorAction SilentlyContinue | " +
            "Select-Object -ExpandProperty OwningProcess -Unique); " +
            "if($owners.Count -gt 0) { " +
            "Get-CimInstance Win32_Process -Filter \"Name = 'python.exe'\" | " +
            "Where-Object { $owners -contains $_.ProcessId } | " +
            "Select-Object ProcessId,ExecutablePath,CommandLine | " +
            "ConvertTo-Json -Compress }";
        var base64=Convert.ToBase64String(System.Text.Encoding.Unicode.GetBytes(script));
        var output=await new ProcessRunner().RunAsync("powershell.exe",
            "-NoProfile -NonInteractive -EncodedCommand " + base64, PortableRoot,ct);
        if(output.ExitCode!=0 || string.IsNullOrWhiteSpace(output.StdOut))
            return null;

        using var json=JsonDocument.Parse(output.StdOut);
        var root=json.RootElement;
        var candidates=root.ValueKind==JsonValueKind.Array
            ? root.EnumerateArray().Select(x=>x.Clone()).ToArray()
            : root.ValueKind==JsonValueKind.Object
                ? [root.Clone()]
                : [];

        foreach(var entry in candidates)
        {
            if(!entry.TryGetProperty("ProcessId",out var pidField) ||
               !pidField.TryGetInt32(out var pid) || pid<1 ||
               !entry.TryGetProperty("ExecutablePath",out var exeField) ||
               !entry.TryGetProperty("CommandLine",out var cmdField))
                continue;
            var exe=exeField.GetString();
            var cmd=cmdField.GetString()??"";
            if(string.IsNullOrWhiteSpace(exe) || !File.Exists(exe))
                continue;
            if(!string.Equals(Path.GetFullPath(exe),
                Path.GetFullPath(PortablePython),StringComparison.OrdinalIgnoreCase))
                continue;
            if(!cmd.Contains("ComfyUI/main.py",StringComparison.OrdinalIgnoreCase) &&
               !cmd.Contains("ComfyUI\\main.py",StringComparison.OrdinalIgnoreCase))
                continue;
            if(!System.Text.RegularExpressions.Regex.IsMatch(cmd,
                @"--port(?:\s+|=)[""']?8188\b",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase))
                continue;
            return pid;
        }
        return null;
    }

    public async Task RestartOwnedServerAsync(Action<string>? log,CancellationToken ct)
    {
        // Only restart the process this service actually launched. Old
        // ZeroVideo instances are handled by RestartForLivePortraitAsync with
        // a process/port check and explicit user approval.
        if(_serverProcess is null)
            throw new InvalidOperationException(
                "ComfyUI is running outside this ZeroVideo session. " +
                "Use the Restart button to inspect its process and approve a safe restart.");
        var old=_serverProcess;
        try
        {
            if(!old.HasExited)
            {
                old.Kill(entireProcessTree:true);
                await old.WaitForExitAsync(ct);
            }
        }
        finally
        {
            old.Dispose();
            _serverProcess=null;
        }
        for(var i=0;i<20 && await IsOnlineAsync(ct);i++)
            await Task.Delay(400,ct);
        if(await IsOnlineAsync(ct))
            throw new IOException(
                "ComfyUI port 8188 remained occupied after stopping this server. " +
                "Refusing to launch another Python instance until the old port is free.");
        await StartAsync(log,ct);
    }

    public async Task StartAsync(Action<string>? log,CancellationToken ct)
    {
        if(await IsOnlineAsync(ct))
        {
            log?.Invoke("ComfyUI already running at 127.0.0.1:8188.");
            return;
        }
        if(!HasComfyUi)throw new FileNotFoundException(
            "Install ComfyUI using the Install Everything button first.");
        var psi=new ProcessStartInfo(PortablePython)
        {
            WorkingDirectory=PortableRoot,UseShellExecute=false,
            CreateNoWindow=true,RedirectStandardOutput=false,RedirectStandardError=false
        };
        foreach(var arg in new[]{"-s","ComfyUI/main.py",
            "--windows-standalone-build","--lowvram","--disable-auto-launch",
            "--listen","127.0.0.1","--port","8188"})
            psi.ArgumentList.Add(arg);
        _serverProcess=Process.Start(psi) ??
            throw new IOException("Could not launch ComfyUI's embedded Python.");
        log?.Invoke("Starting local ComfyUI. First CUDA startup can take a while...");
        for(var i=0;i<120;i++)
        {
            ct.ThrowIfCancellationRequested();
            if(await IsOnlineAsync(ct)) { log?.Invoke("ComfyUI is online.");return; }
            if(_serverProcess.HasExited)
                throw new IOException("ComfyUI exited during startup. Check NVIDIA drivers and ComfyUI logs.");
            await Task.Delay(1000,ct);
        }
        throw new TimeoutException("Local ComfyUI did not respond within two minutes.");
    }

    public async Task<string> GenerateAsync(VideoProject project,ProjectChapter chapter,
        ProjectScene scene,ZeroVideoSettings settings,Action<string>? log,CancellationToken ct)
    {
        var target=ProjectMedia.GeneratedImagePath(project,chapter,scene);
        var identity=RealPersonIdentityService.Match(project,scene);
        IReadOnlyList<ProjectCharacter> cast=identity is null
            ? CharacterConsistencyService.Match(project,scene)
            : [];
        var usingFlux=Path.GetFileName(settings.LocalImageCheckpointFile)==FluxGgufFileName;
        if(usingFlux)
        {
            // A name in narration alone must not introduce an off-screen
            // character into an existing scene prompt.
            var visual=(scene.ImagePrompt??"")+" "+(scene.VisualQuery??"");
            cast=cast.Where(c=>!string.IsNullOrWhiteSpace(c.Name) &&
                System.Text.RegularExpressions.Regex.IsMatch(visual,
                    @"(?<!\w)"+System.Text.RegularExpressions.Regex.Escape(c.Name.Trim())+@"(?!\w)",
                    System.Text.RegularExpressions.RegexOptions.IgnoreCase)).ToArray();
        }
        var main=cast.FirstOrDefault();
        var descriptions=cast.Count==0?"":string.Join("; ",cast.Select(character=>
            character.Name+": "+CharacterConsistencyService.IdentityDescription(character)));
        var reference=main is null || (usingFlux && cast.Count>1)?null:
            CharacterConsistencyService.GetExistingReference(project,main);
        if(usingFlux && cast.Count>1)
            log?.Invoke("FLUX multi-character scene: text appearance guidance only; a single portrait will not seed the whole group.");
        // Hash each scene independently. Small arithmetic offsets of a
        // fixed character seed and a full-scene img2img anchor made shots
        // unnecessarily alike in older builds.
        var seed=CharacterConsistencyService.StableSeed(
            project.Id+"|shot|"+chapter.Number+"|"+scene.Number+
            "|"+(main?.Seed.ToString()??"no-character"));
        if(identity is not null)
            log?.Invoke("Real Person Identity Lock: "+identity.Name+
                " is visibly depicted; applying approved face references, " +
                "with a separate independent scene seed.");
        if(main is not null)
            log?.Invoke("Character Bible "+main.Name+": identity guidance only; "+
                (reference is not null?"approved imported portrait selected. "
                    :"text description only; no previous scene image reused. ")+
                "Independent per-scene seed.");
        if(project.Style=="Comic Book Explainer" &&
           project.Options.VintageComicPanelComposition)
        {
            // Compose a genuine three-panel page from three individual,
            // close-up/medium/wide images rather than trusting diffusion to
            // invent reliable page geometry or readable speech bubbles.
            var panelsDir=Path.Combine(project.ProjectDirectory,"VintageComicPanels",
                chapter.Number.ToString("00")+"-"+scene.Number.ToString("00"));
            Directory.CreateDirectory(panelsDir);
            var panelPaths=new List<string>();
            var directions=new[]
            {
                "SINGLE PRINTED COMIC PANEL, WIDE establishing frame. "+
                    "Show this scene's distinct location and action, not a repeated shot. ",
                "SINGLE PRINTED COMIC PANEL, MEDIUM action frame. "+
                    "Show this scene's important action, with a person only if relevant. ",
                "SINGLE PRINTED COMIC PANEL, CLOSE-UP dramatic reaction or "+
                    "important object detail. Never copy the whole establishing shot. "
            };
            for(var i=0;i<3;i++)
            {
                ct.ThrowIfCancellationRequested();
                var panel=Path.Combine(panelsDir,"panel"+(i+1)+".png");
                panelPaths.Add(panel);
                var panelSeed=CharacterConsistencyService.StableSeed(
                    project.Id+"|"+chapter.Number+"|"+scene.Number+"|panel|"+i+
                    "|"+(main?.Seed.ToString()??"no-character"));
                if(!File.Exists(panel))
                {
                    await GenerateToPathAsync(
                        project.Title,project.Topic,"Vintage Comic Panel",
                        project.AspectRatio,chapter.Title,scene.Narration,
                        directions[i]+scene.ImagePrompt,scene.VisualQuery,
                        panel,settings,log,ct,panelSeed,reference,descriptions,identity,
                        project.Options.RealPersonIdentityStrength);
                }
                // Do not auto-capture a full panel as a character reference.
                // An approved imported portrait is the only image anchor.
            }
            var outputResolution=LocalImageResolutionService.ResolveOutput(
                project.AspectRatio=="9:16",settings.LocalImageResolutionPreset);
            VintageComicPageService.Compose(panelPaths,target,
                outputResolution.Width,outputResolution.Height);
            scene.MediaPath=target;
            log?.Invoke("Vintage comic page assembled with exactly 3 "+
                "separate illustrated panels and thick gutters.");
            return target;
        }
        await GenerateToPathAsync(project.Title,project.Topic,project.Style,project.AspectRatio,
            chapter.Title,scene.Narration,scene.ImagePrompt,scene.VisualQuery,
            target,settings,log,ct,seed,reference,descriptions,identity,
            project.Options.RealPersonIdentityStrength);
        scene.MediaPath=target;
        return target;
    }

    private static async Task<string> UploadCharacterReferenceAsync(
        string localFile,CancellationToken ct)
    {
        if(!File.Exists(localFile))throw new FileNotFoundException(
            "Character reference image missing",localFile);
        if(new FileInfo(localFile).Length>25*1024*1024)
            throw new InvalidDataException("Character reference exceeds 25 MB.");
        using var form=new MultipartFormDataContent();
        await using var from=File.OpenRead(localFile);
        using var image=new StreamContent(from);
        var ext=Path.GetExtension(localFile).ToLowerInvariant();
        image.Headers.ContentType=new MediaTypeHeaderValue(
            ext==".png"?"image/png":ext==".webp"?"image/webp":"image/jpeg");
        form.Add(image,"image",Path.GetFileName(localFile));
        form.Add(new StringContent("input"),"type");
        form.Add(new StringContent("true"),"overwrite");
        using var response=await Http.PostAsync(new Uri(Server,"upload/image"),form,ct);
        var body=await response.Content.ReadAsStringAsync(ct);
        if(!response.IsSuccessStatusCode)
            throw new IOException("ComfyUI could not load character reference: "+
                body[..Math.Min(body.Length,350)]);
        using var doc=JsonDocument.Parse(body);
        var name=doc.RootElement.GetProperty("name").GetString()??"";
        if(name.Length==0)throw new InvalidDataException(
            "ComfyUI returned an empty reference filename.");
        return name;
    }

    // FLUX Schnell Q4 works best with a short, concrete visual description,
    // not a concatenation of the whole documentary topic and narration.
    // Keep the depicted scene/cast authoritative and never add a person to
    // an explicitly empty location or object-only frame.
    public static string BuildFluxScenePrompt(string? narration,string? direction,
        string? query,string style,bool portrait,string? characterDescription=null,
        string? identityName=null)
    {
        var visual=CompactLocalText(direction,750);
        var subject=CompactLocalText(query,140);
        if(visual.Length==0)
            visual=subject.Length>0?subject:CompactLocalText(narration,480);
        var relevant=visual+" "+subject;
        var regexOptions=System.Text.RegularExpressions.RegexOptions.IgnoreCase |
            System.Text.RegularExpressions.RegexOptions.CultureInvariant;
        bool Match(string pattern) =>
            System.Text.RegularExpressions.Regex.IsMatch(relevant,pattern,regexOptions);
        var noPeople=Match(@"\b(?:no (?:visible )?(?:people|persons?|humans?|characters|figures)|without (?:any )?(?:people|persons?|humans?|characters|figures)|unoccupied|deserted|empty (?:room|house|street)|(?:object|document|landscape|architecture|exterior)[ -]only)\b");
        var people=!noPeople && (!string.IsNullOrWhiteSpace(characterDescription) ||
            !string.IsNullOrWhiteSpace(identityName) ||
            Match(@"\b(?:person|people|man|woman|men|women|boy|girl|child|children|family|characters?|cartoon cast|father|mother|face|eyes|hands?|arms?|holding|standing|sitting|walking|wearing|speaking|talking|looking|detective|scientist|reporter)\b"));
        var closeFace=Match(@"\b(?:facial close-up|face close-up|headshot|portrait|close-up of (?:his|her|the) face)\b");
        var visibleHands=Match(@"\b(?:hands?|holding|grasping|carrying|writing|pointing|reading|reaching|gripping)\b");
        var styleText=style switch
        {
            "Cartoon explainer" => "Clean 2D animation cel, bold consistent outlines, flat colors and cel shading, recognizable character designs.",
            "Cinematic Comic Explainer" => "Cinematic 2D graphic novel, crisp ink contours, controlled directional lighting and expressive cel shading.",
            "Editorial Cartoon Explainer" => "Colorful editorial 2D cartoon, clear ink contours and warm cel shading.",
            "Vintage Comic Panel" => "Single vintage printed 1960s comic panel, strong black ink lines, flat CMYK color and restrained halftone dots.",
            "Comic Book Explainer" => "Vintage comic book page with clearly separated panels, bold black gutters, flat ink colors and printed halftones.",
            "Stickman explainer" => "Simple 2D stick figures, round heads, dot eyes, stick limbs and minimal flat colors.",
            "Whiteboard explainer" => "Simple whiteboard marker illustration, clean linework and restrained accent colors.",
            "Hand-drawn explainer" => "Hand-drawn sketchbook illustration, clean pencil and ink contours, lightly colored paper.",
            _ => IllustratedStyleCue(style)
        };
        var parts=new List<string>{visual};
        // Keep the planned search subject only when it clarifies a short visual
        // direction, never append the entire spoken story or unrelated title.
        if(!string.IsNullOrWhiteSpace(direction) && visual.Length<80 &&
            subject.Length>0 && !visual.Contains(subject,StringComparison.OrdinalIgnoreCase))
            parts.Add("Scene subject: "+subject);
        parts.Add(styleText);
        if(people)
        {
            parts.Add("Show only the characters specified in this scene, each once, with distinct identities and clearly separated silhouettes.");
            if(style!="Stickman explainer")
            {
                parts.Add("Consistent facial proportions, aligned visible eyes looking naturally in the intended direction, coherent head and body proportions.");
                if(!closeFace)
                    parts.Add("Natural posture, correctly connected shoulders, arms and hands belonging to each individual character; clean, readable silhouette.");
                if(visibleHands)
                    parts.Add("Simple natural hand poses, style-appropriate finger count, hands connected to wrists and a clear grip on the described prop.");
            }
            if(!string.IsNullOrWhiteSpace(characterDescription))
                parts.Add("Appearance of the depicted characters only: "+CompactLocalText(characterDescription,240));
            if(!string.IsNullOrWhiteSpace(identityName))
                parts.Add("Maintain recognizable facial identity of "+CompactLocalText(identityName,90)+" when visible; preserve the planned action and framing.");
        }
        else if(noPeople)
            parts.Add("Unoccupied setting; focus entirely on the specified objects and environment.");
        parts.Add(portrait?"Vertical 9:16 composition.":"Horizontal 16:9 composition.");
        parts.Add(style=="Comic Book Explainer"?"Readable panel layout.":"One clear coherent scene, uncluttered composition.");
        parts.Add("Unlettered visual, clean image without captions, watermarks or overlays.");
        return string.Join(" ",parts);
    }

    private static string CompactLocalText(string? value,int limit=360)
    {
        if(string.IsNullOrWhiteSpace(value))return "";
        var clean=string.Join(' ',value.Split((char[]?)null,
            StringSplitOptions.RemoveEmptyEntries));
        return clean[..Math.Min(clean.Length,limit)];
    }

    // Short, distinct style cues keep the most important artistic instructions
    // early in SDXL's text encoding rather than burying them after a verbose
    // project title and hundreds of tokens of metadata.
    private static string IllustratedStyleCue(string style) =>
        YouTubeFlowVisualPromptService.LocalStyleCue(style) ?? (style switch
    {
        "Cinematic Comic Explainer" =>
            "Premium 2D cinematic graphic novel illustration, prominent expressive " +
            "inked human characters, sharp hand-drawn black contours, detailed cel-shaded " +
            "faces, dramatic directional rim lighting, deep rich colorful shadows, " +
            "dynamic composition, illustrated not a photograph, no anime or 3D",
        "Vintage Comic Panel" =>
            "SINGLE 1960s printed American pulp comic PANEL, expressive inked " +
            "protagonist in prominent foreground, vintage four-color process " +
            "yellowed newsprint, flat teal mustard red orange and black inks, " +
            "bold hand-drawn black contour lines, tiny Ben-Day halftone " +
            "dots and crosshatch shading, visible aged paper grain, " +
            "retro comic color registration, NO lettering, NO speech bubbles, " +
            "no other panels, a single cinematic narrative moment, " +
            "NEVER a modern digitally painted graphic novel",
        "Comic Book Explainer" =>
            "CLASSIC AMERICAN VINTAGE PRINTED COMIC BOOK PAGE from the 1960s, " +
            "2 to 3 DIFFERENT colorful story panels with very THICK BLACK PANEL GUTTERS, " +
            "large dominant hero panel showing the main character, Ben-Day halftone " +
            "dots, hard black ink, crosshatching, imperfect CMYK print, vibrant " +
            "red yellow cyan blue and cream flat print colors, aged pulp paper, " +
            "NOT monochrome, NOT a single black-and-white sketch",
        "Editorial Cartoon Explainer" =>
            "Colorful 2D editorial cartoon documentary illustration, prominent " +
            "expressive human protagonist as the main focal point, slightly " +
            "exaggerated hand-drawn faces, bold clean ink contours, warm painterly " +
            "cel shading, recognizable detailed setting, dynamic storytelling, " +
            "never photorealistic, no empty still-life composition if people appear",
        "Cartoon explainer" =>
            "Clean expressive 2D cartoon illustration, clear focal subject, bold " +
            "contour lines, bright intentional colors, flat cel shading",
        "Stickman explainer" =>
            "Strict stick-figure 2D educational cartoon, round white heads, simple " +
            "black eyes and mouths, stick limbs and minimal flat colors, " +
            "NO detailed human anatomy",
        "Whiteboard explainer" =>
            "Whiteboard marker drawing with uncluttered white background, simple black " +
            "lines, a few accent colors, readable educational spatial hierarchy",
        "Hand-drawn explainer" =>
            "Sketchbook editorial illustration, organic pencil and ink linework, " +
            "hand-rendered textures, lightly colored paper, not photorealistic",
        "VOX-inspired paper/editorial explainer" =>
            "Paper-cut editorial documentary collage, aged newspapers, tactile torn " +
            "paper layers, archival photos and halftone-print details, clear story subject",
        "History documentary" =>
            "Historically plausible period reconstruction, realistic old architecture " +
            "and clothing, archival photo color treatment, dramatic documentary composition",
        "Mystery / investigation" =>
            "Tense investigative documentary illustration, accurate evidence and period " +
            "clues, cinematic noir lighting, main story subject sharply visible",
        "Science explainer" =>
            "Accurate explanatory science visualization, clear simple cause-and-effect " +
            "composition, realistic scale, no unnecessary readable text",
        "Documentary explainer with fast visual variety" =>
            "Detailed documentary illustration with clear subject, evidence, maps " +
            "and environment as appropriate, editorial lighting, restrained style",
        _ => "Detailed scene-specific illustration, intentional composition, " +
            "consistent style, clear subject and recognizable setting"
    });

    private async Task<object> ApplyPuLidIdentityAsync(
        Dictionary<string,object> graph, RealPersonIdentity identity,
        ZeroVideoSettings settings, Action<string>? log,
        CancellationToken ct, double strength,
        SceneVisualPlanService.ShotPlan shot)
    {
        var portraits = RealPersonIdentityService.ApprovedReferences(identity);
        if (portraits.Count == 0)
            throw new LocalImageSetupException(
                "Real Person Identity Lock is ON for " + identity.Name +
                ", but no approved local face photo exists. Import 1–3 " +
                "clear photos in Local Images → Real Person Identity Lock.");
        await TestPulidIdentityAdapterAsync(log, ct);
        static object Ref(string id,int n) => new object[]{id,n};

        // Each source photo is used as FACE identity conditioning, NOT as
        // a VAEEncode source latent. Scene layout and action stay independent.
        object imageBatch=Ref("50",0);
        for(var i=0;i<portraits.Count;i++)
        {
            var id=(40+i).ToString();
            var scaled=(50+i).ToString();
            var uploaded=await UploadCharacterReferenceAsync(portraits[i],ct);
            graph[id]=new{class_type="LoadImage",inputs=new{image=uploaded}};
            graph[scaled]=new{class_type="ImageScale",inputs=new
            {
                image=Ref(id,0),upscale_method="lanczos",
                width=512,height=512,crop="center"
            }};
            if(i==0)
                imageBatch=Ref(scaled,0);
            else
            {
                var combo=(60+i).ToString();
                graph[combo]=new{class_type="ImageBatch",inputs=new
                {
                    image1=imageBatch,image2=Ref(scaled,0)
                }};
                imageBatch=Ref(combo,0);
            }
        }
        graph["30"]=new {class_type="PulidFluxModelLoader",inputs=new
        {
            pulid_file=PulidFile
        }};
        graph["31"]=new {class_type="PulidFluxEvaClipLoader",inputs=new{}};
        graph["32"]=new {class_type="PulidFluxFaceNetLoader",inputs=new
        {
            provider="CPU"
        }};
        graph["36"]=new {class_type="ApplyPulidFlux",inputs=new
        {
            model=Ref("4",0),
            pulid_flux=Ref("30",0),
            eva_clip=Ref("31",0),
            face_analysis=Ref("32",0),
            image=imageBatch,
            // Identity should not dominate environment or full-body scenes.
            // Keep the user's chosen face strength for explicit face closeups,
            // and reduce the conditioning window for wide/action scenes.
            weight=Math.Clamp(strength*shot.IdentityMultiplier,0.25,1.1),
            start_at=0.05,end_at=shot.Wide?0.72:0.88
        }};
        log?.Invoke("Real Person Identity Lock: feeding "+
            portraits.Count+" approved face photo(s) to PuLID-FLUX " +
            "with FaceNet CPU analysis; framing="+shot.Name+
            ", reference weight multiplier="+shot.IdentityMultiplier.ToString("0.00")+
            ". Scene latent, action, environment and seed stay independent.");
        return Ref("36",0);
    }

    private static string ExplainLocalImageError(JsonElement history)
    {
        if (history.TryGetProperty("status", out var status) &&
            status.TryGetProperty("messages", out var messages) &&
            messages.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in messages.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Array ||
                    item.GetArrayLength() < 2 ||
                    item[0].GetString() != "execution_error" ||
                    item[1].ValueKind != JsonValueKind.Object)
                    continue;
                var info=item[1];
                static string Get(JsonElement node,string key) =>
                    node.TryGetProperty(key,out var part) &&
                    part.ValueKind == JsonValueKind.String
                        ? part.GetString()??"" : "";
                var error="Node "+Get(info,"node_id")+" ("+
                    Get(info,"node_type")+"): "+
                    Get(info,"exception_type")+": "+
                    Get(info,"exception_message");
                if(info.TryGetProperty("traceback",out var trace) &&
                   trace.ValueKind == JsonValueKind.Array)
                    error+=" | "+string.Join(" ",trace.EnumerateArray()
                        .Where(x=>x.ValueKind==JsonValueKind.String)
                        .Select(x=>x.GetString()??"").TakeLast(3));
                return error.Length > 1400 ? error[^1400..] : error;
            }
        }
        return "Inspect the local ComfyUI Python console for the error details.";
    }

    public static async Task VerifyPngDimensionsAsync(
        string path,LocalImageResolutionService.Resolution expected,
        CancellationToken ct)
    {
        await using var stream=File.OpenRead(path);
        var head=new byte[24];
        if(await stream.ReadAsync(head,ct)!=head.Length ||
           !head.AsSpan(0,8).SequenceEqual(
               new byte[]{137,80,78,71,13,10,26,10}) ||
           !head.AsSpan(12,4).SequenceEqual("IHDR"u8))
            throw new InvalidDataException(
                "Local ComfyUI returned an invalid PNG header.");
        var actualWidth=System.Buffers.Binary.BinaryPrimitives
            .ReadInt32BigEndian(head.AsSpan(16,4));
        var actualHeight=System.Buffers.Binary.BinaryPrimitives
            .ReadInt32BigEndian(head.AsSpan(20,4));
        if(actualWidth!=expected.Width || actualHeight!=expected.Height)
            throw new InvalidDataException(
                "Local image has "+actualWidth+"x"+actualHeight+
                " pixels, expected "+expected+". Image was not accepted.");
    }

    public async Task GenerateToPathAsync(string title,string topic,string style,
        string ratio,string chapter,string narration,string direction,string query,
        string destination,ZeroVideoSettings settings,Action<string>? log,CancellationToken ct,
        long? fixedSeed=null,string? characterReferenceImage=null,
        string? characterDescription=null,RealPersonIdentity? realPersonIdentity=null,
        double realPersonIdentityStrength=0.75)
    {
        var checkpoint=string.IsNullOrWhiteSpace(settings.LocalImageCheckpointFile)?
            SdxlFileName:Path.GetFileName(settings.LocalImageCheckpointFile);
        var isFlux=checkpoint==FluxGgufFileName;
        var isQwen=checkpoint==QwenTurboChoice;
        if(isQwen)
        {
            if(!HasQwenTurbo)
                throw new LocalImageSetupException("Install Qwen-Image 2.1 Turbo from Local Images first.");
        }
        else if(!await IsOnlineAsync(ct))
            await StartAsync(log,ct);
        if(realPersonIdentity is not null && !isFlux)
            throw new LocalImageSetupException(
                "Real Person Identity Lock requires a compatible FLUX local image " +
                "checkpoint. Select FLUX.1-schnell Q4 under Local Images, " +
                "or disable Identity Lock for this project.");

        // Exact file name only. Never accept arbitrary local/network paths in
        // the ComfyUI checkpoint loader.
        if(isFlux)
        {
            // This is a setup error, not a transient image failure. Check
            // once before building/submitting an invalid FLUX workflow.
            await EnsureFluxLoaderReadyAsync(log,ct);
        }
        else if(!isQwen && checkpoint != SdxlFileName &&
           !File.Exists(Path.Combine(PortableRoot,"ComfyUI","models","checkpoints",checkpoint)))
            throw new FileNotFoundException("Local checkpoint is not installed: "+checkpoint);
        if(checkpoint==SdxlFileName && !HasCheckpoint)
            throw new FileNotFoundException("SDXL model is missing. Click Install Everything.");
        if(checkpoint==IllustratedFileName && !HasIllustratedCheckpoint)
            throw new FileNotFoundException("DreamShaper XL not installed.");
        var portrait=ratio=="9:16";
        // Resolution settings apply to BOTH FLUX GGUF and SDXL/DreamShaper.
        // Direct: requested pixel size in the ComfyUI latent (GPU memory).
        // Upscale: generate 1024x576 (or 576x1024) then scale the real
        // PNG via CPU FFmpeg; never claim that scaling adds native detail.
        var resolution=LocalImageResolutionService.Resolve(portrait,
            settings.LocalImageResolutionPreset,
            isQwen?LocalImageResolutionService.Upscale:settings.LocalImageResolutionMode);
        var width=resolution.Working.Width;
        var height=resolution.Working.Height;
        if (resolution.CpuUpscale &&
            (string.IsNullOrWhiteSpace(settings.FfmpegPath) ||
             !File.Exists(settings.FfmpegPath)))
            throw new LocalImageSetupException(
                "The selected image resolution mode needs FFmpeg for CPU " +
                "Lanczos upscale. Install/configure FFmpeg under Settings " +
                "or switch the resolution mode to Direct GPU generation.");
        if(resolution.UsesHighGpuMemory)
            log?.Invoke("High-resolution direct ComfyUI image generation: " +
                resolution.Output + ". The 8 GB RTX 3060 may run out of " +
                "VRAM, especially with PuLID. Use Lanczos CPU Upscale " +
                "mode for the same output pixel dimensions with lower VRAM.");
        var isComicPage=style=="Comic Book Explainer";
        var styleCue=IllustratedStyleCue(style);
        // The original prompt front-loaded "REAL PERSON IDENTITY" and
        // called every vertical picture a "portrait". That biased FLUX and
        // PuLID toward repeated studio headshots even when the script wanted
        // an event, a location or a whole-body action.
        var seed=fixedSeed??Random.Shared.NextInt64(1,long.MaxValue);
        var shot=SceneVisualPlanService.Compose(narration,direction,query,
            seed,realPersonIdentity is not null);
        log?.Invoke("Scene visual direction: "+shot.Name+
            "; staging follows narrated action and specific props.");
        var positive=string.Join(". ",new[]{
            "SCENE NARRATION / WHAT MUST BE DEPICTED: "+
                CompactLocalText(narration,500),
            "SPECIFIC ACTION AND SETTING: "+
                CompactLocalText(direction,320),
            "CAMERA AND SHOT SCALE: "+shot.Instruction,
            "IMPORTANT OBJECTS / HISTORICAL CONTEXT: "+
                CompactLocalText(query,160),
            styleCue,
            !string.IsNullOrWhiteSpace(characterDescription)?
                "RECURRING CHARACTER APPEARANCE ONLY: "+
                CompactLocalText(characterDescription,350):"",
            realPersonIdentity is null ? "" :
                "FACE IDENTITY ONLY: If "+
                CompactLocalText(realPersonIdentity.Name,90)+
                " appears in this scene, preserve their recognizable facial " +
                "features from the imported portraits. Do not reproduce " +
                "those portrait photos or position the face at the center " +
                "unless THIS SCENE explicitly calls for a closeup. " +
                "The scene's environment and action are the primary focus",
            "Video topic: "+CompactLocalText(topic,85),
            portrait?"vertical 9:16 cinematic VIDEO FRAME":
                "horizontal 16:9 cinematic VIDEO FRAME",
            isComicPage?"complete multi-panel printed comic PAGE":
                "one coherent cinematic scene",
            "no subtitles, no readable text, no watermark, no logos or UI"
        }.Where(x=>!string.IsNullOrWhiteSpace(x)));
        if(isFlux)
        {
            positive=BuildFluxScenePrompt(narration,direction,query,style,portrait,
                characterDescription,realPersonIdentity?.Name);
            log?.Invoke("FLUX scene-specific prompt: simplified composition and positive anatomy guidance (4-step Schnell unchanged).");
        }
        var negative="bad anatomy, distorted hands, blurry, low-detail, text, " +
            "words, lettering, speech bubbles, captions, watermark, logo, "+
            "interface, screen capture, random extra objects, generic empty room";
        if(realPersonIdentity is not null && shot.Wide)
            negative+=", isolated headshot, tight face portrait, floating " +
                "head, head-and-shoulders studio photo, cropped torso, " +
                "blank studio backdrop, facial close-up";
        if(style=="Comic Book Explainer")
            negative+=", grayscale only, monochrome, black-and-white-only, "+
                "glossy digital illustration, smooth gradients, photorealism";
        if(style=="Vintage Comic Panel")
            negative+=", multiple panels, comic page layout, modern digital "+
                "painterly gradients, gray monochrome pencil, 3D, photorealism";
        if(style=="Cinematic Comic Explainer"||
           style=="Editorial Cartoon Explainer")
            negative+=", photorealistic, empty still life, subject missing, " +
                "stock photo, 3D, plastic faces";
        if(isQwen)
        {
            if(!string.IsNullOrWhiteSpace(characterReferenceImage))
                log?.Invoke("Qwen research mode uses text character descriptions only; image-reference editing is not enabled.");
            await GenerateQwenAsync(positive,seed,portrait,destination,settings,log,ct);
            return;
        }
        static object Ref(string id,int n)=>new object[]{id,n};
        var graph=new Dictionary<string,object>();
        object latent=Ref("5",0);
        if(isFlux)
        {
            // Flux Schnell uses GGUF UNET, dual text encoders, FluxGuidance,
            // an SD3-shaped empty latent and FOUR sampling steps.
            graph["4"]=new {class_type="UnetLoaderGGUF",inputs=new {unet_name=FluxGgufFileName}};
            graph["11"]=new {class_type="DualCLIPLoader",inputs=new
            {
                clip_name1=FluxClipFileName,clip_name2=FluxT5FileName,
                type="flux",device="default"
            }};
            graph["12"]=new {class_type="CLIPTextEncode",inputs=new
                {clip=Ref("11",0),text=positive}};
            graph["13"]=new {class_type="FluxGuidance",inputs=new
                {conditioning=Ref("12",0),guidance=3.5}};
            graph["20"]=new {class_type="VAELoader",inputs=new{vae_name=FluxVaeFileName}};
            graph["5"]=new {class_type="EmptySD3LatentImage",inputs=new
                {width,height,batch_size=1}};
        }
        else
        {
            graph["4"]=new {class_type="CheckpointLoaderSimple",
                inputs=new{ckpt_name=checkpoint}};
            graph["6"]=new {class_type="CLIPTextEncode",
                inputs=new{clip=Ref("4",1),text=positive}};
            graph["7"]=new {class_type="CLIPTextEncode",
                inputs=new{clip=Ref("4",1),text=negative}};
            graph["5"]=new {class_type="EmptyLatentImage",
                inputs=new{width,height,batch_size=1}};
        }

        var hasReference=!string.IsNullOrWhiteSpace(characterReferenceImage) &&
            File.Exists(characterReferenceImage);
        if(hasReference)
        {
            var uploaded=await UploadCharacterReferenceAsync(characterReferenceImage,ct);
            graph["14"]=new{class_type="LoadImage",inputs=new{image=uploaded}};
            graph["15"]=new{class_type="ImageScale",inputs=new
            {
                image=Ref("14",0),upscale_method="lanczos",
                width,height,crop="center"
            }};
            graph["16"]=new{class_type="VAEEncode",inputs=new
            {
                pixels=Ref("15",0),
                vae=isFlux?Ref("20",0):Ref("4",2)
            }};
            latent=Ref("16",0);
            log?.Invoke("Character Bible: approved portrait reference loaded. "+
                "Higher denoise prioritizes the current scene composition; "+
                "facial identity is not guaranteed.");
        }
        object modelSource=Ref("4",0);
        if(realPersonIdentity is not null)
        {
            // Face-only identity conditioning is not equivalent to img2img.
            // Reference photos must not replace the scene's latent or camera.
            modelSource=await ApplyPuLidIdentityAsync(graph,realPersonIdentity,
                settings, log, ct, realPersonIdentityStrength, shot);
        }
        if(isFlux)
            graph["3"]=new {class_type="KSampler",inputs=new
            {
                seed,steps=4,cfg=1.0,sampler_name="euler",scheduler="simple",
                denoise=hasReference?0.89:1.0,
                model=modelSource,positive=Ref("13",0),negative=Ref("12",0),
                latent_image=latent
            }};
        else
            graph["3"]=new {class_type="KSampler",inputs=new
            {
                seed,steps=30,cfg=6.0,sampler_name="dpmpp_2m",scheduler="karras",
                denoise=hasReference?0.86:1.0,
                model=Ref("4",0),positive=Ref("6",0),negative=Ref("7",0),
                latent_image=latent
            }};
        graph["8"]=new{class_type="VAEDecode",inputs=new
        {
            samples=Ref("3",0),
            vae=isFlux?Ref("20",0):Ref("4",2)
        }};
        // Stable Diffusion and FLUX latent sizes are rounded to multiples
        // of 8. High = 1600x900 needs an exact-pixel final ImageScale
        // (900 is not a multiple of 8); keep the 16:9 PNG size exact.
        object finalImage=Ref("8",0);
        if(width%8!=0 || height%8!=0)
        {
            graph["18"]=new{class_type="ImageScale",inputs=new
            {
                image=Ref("8",0),upscale_method="lanczos",
                width,height,crop="center"
            }};
            finalImage=Ref("18",0);
        }
        graph["9"]=new{class_type="SaveImage",
            inputs=new{filename_prefix="ZeroVideoLocal",images=finalImage}};
        log?.Invoke("ComfyUI generating "+width+"x"+height+" "+style+" image with "+
            (isFlux?"FLUX.1-schnell Q4":"SDXL illustrated checkpoint")+
            (resolution.CpuUpscale?
                "; final PNG will be CPU-upscaled to "+resolution.Output+
                " using Lanczos (no additional image detail inferred).":
                "; direct output "+resolution.Output)+"...");
        using var req=new HttpRequestMessage(HttpMethod.Post,new Uri(Server,"prompt"))
        {
            Content=JsonContent.Create(new{prompt=graph,client_id="zerovideo-"+Guid.NewGuid().ToString("N")})
        };
        using var submit=await Http.SendAsync(req,ct);
        var submitBody=await submit.Content.ReadAsStringAsync(ct);
        if(!submit.IsSuccessStatusCode)
            throw new IOException("ComfyUI rejected workflow: "+
                submitBody[..Math.Min(submitBody.Length,950)]);
        using var ack=JsonDocument.Parse(submitBody);
        if(!ack.RootElement.TryGetProperty("prompt_id",out var token))
            throw new InvalidDataException("ComfyUI returned no prompt ID.");
        var promptId=token.GetString()??"";
        if(!Guid.TryParse(promptId,out _))
            throw new InvalidDataException("ComfyUI returned an invalid prompt ID.");
        _activePromptId=promptId;
        try
        {
        for(var i=0;i<420;i++)
        {
            ct.ThrowIfCancellationRequested();
            await Task.Delay(2000,ct);
            using var history=await Http.GetAsync(new Uri(Server,"history/"+
                Uri.EscapeDataString(promptId)),ct);
            history.EnsureSuccessStatusCode();
            using var doc=JsonDocument.Parse(await history.Content.ReadAsStringAsync(ct));
            if(!doc.RootElement.TryGetProperty(promptId,out var entry))continue;
            if(entry.TryGetProperty("status",out var status) &&
               status.TryGetProperty("status_str",out var state) &&
               state.GetString()=="error")
            {
                var error=ExplainLocalImageError(entry);
                if(realPersonIdentity is not null &&
                   error.Contains("timestep_zero_index",
                       StringComparison.OrdinalIgnoreCase))
                    throw new LocalImageSetupException(
                        "PuLID FLUX forward_orig compatibility error: "+
                        "ComfyUI is still using the old PuLID wrapper. " +
                        "Click Identity Studio > Install & Set Up PuLID-FLUX, "+
                        "restart the ComfyUI Python server, then resume. "+
                        "This is not a transient scene error; no retries "+
                        "were attempted. "+error);
                throw new InvalidOperationException(
                    "ComfyUI image generation failed: "+error);
            }
            if(!entry.TryGetProperty("outputs",out var outputs) ||
               !outputs.TryGetProperty("9",out var output) ||
               !output.TryGetProperty("images",out var images) ||
               images.GetArrayLength()==0)continue;
            var image=images[0];
            var filename=image.GetProperty("filename").GetString()??"";
            var subfolder=image.TryGetProperty("subfolder",out var sub)?
                sub.GetString()??"":"";
            var type=image.TryGetProperty("type",out var t)?t.GetString()??"output":"output";
            if(filename.Length==0||type!="output")
                throw new InvalidDataException("Invalid image reference from ComfyUI.");
            var uri=new Uri(Server,"view?filename="+Uri.EscapeDataString(filename)+
                "&subfolder="+Uri.EscapeDataString(subfolder)+"&type=output");
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            var temporary=destination+".partial";
            using var img=await Http.GetAsync(uri,HttpCompletionOption.ResponseHeadersRead,ct);
            img.EnsureSuccessStatusCode();
            await using(var from=await img.Content.ReadAsStreamAsync(ct))
            await using(var to=File.Create(temporary))
                await from.CopyToAsync(to,ct);
            // Validate actual dimensions instead of trusting a ComfyUI
            // file label. Never store an incorrectly sized image as final.
            await VerifyPngDimensionsAsync(temporary,resolution.Working,ct);
            if(resolution.CpuUpscale)
            {
                var scaled=destination+".upscaled.png";
                try
                {
                    var args="-y -nostdin -hide_banner -loglevel error "+
                        "-i \""+temporary+"\" -frames:v 1 "+
                        "-vf \"scale="+resolution.Output.Width+":"+
                        resolution.Output.Height+":flags=lanczos,setsar=1\" "+
                        "-pix_fmt rgb24 -f image2 -update 1 "+
                        "\""+scaled+"\"";
                    var outcome=await new ProcessRunner().RunAsync(
                        settings.FfmpegPath,args,
                        Path.GetDirectoryName(destination)!,ct);
                    if(outcome.ExitCode!=0)
                        throw new IOException(
                            "CPU Lanczos image upscale failed: "+
                            outcome.StdErr[..Math.Min(650,
                                outcome.StdErr.Length)]);
                    await VerifyPngDimensionsAsync(
                        scaled,resolution.Output,ct);
                    File.Move(scaled,destination,true);
                }
                finally
                {
                    try { if(File.Exists(scaled))File.Delete(scaled); }
                    catch(IOException) { }
                }
                try { File.Delete(temporary); } catch(IOException) { }
                log?.Invoke("Local image upscaled and saved at "+
                    resolution.Output+": "+destination);
            }
            else
            {
                File.Move(temporary,destination,true);
                log?.Invoke("Local image saved at "+
                    resolution.Output+": "+destination);
            }
            return;
        }
        throw new TimeoutException("ComfyUI generation exceeded 14 minutes.");
        }
        finally { if(_activePromptId==promptId)_activePromptId=null; }
    }
}
