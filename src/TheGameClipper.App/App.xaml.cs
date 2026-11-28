using System.IO;
using System.Windows;
using TheGameClipper.App.ViewModels;
using TheGameClipper.Core.Models;

namespace TheGameClipper.App;

public partial class App : Application
{
    public static string[] StartupPaths { get; private set; } = [];

    protected override async void OnStartup(StartupEventArgs e)
    {
        if (e.Args.Length >= 1 && e.Args[0] == "--smoke-ui")
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            try
            {
                var exitCode = await RunUiSmokeAsync(e.Args.Skip(1).FirstOrDefault());
                Shutdown(exitCode);
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"UI smoke failed: {ex}");
                Shutdown(1);
            }
            return;
        }

        StartupPaths = e.Args;
        base.OnStartup(e);
    }

    private static async Task<int> RunUiSmokeAsync(string? videoDir)
    {
        var window = new MainWindow();
        window.ShowInTaskbar = false;
        window.WindowState = WindowState.Minimized;
        window.Show();

        if (window.DataContext is not MainViewModel vm)
            throw new InvalidOperationException("MainWindow DataContext is not MainViewModel.");

        await vm.ProbeHardwareAsync();
        if (!vm.ProbeResult.FfmpegAvailable)
            throw new InvalidOperationException("FFmpeg not detected in MainViewModel.");

        if (!string.IsNullOrWhiteSpace(videoDir) && Directory.Exists(videoDir))
        {
            await vm.AddPathsAsync([videoDir]);
            if (vm.Sources.Count == 0)
                throw new InvalidOperationException("No videos loaded into MainViewModel queue.");

            vm.SelectedPreset = ContentPreset.FpsCombatAndClutches;
            vm.UserPrompt = "clip hype reactions and action, 6-14s clips, top 2";
            vm.AutoClipCommand.Execute(null);

            while (vm.IsAnalyzing)
                await Task.Delay(100);

            if (vm.TotalClipCount == 0)
                throw new InvalidOperationException("AutoClip produced 0 clips in MainViewModel.");

            vm.AddManualClipAt(4.0);
            vm.NudgeStartCommand.Execute("-1");
            vm.NudgeEndCommand.Execute("1");

            var smokeOut = Path.Combine(Path.GetTempPath(), "tgc_ui_smoke_out");
            if (Directory.Exists(smokeOut)) Directory.Delete(smokeOut, recursive: true);
            vm.OutputDirectory = smokeOut;
            foreach (var c in vm.VisibleClips) c.IsSelected = false;
            vm.VisibleClips[0].IsSelected = true;

            vm.ExportSelectedCommand.Execute(null);
            while (vm.IsExporting)
                await Task.Delay(100);

            var exported = Directory.Exists(smokeOut) ? Directory.GetFiles(smokeOut, "*.mp4").Length : 0;
            if (exported < 1)
                throw new InvalidOperationException("UI ExportSelectedCommand produced 0 MP4 files.");
        }

        window.Close();
        return 0;
    }
}
