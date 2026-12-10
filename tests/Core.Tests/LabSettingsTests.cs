using System.Diagnostics;
using System.Text;
using DelayMeasure.Client;
using DelayMeasure.Core;
using DelayMeasure.Protocol;
using DelayMeasure.WindowsAudio;
using Xunit;

namespace DelayMeasure.Core.Tests;

public sealed class LabSettingsTests : IDisposable
{
    private readonly string home = Directory.CreateTempSubdirectory("dlm-settings-test-").FullName;
    private const string Server = "wss://saved.example/";
    private static readonly SavedEndpoint Microphone = new("{capture-endpoint-01}", "Test input");
    private static readonly SavedEndpoint Speaker = new("{render-endpoint-02}", "Test output");

    private SettingsStore Store => new(Path.Combine(home, "DelayMeter"));

    [Fact]
    public void LiveVoiceAndPlaybackSettingsSurviveRoleSwitchesIndependently()
    {
        var store = Store;
        var cable = new SavedEndpoint("cable-mic", "CABLE Output (VB-Audio Virtual Cable)");
        var playback = new SenderSettings(cable, new("cable-out", "CABLE Input"), "playback", 15, 5, 2000,
            new("old.wav", "old-hash"));
        // A pre-existing digital profile still works, but cannot supply the live microphone.
        store.Save(new("a", Server, playback));
        var old = store.Load();
        Assert.Null(old.LastSenderMode);
        Assert.Equal(playback, old.SenderFor("playback"));
        var manual = Menu.SelectManual(old, [new(cable.Id, cable.Name), new(Microphone.Id, Microphone.Name)],
            change: false, (devices, previous) =>
            {
                Assert.Null(previous);
                Assert.Equal(Microphone.Id, Assert.Single(devices).Id);
                return Microphone;
            });
        store.Save(old.WithSender(manual));
        store.Save(store.Load() with { Role = "b", B = Speaker });
        var b = store.Load();
        Assert.Equal("b", b.Role);
        Assert.Equal("manual", b.LastSenderMode);
        Assert.Equal(playback, b.SenderFor("playback"));
        var reused = Menu.SelectManual(b, [new(Microphone.Id, Microphone.Name)], change: false,
            (_, _) => throw new InvalidOperationException("The saved physical microphone should be reused."));
        store.Save(b.WithSender(reused));
        var a = store.Load();
        Assert.Equal("a", a.Role);
        Assert.Equal(Speaker, a.B);
        Assert.Equal(manual, a.SenderFor("manual"));
        Assert.Equal(3, manual.Rounds);
        Assert.Null(manual.Output);
        Assert.Null(manual.Wave);
        Assert.False(File.Exists(store.WavePath));
        var options = Menu.SenderOptions(manual, store.Reports, null);
        Assert.Equal("manual", options.Mode);
        Assert.Null(options.PlaybackDevice);
        Assert.Null(options.VolumePercent);
        Assert.Null(options.PlaybackWaveSha256);

        store.Save(a.WithSender(playback));
        var both = store.Load();
        Assert.Equal("playback", both.LastSenderMode);
        Assert.Equal(manual, both.SenderFor("manual"));
        Assert.Equal(Speaker, both.B);

        Assert.Throws<InvalidOperationException>(() => Menu.SelectManual(both, [new(cable.Id, cable.Name)],
            change: false, (_, _) => throw new Exception("A virtual cable should not be offered.")));
    }

    [Fact]
    public async Task ConfigurationAndProtectedTokenSurviveNewProcesses()
    {
        var store = Store;
        var expected = new LabSettings("a", Server, new(Microphone, Speaker, "playback", 50, 3, 1500, null), Speaker);
        store.Save(expected);
        string token = Wire.NewSecret();
        store.SetToken(token);
        Assert.Equal(expected, Store.Load());
        Assert.Equal((new Uri(Server), token), Store.Connection(environment: _ => null));
        string plain = File.ReadAllText(Path.Combine(home, "DelayMeter", "settings.json"));
        Assert.Contains(Microphone.Id, plain);
        Assert.DoesNotContain(token, plain);
        string blob = Path.Combine(home, "DelayMeter", "token.dpapi");
        Assert.DoesNotContain(token, Encoding.UTF8.GetString(File.ReadAllBytes(blob)));

        var first = await Cli(["config", "show"]);
        var second = await Cli(["config", "show"]);
        Assert.Equal(first, second);
        Assert.Equal(0, second.Exit);
        Assert.Contains(Server, second.Output);
        Assert.Contains(Microphone.Id, second.Output);
        Assert.Contains("present (Windows DPAPI)", second.Output);
        Assert.DoesNotContain(token, second.Output);
        Assert.DoesNotContain(token, second.Error);

        byte[] cipher = File.ReadAllBytes(blob);
        cipher[^1] ^= 1;
        File.WriteAllBytes(blob, cipher);
        Assert.Throws<InvalidDataException>(() => Store.Connection(environment: _ => null));
    }

