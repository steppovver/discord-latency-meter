using DelayMeasure.Core;
using DelayMeasure.WindowsAudio;

namespace DelayMeasure.Client;

internal static class LabControl
{
    public static async Task<int> Run(string mic, string output, string path, int volume, string root, CancellationToken token)
    {
        string capture = Program.Endpoint(ProbeMode.Capture, mic);
        string render = Program.Endpoint(ProbeMode.Loopback, output);
        using var player = new LabPlayback(path, volume);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        var audio = new LabAudio();
        var epoch = new ClientClockEpoch(Guid.NewGuid());
        var aReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var bReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var a = audio.Capture(ProbeMode.Capture, capture, epoch, () => aReady.TrySetResult(), null, stop.Token, true);
        var b = audio.Capture(ProbeMode.Loopback, render, epoch, () => bReady.TrySetResult(), null, stop.Token, true);
        try
        {
            var ready = Task.WhenAll(aReady.Task, bReady.Task);
            if (await Task.WhenAny(ready, a, b) != ready && !ready.IsCompleted)
            {
                var early = a.IsCompleted ? a : b;
                await early;
                throw new InvalidOperationException("A capture stopped before both endpoints were ready.");
            }
            await ready.WaitAsync(stop.Token);
            await player.Play(render, stop.Token);
            if (a.IsCompleted)
                throw new InvalidOperationException("Playback did not finish inside the microphone capture window.");
            await Task.WhenAll(a, b);
            Guid run = Guid.NewGuid(), trial = Guid.NewGuid();
            Console.WriteLine($"A capture: {DiagnosticAudio.Save(root, run, trial, "a", await a,
                playbackWaveSha256: player.WaveSha256, playbackVolumePercent: volume)}");
            Console.WriteLine($"B render loopback: {DiagnosticAudio.Save(root, run, trial, "b", await b)}");
            return 0;
        }
        finally
        {
            await stop.CancelAsync();
            await Clear(a);
            await Clear(b);
        }

        static async Task Clear(Task<AudioRecording> captureTask)
        {
            try { (await captureTask).ClearAudio(); }
            catch (Exception) when (!captureTask.IsCompletedSuccessfully) { }
        }
    }
}
