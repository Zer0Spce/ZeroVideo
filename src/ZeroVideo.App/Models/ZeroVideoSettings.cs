using System.ComponentModel;

namespace ZeroVideo.App.Models;

public sealed class ZeroVideoSettings : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;
    private void Notify(string name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    // Hidden tab preferences are local-only. Missing entries default to visible.
    public Dictionary<string, bool> TabVisibility { get; set; } = new(StringComparer.Ordinal);
    public string ProjectsRoot { get; set; } = "";
    // Stored only in local user settings, never bundled into app builds or logs.
    public string PixabayApiKey { get; set; } = "";
    public string FfmpegPath { get; set; } = "";
    public string FfprobePath { get; set; } = "";
    public string EdgeUserDataDirectory { get; set; } = "";
    public string ChatGptUrl { get; set; } = "https://chatgpt.com/";
    public string ClipchampUrl { get; set; } = "https://app.clipchamp.com/";
    public string ClipchampLanguage { get; set; } = "English (United States)";
    public string ClipchampVoice { get; set; } = "";
    public double ClipchampPace { get; set; } = 1.0;
    // Preserve Clipchamp by default; OmniVoice is an opt-in non-commercial
    // evaluation engine (pretrained model weights are CC BY-NC 4.0).
    private string _textToSpeechEngine = "Clipchamp";
    public string TextToSpeechEngine
    {
        get => _textToSpeechEngine;
        set
        {
            if (_textToSpeechEngine == value) return;
            _textToSpeechEngine = value;
            Notify(nameof(TextToSpeechEngine));
        }
    }
    private string _omniVoiceProfileId = "";
    public string OmniVoiceProfileId
    {
        get => _omniVoiceProfileId;
        set
        {
            if (_omniVoiceProfileId == value) return;
            _omniVoiceProfileId = value;
            Notify(nameof(OmniVoiceProfileId));
        }
    }
    public double OmniVoiceSpeed { get; set; } = 1.0;
    public bool OmniVoiceNonCommercialAcknowledged { get; set; }

    public string AutomationProfilePath { get; set; } = "";
    public bool KeepBrowserOpen { get; set; } = true;
    private bool _allowRecycledIdeas;
    public bool AllowRecycledIdeas
    {
        get => _allowRecycledIdeas;
        set
        {
            if (_allowRecycledIdeas == value) return;
            _allowRecycledIdeas = value;
            Notify(nameof(AllowRecycledIdeas));
        }
    }
    // Defaults to the current known-good ChatGPT visual workflow.
    // "Local ComfyUI" and "Hybrid" opt in to a separate local backend.
    public string ImageGenerationEngine { get; set; } = "ChatGPT";
    public string LocalImageCheckpointFile { get; set; } = "sd_xl_base_1.0.safetensors";
    // Local ComfyUI image resolution; affects newly generated images only.
    // Keep Fast as the default to avoid surprising existing 8 GB GPU users.
    // Higher presets can be generated directly or upscaled on the CPU.
    public string LocalImageResolutionPreset { get; set; } = "Fast";
    // Direct: full resolution in ComfyUI (higher VRAM).
    // Upscale: render fast resolution, then Lanczos-scale final PNG with FFmpeg.
    public string LocalImageResolutionMode { get; set; } = "Direct";

    // Independent optional AI image-to-video backend. The zero-install
    // lightweight FFmpeg motion remains the safe default.
    public string AiImageAnimationEngine { get; set; } = "Camera Motion (FFmpeg)";
    // LivePortrait uses the existing ComfyUI install; no second model server.
    public double LivePortraitClipSeconds { get; set; } = 4.0;
    public int LivePortraitMaxClipsPerVideo { get; set; } = 3;
    public string LivePortraitMotionStrength { get; set; } = "Low";
    public bool LivePortraitBlink { get; set; } = true;
    // For scenes without a detectable face, preserve FFmpeg camera motion.
    public bool LivePortraitFallbackToCamera { get; set; } = true;


    // Independent YouTube Flow export settings; never mutate Long Form options.
    public string YouTubeFlowLocalImageStyle { get; set; } = "Cinematic Realistic";
    public bool YouTubeFlowExportSrt { get; set; } = true;
    public bool YouTubeFlowBurnCaptions { get; set; } = true;
    public bool YouTubeFlowAddMusic { get; set; }
    public string YouTubeFlowMusicPath { get; set; } = "";
    public double YouTubeFlowMusicDb { get; set; } = -20;
    public bool YouTubeFlowSfxHook { get; set; }

    // Independent Shorts production settings. Existing Flow defaults remain untouched.
    public string YouTubeFlowShortsLocalImageStyle { get; set; } = "Cinematic Realistic";
    public bool YouTubeFlowShortsExportSrt { get; set; } = true;
    public bool YouTubeFlowShortsBurnCaptions { get; set; } = true;
    public bool YouTubeFlowShortsAddMusic { get; set; }
    public string YouTubeFlowShortsMusicPath { get; set; } = "";
    public double YouTubeFlowShortsMusicDb { get; set; } = -20;
    public bool YouTubeFlowShortsSfxHook { get; set; }

    public string BackgroundMusicPath { get; set; } = "";
    public double BackgroundMusicDb { get; set; } = 0;

}