    [Fact]
    public void EnvironmentOverridesSavedValuesAndTokenCanBeChangedOrRevoked()
    {
        var store = Store;
        store.Save(new("b", Server, B: Speaker));
        store.SetToken("old-secret");
        store.SetToken("new-secret");
        Assert.Equal("new-secret", Store.Connection(environment: _ => null).Token);

        var environment = new Dictionary<string, string>
        {
            ["DLM_SERVER"] = "ws://localhost:5000",
            ["DLM_TOKEN"] = "process-secret"
        };
        (Uri uri, string token) = Store.Connection(environment: name => environment.GetValueOrDefault(name));
        Assert.Equal(new Uri("ws://localhost:5000"), uri);
        Assert.Equal("process-secret", token);
        store.RevokeToken();
        Assert.False(Store.HasToken);
        Assert.Throws<ArgumentException>(() => Store.Connection(environment: _ => null));
        Assert.Equal(token, Store.Connection(environment: name => environment.GetValueOrDefault(name)).Token);
    }

    [Fact]
    public void CleanProfileRequiresExplicitServerAndToken()
    {
        Assert.Null(ReleaseDefaults.Server);
        Assert.Null(ReleaseDefaults.Token);
        var noServer = Assert.Throws<ArgumentException>(() => Store.Connection(environment: _ => null));
        Assert.Contains("DLM_SERVER", noServer.Message);
        var noToken = Assert.Throws<ArgumentException>(() =>
            Store.Connection(environment: name => name == "DLM_SERVER" ? Server : null));
        Assert.Contains("DLM_TOKEN", noToken.Message);
    }

    [Fact]
    public void DeviceSelectionRemainsStableWhenEnumerationChangesAndMissingDeviceFails()
    {
        Store.Save(new("b", Server, B: Speaker));
        var saved = Store.Load().B!;
        AudioEndpoint replacement = new("{different}", Speaker.Name);
        AudioEndpoint original = new(Speaker.Id, "Same device renamed");
        Assert.Equal(original, saved.Resolve([replacement, original]));
        var error = Assert.Throws<InvalidOperationException>(() => saved.Resolve([replacement]));
        Assert.Contains("setup", error.Message);
        Assert.Contains(Speaker.Name, error.Message);
    }

