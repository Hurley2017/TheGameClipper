using TheGameClipper.Core.Models;
using TheGameClipper.Core.Services;

namespace TheGameClipper.Tests;

internal static class HardwareEncoderProbeTests
{
    public static Task TestEncoderSelectionChainsAsync()
    {
        var nvencRig = new HardwareProbeResult
        {
            VerifiedEncoders = new(["av1_nvenc", "hevc_nvenc", "h264_nvenc", "libx264"], StringComparer.OrdinalIgnoreCase),
            CompiledEncoders = new(["av1_nvenc", "hevc_nvenc", "h264_nvenc", "libx264"], StringComparer.OrdinalIgnoreCase)
        };

        Assert.Equal("h264_nvenc", HardwareEncoderProbe.SelectPreferredEncoder(EncoderPreference.AutoPreferNvenc, nvencRig, true), "Auto should pick h264_nvenc");
        Assert.Equal("av1_nvenc", HardwareEncoderProbe.SelectPreferredEncoder(EncoderPreference.NvencAv1, nvencRig, true), "NvencAv1 should pick av1_nvenc");
        Assert.Equal("hevc_nvenc", HardwareEncoderProbe.SelectPreferredEncoder(EncoderPreference.NvencHevc, nvencRig, true), "NvencHevc should pick hevc_nvenc");

        var intelFallbackRig = new HardwareProbeResult
        {
            VerifiedEncoders = new(["h264_qsv", "hevc_qsv", "libx264"], StringComparer.OrdinalIgnoreCase),
            CompiledEncoders = new(["h264_nvenc", "h264_qsv", "libx264"], StringComparer.OrdinalIgnoreCase)
        };

        var chain = HardwareEncoderProbe.BuildEncoderChain(EncoderPreference.AutoPreferNvenc, intelFallbackRig, allowFallback: true);
        Assert.Equal("h264_qsv", chain[0], "Should prefer verified QSV fallback over unverified NVENC");
        Assert.True(chain.Contains("libx264"), "Fallback chain should include libx264");

        var strictChain = HardwareEncoderProbe.BuildEncoderChain(EncoderPreference.NvencH264, intelFallbackRig, allowFallback: false);
        Assert.Equal("h264_nvenc", strictChain[0], "Strict mode keeps requested encoder");
        Assert.Equal(1, strictChain.Count, "Strict mode has no fallback");

        var copyChain = HardwareEncoderProbe.BuildEncoderChain(EncoderPreference.StreamCopy, intelFallbackRig, allowFallback: true);
        Assert.Equal("copy", copyChain[0], "StreamCopy selects copy");

        return Task.CompletedTask;
    }

    public static Task TestFfmpegCommandBuildersAsync()
    {
        var settings = new ExportSettings
        {
            EncoderPreference = EncoderPreference.NvencH264,
            NvencPreset = NvencPreset.P5,
            QualityCq = 18,
            UseHardwareDecode = true,
            EnableNvencSpatialTemporalAq = true,
            AspectMode = OutputAspectMode.Original
        };

        var args = VideoClipExporter.BuildFfmpegClipArguments(
            "input.mp4",
            "out.mp4",
            12.5,
            15.0,
            "h264_nvenc",
            settings,
            useCudaDecode: VideoClipExporter.ShouldTryCudaHwDecode("h264_nvenc", settings));

        var joined = string.Join(" ", args);
        Assert.Contains("-hwaccel cuda -hwaccel_output_format cuda", joined, "CUDA decode flags");
        Assert.Contains("-c:v h264_nvenc", joined, "NVENC encoder");
        Assert.Contains("-preset p5", joined, "NVENC preset");
        Assert.Contains("-tune hq", joined, "NVENC tune");
        Assert.Contains("-rc vbr -cq 18", joined, "NVENC CQ");
        Assert.Contains("-spatial-aq 1 -temporal-aq 1", joined, "NVENC AQ");

        // Vertical blur should disable CUDA zero-copy surface lock so CPU filter graph runs safely.
        settings.AspectMode = OutputAspectMode.Vertical9x16Blur;
        Assert.False(VideoClipExporter.ShouldTryCudaHwDecode("av1_nvenc", settings), "Vertical filter disables CUDA surface lock");
        var vertArgs = string.Join(" ", VideoClipExporter.BuildFfmpegClipArguments("in.mkv", "vert.mp4", 0, 10, "av1_nvenc", settings, useCudaDecode: false));
        Assert.Contains("boxblur=luma_radius=24", vertArgs, "Vertical 9:16 blur filter present");
        Assert.Contains("-c:v av1_nvenc", vertArgs, "AV1 NVENC selected");

        var copyArgs = string.Join(" ", VideoClipExporter.BuildFfmpegClipArguments("in.mp4", "copy.mp4", 5, 10, "copy", settings));
        Assert.Contains("-c copy", copyArgs, "Stream copy mode");

        return Task.CompletedTask;
    }

    public static async Task TestLiveHardwareProbeAsync()
    {
        var probe = await new HardwareEncoderProbe().ProbeAsync();
        Assert.True(probe.FfmpegAvailable, "ffmpeg.exe should be detected on this Windows machine");
        Assert.True(probe.FfprobeAvailable, "ffprobe.exe should be detected on this Windows machine");
        Assert.True(probe.VerifiedEncoders.Contains("libx264"), "libx264 should verify cleanly");
        Assert.True(probe.Gpus.Count > 0, "Registry GPU detection should find at least one GPU adapter");
        Console.WriteLine($"    Probe detected GPUs: {string.Join(", ", probe.Gpus.Select(g => g.Name))}");
        Console.WriteLine($"    Verified encoders: {string.Join(", ", probe.VerifiedEncoders)}");
    }
}