    [Fact]
    public void ImportedTestWaveCanBeValidatedAndReusedAfterReload()
    {
        var store = Store;
        Directory.CreateDirectory(Path.GetDirectoryName(store.WavePath)!);
        var (source, _) = SyntheticSpeech.Create(distorted: false);
        var samples = new float[SyntheticSpeech.SourceRate * 4];
        source.CopyTo(samples, SyntheticSpeech.SourceRate / 2);
        RecordingFiles.WriteWave(store.WavePath, samples, SyntheticSpeech.SourceRate);
        var wave = SetupAudio.Validate(store.WavePath, TestContext.Current.CancellationToken);
        store.Save(new("a", Server, new(Microphone, Speaker, "playback", 50, 3, 1500, wave)));
        SavedWave saved = Assert.IsType<SavedWave>(Store.Load().A?.Wave);
        Assert.Equal(store.WavePath, saved.Path);
        using var player = new LabPlayback(saved.Path, 50);
        Assert.Equal(saved.Sha256, player.WaveSha256);

        var silent = Path.Combine(home, "silent.wav");
        RecordingFiles.WriteWave(silent, new float[32_000], 16000);
        Assert.Throws<InvalidDataException>(() => SetupAudio.Validate(silent, TestContext.Current.CancellationToken));
        var tooShort = Path.Combine(home, "short.wav");
        RecordingFiles.WriteWave(tooShort, new float[16_000], 16000);
        Assert.Throws<ArgumentException>(() => SetupAudio.Validate(tooShort, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task ProtectedTrustCanBeRevokedAndResetKeepsAudioAndReports()
    {
        var store = Store;
        store.Save(new("b", Server, B: Speaker));
        var peer = new TrustedPeer("trusted-a", Server, Wire.NewSecret());
        store.SavePeers("b", [peer]);
        Assert.Equal(peer, TrustedPeer.Select(Store.Peers("b"), new(Server), null));
        Assert.Empty(Store.Peers("a"));
        Assert.DoesNotContain(peer.Secret, Encoding.UTF8.GetString(
            File.ReadAllBytes(Path.Combine(home, "DelayMeter", "trust-b.dpapi"))));
        Assert.Throws<ArgumentException>(() => TrustedPeer.Select(Store.Peers("b"), new("wss://another.example/"), null));
        var list = await Cli(["trust", "list"]);
        Assert.Contains(peer.Name, list.Output);
        Assert.DoesNotContain(peer.Secret, list.Output);
        Assert.Equal(0, (await Cli(["trust", "revoke", peer.Name])).Exit);
        Assert.Null(TrustedPeer.Select(Store.Peers("b"), new(Server), null));
        Assert.Throws<ArgumentException>(() => TrustedPeer.Select(Store.Peers("b"), new(Server), peer.Name));

        Directory.CreateDirectory(Path.GetDirectoryName(store.WavePath)!);
        File.WriteAllText(store.WavePath, "test marker");
        Directory.CreateDirectory(store.Reports);
        store.SetToken(Wire.NewSecret());
        store.Reset();
        Assert.Equal(new LabSettings(), Store.Load());
        Assert.False(Store.HasToken);
        Assert.True(File.Exists(store.WavePath));
        Assert.True(Directory.Exists(store.Reports));
    }

    [Fact]
    public async Task NoArgumentsOpensMenuWithoutSetupOrCredentials()
    {
        var result = await Cli([], "0\n");
        Assert.Equal(0, result.Exit);
        Assert.Contains("DISCORD LATENCY METER", result.Output);
        Assert.Contains("1. Измерить задержку моего голоса", result.Output);
        Assert.Contains("2. Измерить задержку собеседника", result.Output);
        Assert.DoesNotContain("Номер устройства", result.Output);
        Assert.DoesNotContain("Введите токен", result.Output);
        Assert.Empty(result.Error);
    }

    [Fact]
    public async Task ReceiverFirstRunSavesEndpointWithoutPairingOrTokenWhenRenderDeviceIsAvailable()
    {
        var devices = WasapiProbe.List(ProbeMode.Loopback);
        if (devices.Count == 0)
        {
            var empty = await Cli([], "4\n3\n0\n");
            Assert.Contains("Подключите или включите", empty.Output);
            return;
        }
        var result = await Cli([], "4\n3\n\n0\n");
        Assert.Equal(0, result.Exit);
        Assert.Contains("Настройки сохранены", result.Output);
        Assert.Equal(devices[0].Id, Store.Load().B?.Id);
        Assert.Null(Store.Load().Server);
        Assert.False(Store.HasToken);
        var reopened = await Cli([], "0\n");
        Assert.DoesNotContain("Настройка:", reopened.Output);
    }

    [Fact]
    public async Task BothShortAndLegacyCommandsRequireConsentBeforeConfigurationOrAudio()
    {
        foreach (string[] args in new string[][] {
            ["lab-agent", "--save-audio"], ["lab", "--save-audio"],
            ["lab-agent", "b", "1", "--save-audio"], ["lab", "a", "1", "--save-audio"] })
        {
            var result = await Cli(args);
            Assert.Equal(1, result.Exit);
            Assert.Contains("requires --consent", result.Error);
            Assert.Empty(result.Output);
        }
        Assert.False(Directory.Exists(Store.Reports));
        var oldHelp = await Cli(["help", "lab-agent"]);
        Assert.Equal(0, oldHelp.Exit);
        Assert.Contains("b <loopback-number|ID>", oldHelp.Output);
    }

    public void Dispose() => Directory.Delete(home, recursive: true);

    private async Task<(int Exit, string Output, string Error)> Cli(string[] args, string? input = null)
    {
        var start = new ProcessStartInfo("dotnet") { UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, StandardOutputEncoding = Encoding.UTF8 };
        start.ArgumentList.Add("exec");
        start.ArgumentList.Add("--runtimeconfig");
        start.ArgumentList.Add(typeof(LabSettingsTests).Assembly.Location.Replace(".dll", ".runtimeconfig.json"));
        start.ArgumentList.Add("--depsfile");
        start.ArgumentList.Add(typeof(LabSettingsTests).Assembly.Location.Replace(".dll", ".deps.json"));
        start.ArgumentList.Add(typeof(LabSettings).Assembly.Location);
        foreach (var arg in args)
            start.ArgumentList.Add(arg);
        start.Environment["LOCALAPPDATA"] = home;
        foreach (string variable in new[] { "DLM_SERVER", "DLM_TOKEN", "DLM_LAB_CODE" })
            start.Environment.Remove(variable);
        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        if (input is not null)
            await process.StandardInput.WriteAsync(input);
        process.StandardInput.Close();
        await process.WaitForExitAsync(TestContext.Current.CancellationToken);
        return (process.ExitCode, await output, await error);
    }
}
