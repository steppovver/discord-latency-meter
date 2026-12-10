using System.Diagnostics;
using System.Net;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using DelayMeasure.Client;
using DelayMeasure.Protocol;
using DelayMeasure.WindowsAudio;
using Xunit;

namespace DelayMeasure.Core.Tests;

public sealed class LabTests
{
    [Fact]
    public async Task TrustedPairRunsThreeTrialsAndNeverCapturesWhileWaiting()
    {
        await using var test = await LocalLab.Start();
        var (source, receiver) = SyntheticSpeech.Create(distorted: true);
        var a = new SyntheticAudio(SyntheticSpeech.SourceRate, _ => source, TimeSpan.FromSeconds(2.4));
        var b = new SyntheticAudio(SyntheticSpeech.ReceiverRate, _ => receiver, TimeSpan.FromSeconds(3.7));
        var peer = new TrustedPeer("B", test.Address.AbsoluteUri, Wire.NewSecret());
        var output = new PairingOutput();
        using var controllerLog = new StringWriter();
        var agent = test.Run(b, output).Receiver("b-test", test.Token, test.Root, peer with { Name = "A" }, test.Root);
        await output.TrustedReady.Task.WaitAsync(test.Token);
        await test.Denied("a", test.Access, HttpStatusCode.Forbidden);
        await test.Denied("a", peer.Locator, HttpStatusCode.Forbidden);
        await test.Denied("a", peer.Proof(Wire.NewSecret()), HttpStatusCode.Forbidden);
        Assert.False(output.Code.Task.IsCompleted);
        Assert.Equal(0, b.Starts);
        Assert.Equal(0, a.Starts);

        var options = new LabOptions("playback", 3, test.Root, 500, "local test", 50)
        { SaveAudio = true, PlaybackWaveSha256 = new string('A', 64) };
        Assert.Equal(0, await test.Run(a, controllerLog).Sender(null, "a-test", options,
            _ => Task.CompletedTask, test.Token, peer));
        Assert.Equal(0, await agent);
        Assert.Equal(3, a.Starts);
        Assert.Equal(3, b.Starts);
        Assert.Equal(6, Directory.GetFiles(test.Root, "*.wav", SearchOption.AllDirectories).Length);

        using var results = test.Results();
        string json = results.RootElement.GetRawText();
        foreach (string secret in new[] { test.Access, peer.Secret, peer.Locator })
        {
            Assert.DoesNotContain(secret, json);
            Assert.DoesNotContain(secret, controllerLog.ToString());
        }
        Assert.Equal(options.PlaybackWaveSha256, results.RootElement.GetProperty("playbackWaveSha256").GetString());
        using var latest = new StringWriter();
        Assert.Equal(0, LatestReport.Print(test.Root, latest));
        Assert.Contains("3/3 attempts started, 3 completed", latest.ToString());
        Assert.Contains("results.json", latest.ToString());
        Assert.Contains("receiver.json", latest.ToString());
        Assert.Contains("-b.wav", latest.ToString());
    }

    [Fact]
    public async Task TrustedRendezvousRejectsForgedProofAndRefusesCodeReplay()
    {
        await using var test = await LocalLab.Start();
        var peer = new TrustedPeer("B", test.Address.AbsoluteUri, Wire.NewSecret());
        string nonce = Wire.NewSecret();
        string join = peer.JoinCode(nonce);
        using var forged = await test.Register(peer.Locator, nonce, Wire.NewSecret(), Wire.NewSecret());
        Assert.Null((await test.Read(forged)).Text);
        var error = await Assert.ThrowsAsync<LabException>(() => TrustedPair.Discover(test.Address, test.Access, peer, test.Token));
        Assert.Equal("TrustedPeerVerificationFailed", error.Code);
        await test.Denied("a", join, HttpStatusCode.Forbidden);

        // A second independent enrollment can proceed without using the forged slot.
        peer = peer with { Secret = Wire.NewSecret() };
        join = peer.JoinCode(nonce);
        using var b = await test.Register(peer.Locator, nonce, peer.Proof(nonce), join);
        Assert.Null((await test.Read(b)).Text);
        Assert.Equal(join, await TrustedPair.Discover(test.Address, test.Access, peer, test.Token));
        await test.Denied("a", peer.Proof(nonce), HttpStatusCode.Forbidden);
        using var a = await test.Connect("a", join);
        Assert.Equal("welcome", (await test.Read(a)).Kind);
        await test.Denied("a", join, HttpStatusCode.Forbidden);
        Assert.Equal("error", (await test.Send(a, new("lab-start", TrialId: Guid.NewGuid()))).Kind);
    }

    [Fact]
    public async Task KestrelRejectsOutsiderWrongProtocolAndCrossTrialMessages()
    {
        await using var test = await LocalLab.Start();
        using var b = await test.Connect("b");
        var welcome = await test.Read(b);
        Assert.NotEmpty(welcome.Text!);
        Assert.Equal("ok", (await test.Send(b, new("lab-prepare", Build: LabReport.Build))).Kind);
        Assert.Equal("waiting", (await test.Send(b, new("lab-status"))).Kind);
        Assert.Equal("error", (await test.Send(b, new("lab-start", TrialId: Guid.NewGuid()))).Kind);
        await test.Denied("a", null, HttpStatusCode.Forbidden);
        await test.Denied("a", Wire.NewSecret(), HttpStatusCode.Forbidden);
        await test.Denied("a", welcome.Text, HttpStatusCode.UpgradeRequired, Wire.Subprotocol);
        await test.Denied("a", welcome.Text, HttpStatusCode.Unauthorized, access: Wire.NewSecret());
        using var a = await test.Connect("a", welcome.Text);
        var joined = await test.Read(a);
        Assert.Equal(welcome.RunId, joined.RunId);
        Assert.Equal(welcome.Epoch, joined.Epoch);
        Assert.Null(joined.Text);
        await test.Denied("a", welcome.Text, HttpStatusCode.Forbidden);
        Guid first = Guid.NewGuid(), second = Guid.NewGuid();
        await CompleteRejected(first);
        Assert.Equal("error", (await test.Send(a, new("lab-start", TrialId: first))).Kind);
        await CompleteRejected(second);
        Assert.Equal("ok", (await test.Send(a, new("lab-end"))).Kind);
        Assert.Equal("ended", (await test.Send(b, new("lab-status"))).Kind);
        Assert.Equal("ok", (await test.Send(b, new("lab-ack"))).Kind);
        b.Abort();
        Assert.Equal("acknowledged", (await test.Send(a, new("lab-status"))).Kind);

        async Task CompleteRejected(Guid id)
        {
            Assert.Equal("ok", (await test.Send(a, new("lab-start", TrialId: id))).Kind);
            Assert.Equal(id, (await test.Send(b, new("lab-status"))).TrialId);
            Assert.Equal("error", (await test.Send(b, new("ready", TrialId: Guid.NewGuid()))).Kind);
            Assert.Equal("error", (await test.Send(b, new("result", TrialId: id))).Kind);
            Assert.Equal("ok", (await test.Send(b, new("ready", TrialId: id))).Kind);
            Assert.Equal("ok", (await test.Send(a, new("closed", TrialId: id))).Kind);
            Assert.Equal("ok", (await test.Send(b, new("closed", TrialId: id))).Kind);
            Assert.Equal("ok", (await test.Send(a, new("source-rejected", Text: "InsufficientSourceActivity", TrialId: id))).Kind);
            Assert.Equal("source-rejected", (await test.Send(b, new("reference", TrialId: id))).Kind);
            Assert.Equal("ok", (await test.Send(b, new("result", Text: "Rejected", TrialId: id,
                Receiver: new(LabReport.Build, null, new("SourceRejected"), null)))).Kind);
            Assert.Equal("SourceRejected", (await test.Send(a, new("status", TrialId: id))).Receiver?.Dsp?.Status);
            Assert.Equal("ok", (await test.Send(a, new("lab-finish", TrialId: id))).Kind);
            Assert.Equal("error", (await test.Send(b, new("reference", TrialId: id))).Kind);
        }
    }

    [Theory]
    [InlineData("playback", "Matched")]
    [InlineData("manual", "Matched")]
    [InlineData("manual", "SourceRejected")]
    [InlineData("manual", "WeakMatch")]
    public async Task LobbyApprovedClientsRunLabAndBReceivesSummary(string mode, string expectedDsp)
    {
        await using var test = await LocalLab.Start();
        using var sender = await test.OpenLobby(true);
        using var receiver = await test.OpenLobby(false);
        var (source, rendered) = SyntheticSpeech.Create(distorted: true);
        if (expectedDsp == "SourceRejected")
            Array.Clear(source);
        if (expectedDsp == "WeakMatch")
            Array.Clear(rendered);
        var a = new SyntheticAudio(SyntheticSpeech.SourceRate, _ => source, TimeSpan.FromSeconds(2.4));
        var b = new SyntheticAudio(SyntheticSpeech.ReceiverRate, _ => rendered, TimeSpan.FromSeconds(3.7));
        using var aOutput = new StringWriter();
        using var bOutput = new StringWriter();

        Assert.Equal("lobby-waiting", (await receiver.Send(new("lobby-register", Text: "Home B"), test.Token)).Kind);
        var target = Assert.Single((await sender.Send(new("lobby-list"), test.Token)).Lobby!);
        Assert.Equal("Home B", target.Name);
        var request = await sender.Send(new("lobby-request", Text: "Home A", RunId: target.Id), test.Token);
        Assert.Equal("lobby-pending", request.Kind);
        Assert.NotEqual(Guid.Empty, request.RunId);
        var offer = await receiver.Send(new("lobby-status"), test.Token);
        Assert.Equal(("lobby-offer", "Home A", request.RunId), (offer.Kind, offer.Text, offer.RunId));
        Assert.Equal("error", (await sender.Send(new("lab-start", TrialId: Guid.NewGuid()), test.Token)).Kind);
        Assert.Equal("error", (await sender.Send(new("lobby-accept", RunId: offer.RunId), test.Token)).Kind);
        Assert.Equal("error", (await receiver.Send(new("lobby-accept", RunId: Guid.NewGuid()), test.Token)).Kind);
        Assert.Equal("error", (await receiver.Send(new("lab-prepare", Build: LabReport.Build), test.Token)).Kind);
        Assert.Equal(0, a.Starts);
        Assert.Equal(0, b.Starts);

        var bAdmission = receiver.Admit(await receiver.Send(new("lobby-accept", RunId: offer.RunId), test.Token));
        var aAdmission = sender.Admit(await sender.Send(new("lobby-status"), test.Token));
        Assert.Equal(aAdmission.Welcome.RunId, bAdmission.Welcome.RunId);
        Assert.Equal(request.RunId, aAdmission.Welcome.RunId);
        var bRun = new LabRun(test.Address, test.Access, b, bOutput, _ => { }, "SyntheticTest", russian: true)
            .Receiver("B", test.Token, reportRoot: test.Root, admission: bAdmission);
        int rounds = expectedDsp == "Matched" ? 3 : 1;
        int countdowns = 0, playbacks = 0;
        var aRun = new LabRun(test.Address, test.Access, a, aOutput, _ => countdowns++, "SyntheticTest", russian: true)
            .Sender(null, "A", new(mode, rounds, test.Root, 500,
                    mode == "playback" ? "Synthetic output" : null, mode == "playback" ? 15 : null),
                mode == "playback" ? _ => { playbacks++; return Task.CompletedTask; } : null,
                test.Token, admission: aAdmission);
        Assert.Equal(new[] { 0, 0 }, await Task.WhenAll(aRun, bRun));
        Assert.Equal(rounds, a.Starts);
        Assert.Equal(rounds, b.Starts);
        Assert.Equal(rounds, countdowns);
        Assert.Equal(mode == "playback" ? rounds : 0, playbacks);
        int matched = expectedDsp == "Matched" ? rounds : 0;
        Assert.Contains($"DSP: {matched}/{rounds}", aOutput.ToString());
        Assert.Contains($"DSP: {matched}/{rounds}", bOutput.ToString());
        if (mode == "manual")
        {
            Assert.Contains("Говорите примерно 3–4 секунды", aOutput.ToString());
            Assert.Contains("Говорите сейчас.", aOutput.ToString());
            Assert.DoesNotContain("Воспроизведение тестовой фразы.", aOutput.ToString());
        }
        Assert.Empty(Directory.GetFiles(test.Root, "*.wav", SearchOption.AllDirectories));
        using var results = test.Results();
        Assert.Equal(1, results.RootElement.GetProperty("schemaVersion").GetInt32());
        Assert.Equal("SyntheticTest", results.RootElement.GetProperty("audioOrigin").GetString());
        Assert.Equal("Completed", results.RootElement.GetProperty("status").GetString());
        Assert.Equal(rounds, results.RootElement.GetProperty("trials").GetArrayLength());
        foreach (var trial in results.RootElement.GetProperty("trials").EnumerateArray())
        {
            var outcome = trial.GetProperty("outcome");
            Assert.Equal(expectedDsp, outcome.GetProperty("dspStatus").GetString());
            if (matched == 0)
            {
                Assert.Equal(JsonValueKind.Null, outcome.GetProperty("acceptedDelay").ValueKind);
                Assert.Equal(JsonValueKind.Null, outcome.GetProperty("diagnosticDelay").ValueKind);
                string reason = expectedDsp == "SourceRejected" ? "InsufficientSourceActivity" : expectedDsp;
                Assert.Contains(reason, aOutput.ToString());
                Assert.Contains(reason, bOutput.ToString());
            }
        }
        using var bReport = JsonDocument.Parse(File.ReadAllText(Assert.Single(Directory.GetFiles(test.Root, "receiver.json", SearchOption.AllDirectories))));
        Assert.Equal(matched, bReport.RootElement.GetProperty("summary").GetProperty("matched").GetInt32());
        Assert.Equal(rounds, bReport.RootElement.GetProperty("summary").GetProperty("attempts").GetInt32());
        Assert.Contains("Accepted latency measurements", File.ReadAllText(
            Assert.Single(Directory.GetFiles(test.Root, "summary.md", SearchOption.AllDirectories))));
    }

    [Fact]
    public async Task LobbyReservesReceiverForOneSenderAndHandlesRefusalAndReconnect()
    {
        await using var test = await LocalLab.Start();
        using var b = await test.OpenLobby(false);
        using var other = await test.OpenLobby(false);
        using var first = await test.OpenLobby(true);
        using var second = await test.OpenLobby(true);
        await b.Send(new("lobby-register", Text: "First B"), test.Token);
        await other.Send(new("lobby-register", Text: "Second B"), test.Token);
        var list = (await first.Send(new("lobby-list"), test.Token)).Lobby!;
        Assert.Equal(new[] { "First B", "Second B" }, list.Select(x => x.Name));
        var target = list[0];
        var request = new Message("lobby-request", Text: "Test A", RunId: target.Id);
        var replies = await Task.WhenAll(first.Send(request, test.Token), second.Send(request, test.Token));
        Assert.Single(replies, r => r.Kind == "lobby-unavailable");
        var won = Assert.Single(replies, r => r.Kind == "lobby-pending");
        var winner = replies[0] == won ? first : second;
        var loser = winner == first ? second : first;
        Assert.Equal("lobby-declined", (await b.Send(new("lobby-decline", RunId: won.RunId), test.Token)).Kind);
        Assert.Equal("lobby-declined", (await winner.Send(new("lobby-status"), test.Token)).Kind);
        Assert.Equal("lobby-pending", (await loser.Send(request, test.Token)).Kind);
        b.Dispose();
        Message disconnected;
        do
        {
            await Task.Delay(50, test.Token);
            disconnected = await loser.Send(new("lobby-status"), test.Token);
        } while (disconnected.Kind == "lobby-pending");
        Assert.Equal("lobby-disconnected", disconnected.Kind);
        using var reopened = await test.OpenLobby(false);
        await reopened.Send(new("lobby-register", Text: "First B"), test.Token);
        var reconnected = (await first.Send(new("lobby-list"), test.Token)).Lobby!.First();
        Assert.Equal(target.Name, reconnected.Name);
        Assert.NotEqual(target.Id, reconnected.Id);
        Assert.Equal("lobby-unavailable", (await first.Send(request, test.Token)).Kind);
        Assert.Equal("lobby-pending", (await first.Send(request with { RunId = reconnected.Id }, test.Token)).Kind);
    }

    [Fact]
    public async Task LobbyExpiresUnansweredOfferAndRejectsLateConsent()
    {
        await using var test = await LocalLab.Start();
        using var b = await test.OpenLobby(false);
        using var a = await test.OpenLobby(true);
        await b.Send(new("lobby-register", Text: "Timeout B"), test.Token);
        Guid target = Assert.Single((await a.Send(new("lobby-list"), test.Token)).Lobby!).Id;
        var request = await a.Send(new("lobby-request", Text: "Timeout A", RunId: target), test.Token);
        Message state;
        do
        {
            await Task.Delay(200, test.Token);
            await b.Send(new("lobby-status"), test.Token);
            state = await a.Send(new("lobby-status"), test.Token);
        } while (state.Kind == "lobby-pending");
        Assert.Equal("lobby-expired", state.Kind);
        Assert.Equal("error", (await b.Send(new("lobby-accept", RunId: request.RunId), test.Token)).Kind);
        Assert.Equal(target, Assert.Single((await a.Send(new("lobby-list"), test.Token)).Lobby!).Id);
    }

    [Theory]
    [InlineData("manual")]
    [InlineData("playback")]
    public async Task TwoActualLabClientsRunSyntheticAudioAndContinueAfterDspRejection(string mode)
    {
        await using var test = await LocalLab.Start();
        var (source, receiver) = SyntheticSpeech.Create(distorted: true);
        var a = new SyntheticAudio(SyntheticSpeech.SourceRate, _ => source, TimeSpan.FromSeconds(2.4));
        var b = new SyntheticAudio(SyntheticSpeech.ReceiverRate, i => i == 1 ? [] : receiver, TimeSpan.FromSeconds(3.7));
        var output = new PairingOutput();
        bool save = mode == "playback";
        var agent = test.Run(b, output).Receiver("b-test", test.Token, test.Root);
        string code = await output.Code.Task.WaitAsync(test.Token);
        Assert.Equal(0, b.Starts);
        int plays = 0;
        using var controllerLog = new StringWriter();
        Func<CancellationToken, Task>? playback = mode == "manual" ? null : _ =>
        {
            Assert.Equal(plays + 1, a.Starts);
            plays++;
            return Task.CompletedTask;
        };
        int result = await test.Run(a, controllerLog, _ => Assert.Equal(a.Starts + 1, b.Starts))
            .Sender(code, "a-test", new LabOptions(mode, 2, test.Root, 500, mode == "playback" ? "test speakers" : null, null)
                { SaveAudio = save },
                playback, test.Token);
        Assert.Equal(0, result);
        Assert.Equal(0, await agent);
        Assert.Equal(mode == "manual" ? 0 : 2, plays);
        string json = File.ReadAllText(Directory.GetFiles(test.Root, "results.json", SearchOption.AllDirectories).Single());
        using var document = JsonDocument.Parse(json);
        var run = document.RootElement;
        Assert.Equal("Completed", run.GetProperty("status").GetString());
        var trials = run.GetProperty("trials");
        Assert.Equal(2, trials.GetArrayLength());
        Assert.NotEqual(trials[0].GetProperty("trialId").GetGuid(), trials[1].GetProperty("trialId").GetGuid());
        Assert.Equal("NoReceiverAudio", trials[0].GetProperty("outcome").GetProperty("dspStatus").GetString());
        Assert.Equal("Matched", trials[1].GetProperty("outcome").GetProperty("dspStatus").GetString());
        var waves = Directory.GetFiles(test.Root, "*.wav", SearchOption.AllDirectories);
        Assert.Equal(save ? 4 : 0, waves.Length);
        if (save)
        {
            string directory = Assert.Single(waves.Select(Path.GetDirectoryName).Distinct())!;
            var completed = trials[1].GetProperty("trialId").GetGuid();
            var savedA = DiagnosticAudio.Read(Path.Combine(directory, $"{completed:N}-a.wav"));
            var savedB = DiagnosticAudio.Read(Path.Combine(directory, $"{completed:N}-b.wav"));
            Assert.Equal(source, savedA.Samples);
            Assert.Equal(receiver, savedB.Samples);
            Assert.Equal(completed, savedA.Metadata?.TrialId);
            Assert.Equal(completed, savedB.Metadata?.TrialId);
            Assert.Equal("Selected", savedA.Metadata?.SourceSelection);
            foreach (string wave in waves)
            {
                string metadata = File.ReadAllText(wave + ".json");
                Assert.DoesNotContain(code, metadata);
                Assert.DoesNotContain(test.Access, metadata);
            }
        }
        Assert.Equal(3, trials[1].GetProperty("b").GetProperty("dsp").GetProperty("subwindowScores").GetArrayLength());
        Assert.Contains("A synthetic endpoint", json);
        Assert.Contains("B synthetic endpoint", json);
        Assert.Contains("qpc", json, StringComparison.OrdinalIgnoreCase);
        var sender = trials[1].GetProperty("a");
        var bClock = trials[1].GetProperty("b").GetProperty("clock");
        var aClock = sender.GetProperty("clock");
        Assert.Equal(aClock.GetProperty("serverEpoch").GetGuid(), bClock.GetProperty("serverEpoch").GetGuid());
        Assert.NotEqual(aClock.GetProperty("clientQpcEpoch").GetGuid(), bClock.GetProperty("clientQpcEpoch").GetGuid());
        long start = a.Origins.Last();
        long center = sender.GetProperty("reference").GetProperty("centerSample16kHz").GetInt64();
        Assert.InRange(aClock.GetProperty("marker").GetProperty("nanoseconds").GetInt64() - start - center * 62_500, -101, 101);
        Assert.True(aClock.GetProperty("exchanges").GetArrayLength() >= 12);
        string summary = File.ReadAllText(Directory.GetFiles(test.Root, "summary.md", SearchOption.AllDirectories).Single());
        Assert.Contains("DSP Matched 1", summary);
        Assert.Contains("DSP Rejected 1", summary);
        foreach (string content in new[] { json, summary, controllerLog.ToString() })
        {
            Assert.DoesNotContain(code, content);
            Assert.DoesNotContain(test.Access, content);
        }
    }

    [Fact]
    public async Task NonStationaryAlignmentSurvivesLabRelayAndDoesNotProduceMarker()
    {
        await using var test = await LocalLab.Start();
        var (reference, receiver) = AlignmentDiagnosticsTests.Create("envelope only");
        var source = new float[32_000];
        reference.CopyTo(source, 1_600);
        var a = new SyntheticAudio(16_000, _ => source, TimeSpan.FromSeconds(2.4));
        var b = new SyntheticAudio(16_000, _ => receiver, TimeSpan.FromSeconds(3.7));
        var output = new PairingOutput();
        var agent = test.Run(b, output).Receiver("b-test", test.Token);
        string code = await output.Code.Task.WaitAsync(test.Token);
        Assert.Equal(0, await test.Run(a, TextWriter.Null).Sender(code, "a-test",
            new("manual", 1, test.Root, 500, null, null), null, test.Token));
        Assert.Equal(0, await agent);

        using var report = test.Results();
        var trial = report.RootElement.GetProperty("trials")[0];
        var receiverReport = trial.GetProperty("b");
        var dsp = receiverReport.GetProperty("dsp");
        Assert.Equal("NonStationary", dsp.GetProperty("status").GetString());
        Assert.Equal(35, dsp.GetProperty("subwindowSpreadMs").GetInt32());
        var alignment = dsp.GetProperty("alignment");
        int start = trial.GetProperty("a").GetProperty("reference").GetProperty("startSample16kHz").GetInt32();
        var wireReference = Pcm16.Decode(Pcm16.Encode(source.AsSpan(start, SpeechMatcher.ReferenceSamples).ToArray()));
        var expected = SpeechMatcher.Match(wireReference, receiver, test.Token).Alignment;
        Assert.NotNull(expected);
        Assert.True(JsonElement.DeepEquals(JsonSerializer.SerializeToElement(expected,
            new JsonSerializerOptions(JsonSerializerDefaults.Web)), alignment));
        Assert.True(alignment.GetProperty("globalOffsetMs").GetInt32() > 0);
        Assert.All(alignment.GetProperty("subwindows").EnumerateArray(), window =>
        {
            Assert.True(window.GetProperty("best").GetProperty("score").GetDouble() > 0.94);
            Assert.True(window.TryGetProperty("secondPeak", out _));
            Assert.True(window.TryGetProperty("peakSeparation", out _));
            Assert.Equal(9, window.GetProperty("searchScores").GetArrayLength());
        });
        Assert.Equal(JsonValueKind.Null, dsp.GetProperty("receiverStartSample16kHz").ValueKind);
        var clock = receiverReport.GetProperty("clock");
        Assert.Equal(JsonValueKind.Null, clock.GetProperty("marker").ValueKind);
        Assert.Equal(JsonValueKind.Null, clock.GetProperty("projection").ValueKind);
        Assert.Equal(JsonValueKind.Null, trial.GetProperty("outcome").GetProperty("acceptedDelay").ValueKind);

        string summary = File.ReadAllText(Directory.GetFiles(test.Root, "summary.md", SearchOption.AllDirectories).Single());
        Assert.Contains("NonStationary, global offset", summary);
        Assert.Contains("Third 3, reference center", summary);
        Assert.Contains("second peak", summary);
        Assert.Contains("Search scores", summary);
    }

    [Theory]
    [InlineData(false, true, false)]
    [InlineData(true, false, false)]
    [InlineData(true, true, true)]
    public async Task ServerAuthorizesRetentionOnlyForConsentingPair(bool bConsent, bool aConsent, bool authorized)
    {
        await using var test = await LocalLab.Start();
        using var b = await test.Connect("b");
        var welcome = await test.Read(b);
        using var a = await test.Connect("a", welcome.Text);
        await test.Read(a);
        Assert.Equal("ok", (await test.Send(b, new("lab-prepare", Build: LabReport.Build, SaveAudio: bConsent))).Kind);
        Assert.Equal(bConsent, (await test.Send(a, new("lab-status"))).SaveAudio);
        var id = Guid.NewGuid();
        var response = await test.Send(a, new("lab-start", TrialId: id, SaveAudio: aConsent));
        Assert.Equal(aConsent && !bConsent ? "error" : "ok", response.Kind);
        Assert.Equal(authorized, response.SaveAudio);
        var state = await test.Send(b, new("lab-status", SaveAudio: true));
        Assert.Equal(authorized, state.SaveAudio);
        Assert.Equal(aConsent && !bConsent ? "waiting" : "armed", state.Kind);
    }

    [Fact]
    public async Task RequestWithoutPeerConsentStopsBeforeEitherCapture()
    {
        await using var test = await LocalLab.Start();
        var a = new SyntheticAudio(16_000, _ => [], TimeSpan.Zero);
        var b = new SyntheticAudio(16_000, _ => [], TimeSpan.Zero);
        var output = new PairingOutput();
        var agent = test.Run(b, output).Receiver("b-test", test.Token);
        string code = await output.Code.Task.WaitAsync(test.Token);
        Assert.Equal(1, await test.Run(a, TextWriter.Null).Sender(code, "a-test",
            new LabOptions("manual", 1, test.Root, 500, null, null) { SaveAudio = true }, null, test.Token));
        await agent;
        Assert.Equal(0, a.Starts);
        Assert.Equal(0, b.Starts);
        Assert.Empty(Directory.GetFiles(test.Root, "*.wav", SearchOption.AllDirectories));
        using var report = test.Results();
        Assert.Equal("AudioSavingNotConsentedByPeerOrUnsupported", report.RootElement.GetProperty("error").GetProperty("code").GetString());
    }

    [Fact]
    public async Task ClockUncertainFromPairedReceiverIsDiagnosticAndSeriesContinues()
    {
        await using var test = await LocalLab.Start();
        using var b = await test.Connect("b");
        var welcome = await test.Read(b);
        await test.Send(b, new("lab-prepare", Build: LabReport.Build));
        var (source, _) = SyntheticSpeech.Create(false);
        var audio = new SyntheticAudio(SyntheticSpeech.SourceRate, _ => source, TimeSpan.FromSeconds(2.1));
        var controller = test.Run(audio, TextWriter.Null).Sender(welcome.Text!, "a-test",
            new("manual", 2, test.Root, 500, null, null), null, test.Token);
        Guid last = Guid.Empty;
        for (int i = 0; i < 2; i++)
        {
            var armed = await Until(b, state => state.Kind == "armed" && state.TrialId != last);
            last = armed.TrialId;
            await test.Send(b, new("ready", TrialId: last));
            await test.Send(b, new("closed", TrialId: last));
            Message reference;
            do
            {
                reference = await test.Send(b, new("reference", TrialId: last));
                if (reference.Kind == "waiting")
                    await Task.Delay(50, test.Token);
            } while (reference.Kind == "waiting");
            Assert.Equal("reference", reference.Kind);
            Array.Clear(await Wire.ReadReference(b, test.Token));
            var projectedA = Assert.IsType<ServerTimeProjection>(reference.Projection);
            var epoch = projectedA.Estimate.Epoch;
            long center = projectedA.Estimate.Nanoseconds + 735_000_000;
            var projectedB = new ServerTimeProjection(new(epoch, center), new(epoch, center - 60_000_000),
                new(epoch, center + 60_000_000));
            var local = new LocalTimestamp(new(Guid.NewGuid()), 1);
            var clock = new LabClock("Success", local.Epoch.Id, epoch.Id, local, projectedB, null, null, 1, []);
            Assert.Equal("ok", (await test.Send(b, new("result", Text: "Matched", TrialId: last, Receiver:
                new(LabReport.Build, null, new("Matched", .78, .38, [.79, .77, .8]), clock)))).Kind);
        }
        await Until(b, state => state.Kind == "ended");
        await test.Send(b, new("lab-ack"));
        Assert.Equal(0, await controller);
        using var json = test.Results();
        Assert.All(json.RootElement.GetProperty("trials").EnumerateArray(), trial =>
        {
            var outcome = trial.GetProperty("outcome");
            Assert.Equal("ClockUncertain", outcome.GetProperty("clockStatus").GetString());
            Assert.Equal("CombinedWidthExceeded", outcome.GetProperty("rejection").GetString());
            Assert.Equal(JsonValueKind.Null, outcome.GetProperty("acceptedDelay").ValueKind);
            Assert.Equal("NOT ACCEPTED", outcome.GetProperty("diagnosticDelay").GetProperty("acceptance").GetString());
        });

        async Task<Message> Until(ClientWebSocket socket, Func<Message, bool> done)
        {
            for (;;)
            {
                var response = await test.Send(socket, new("lab-status"));
                if (done(response))
                    return response;
                await Task.Delay(50, test.Token);
            }
        }
    }

    [Fact]
    public async Task ReceiverReadyTimeoutLeavesAnEmptyReportAndRecordsNoAudio()
    {
        await using var test = await LocalLab.Start();
        using var b = await test.Connect("b");
        var welcome = await test.Read(b);
        var audio = new SyntheticAudio(16000, _ => [], TimeSpan.Zero);
        var options = new LabOptions("manual", 10, test.Root, 500, null, null)
            { ReadyTimeout = TimeSpan.FromMilliseconds(500) };
        Assert.Equal(3, await test.Run(audio, TextWriter.Null).Sender(welcome.Text!, "a", options, null, test.Token));
        Assert.Equal(0, audio.Starts);
        using var report = test.Results();
        Assert.Equal("ReceiverReadyTimeout", report.RootElement.GetProperty("error").GetProperty("code").GetString());
        Assert.Empty(report.RootElement.GetProperty("trials").EnumerateArray());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CancellationOrSenderDisconnectStopsReceiverDuringCapture(bool cancelReceiver)
    {
        await using var test = await LocalLab.Start();
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(test.Token);
        var audio = new SyntheticAudio(16000, _ => [], Timeout.InfiniteTimeSpan);
        var output = new PairingOutput();
        var agent = test.Run(audio, output).Receiver("b", cancel.Token);
        using var a = await test.Connect("a", await output.Code.Task.WaitAsync(test.Token));
        await test.Read(a);
        Assert.Equal(0, audio.Starts);
        await WaitPrepared(test, a);
        Assert.Equal(0, audio.Starts);
        await test.Send(a, new("lab-start", TrialId: Guid.NewGuid()));
        await audio.Started.Task.WaitAsync(test.Token);
        if (cancelReceiver)
            await cancel.CancelAsync();
        else
            a.Abort();
        await audio.Stopped.Task.WaitAsync(TimeSpan.FromSeconds(4), test.Token);
        Assert.Equal(cancelReceiver ? 3 : 1, await agent);
        if (cancelReceiver)
            Assert.NotNull(await Record.ExceptionAsync(() => test.Read(a)));
    }

    [Fact]
    public async Task DisconnectBetweenAttemptsPreservesCompletedTrial()
    {
        await using var test = await LocalLab.Start();
        var a = new SyntheticAudio(16000, _ => new float[32000], TimeSpan.FromSeconds(1));
        var b = new SyntheticAudio(16000, _ => [], TimeSpan.FromSeconds(2));
        var output = new PairingOutput();
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(test.Token);
        var agent = test.Run(b, output).Receiver("b", cancel.Token);
        var controller = test.Run(a, TextWriter.Null).Sender(await output.Code.Task.WaitAsync(test.Token), "a",
            new("manual", 5, test.Root, 5000, null, null), null, test.Token);
        while (true)
        {
            var files = Directory.GetFiles(test.Root, "results.json", SearchOption.AllDirectories);
            if (files.Length != 0)
            {
                using var results = test.Results();
                if (results.RootElement.GetProperty("trials").EnumerateArray().Any(t => t.GetProperty("status").GetString() == "Completed"))
                    break;
            }
            await Task.Delay(100, test.Token);
        }
        await cancel.CancelAsync();
        Assert.Equal(3, await agent);
        Assert.Equal(1, await controller);
        Assert.Equal(1, b.Starts);
        using var final = test.Results();
        Assert.Equal(1, final.RootElement.GetProperty("trials").GetArrayLength());
        Assert.Equal("Failed", final.RootElement.GetProperty("status").GetString());
    }

    [Fact]
    public async Task SilentPeerTimesOutAndStopsReceiverCapture()
    {
        await using var test = await LocalLab.Start();
        var audio = new SyntheticAudio(16000, _ => [], Timeout.InfiniteTimeSpan);
        var output = new PairingOutput();
        var agent = test.Run(audio, output).Receiver("b", test.Token);
        using var a = await test.Connect("a", await output.Code.Task.WaitAsync(test.Token));
        await test.Read(a);
        await WaitPrepared(test, a);
        var stopwatch = Stopwatch.StartNew();
        await test.Send(a, new("lab-start", TrialId: Guid.NewGuid()));
        await audio.Started.Task.WaitAsync(test.Token);
        await audio.Stopped.Task.WaitAsync(TimeSpan.FromSeconds(LabProtocol.PeerIdleSeconds + 4), test.Token);
        Assert.InRange(stopwatch.Elapsed.TotalSeconds, LabProtocol.PeerIdleSeconds - 1, LabProtocol.PeerIdleSeconds + 4);
        Assert.Equal(1, await agent);
    }

    [Fact]
    public async Task SenderCancellationPersistsActivePartialTrial()
    {
        await using var test = await LocalLab.Start();
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(test.Token);
        var a = new SyntheticAudio(16000, _ => [], Timeout.InfiniteTimeSpan);
        var b = new SyntheticAudio(16000, _ => [], Timeout.InfiniteTimeSpan);
        var output = new PairingOutput();
        var agent = test.Run(b, output).Receiver("b", test.Token);
        var controller = test.Run(a, TextWriter.Null).Sender(await output.Code.Task.WaitAsync(test.Token), "a",
            new("manual", 3, test.Root, 500, null, null), null, cancel.Token);
        await a.Started.Task.WaitAsync(test.Token);
        await cancel.CancelAsync();
        Assert.Equal(3, await controller);
        await a.Stopped.Task.WaitAsync(test.Token);
        await b.Stopped.Task.WaitAsync(test.Token);
        Assert.Equal(1, await agent);
        using var final = test.Results();
        var trial = Assert.Single(final.RootElement.GetProperty("trials").EnumerateArray());
        Assert.Equal("Cancelled", trial.GetProperty("status").GetString());
        Assert.Equal(JsonValueKind.Null, trial.GetProperty("outcome").ValueKind);
    }

    [Fact]
    public void DelayAcceptanceAndSummaryUseOnlyValidClockIntervals()
    {
        var epoch = new ServerClockEpoch(Guid.NewGuid());
        var a = Project(epoch, 10_000_000_000, 20_000_000);
        var b = Project(epoch, 10_735_000_000, 30_000_000);
        var local = new LocalTimestamp(new(Guid.NewGuid()), 1);
        var clock = new LabClock("Success", local.Epoch.Id, epoch.Id, local, a, null, null, 1, []);
        var source = new LabSource(new("A", null, 5000, null, null, 0, Guid.NewGuid(), null), null, null, clock);
        var receiver = new LabReceiver(LabReport.Build, null, new("Matched"), clock with { Projection = b });
        var accepted = LabOutcome.Evaluate(source, receiver);
        Assert.Equal(new LabInterval(735, 685, 785, "ACCEPTED"), accepted.AcceptedDelay);
        Assert.Null(accepted.DiagnosticDelay);
        var uncertain = LabOutcome.Evaluate(source, receiver with { Clock = clock with { Projection = Project(epoch, 10_735_000_000, 40_000_000) } });
        Assert.Null(uncertain.AcceptedDelay);
        Assert.Equal(120, uncertain.CombinedWidthMs);
        Assert.Equal("NOT ACCEPTED", uncertain.DiagnosticDelay?.Acceptance);
        var mixed = LabOutcome.Evaluate(source, receiver with
        {
            Clock = clock with { Projection = Project(new(Guid.NewGuid()), 10_735_000_000, 40_000_000) }
        });
        Assert.Equal("ServerEpochMismatch", mixed.Rejection);
        Assert.Null(mixed.AcceptedDelay);
        Assert.Null(mixed.DiagnosticDelay);
        Assert.Equal("DelayOutsideAllowedRange", LabOutcome.Evaluate(source,
            receiver with { Clock = clock with { Projection = a } }).Rejection);
        var report = new LabReport(3, "manual", 1000, null, null);
        report.Trials.Add(new(report.RunId, Guid.NewGuid(), 1, DateTimeOffset.UtcNow, "manual", LabReport.Build)
            { Status = "Completed", Outcome = accepted });
        report.Trials.Add(new(report.RunId, Guid.NewGuid(), 2, DateTimeOffset.UtcNow, "manual", LabReport.Build)
            { Status = "Completed", Outcome = uncertain });
        Assert.Contains("[685, 785]", report.Summary());
        Assert.Contains("**NOT ACCEPTED**", report.Summary());
        Assert.Contains("no observations", report.Summary());

        static ServerTimeProjection Project(ServerClockEpoch epoch, long center, long radius) =>
            new(new(epoch, center), new(epoch, center - radius), new(epoch, center + radius));
    }

    [Fact]
    public async Task PlaybackWavUsesBoundedGainFadesAndRestartsEachTrial()
    {
        await using var test = await LocalLab.Start();
        string path = Path.Combine(test.Root, "test-fixture.wav");
        RecordingFiles.WriteWave(path, Enumerable.Repeat(0.9f, 32000).ToArray(), 16000);
        Assert.Throws<ArgumentException>(() => new LabPlayback(path, 51));
        using var player = new LabPlayback(path, 15);
        var first = new float[32000];
        var second = new float[32000];
        Assert.Equal(first.Length, player.OpenClip().Read(first));
        Assert.Equal(second.Length, player.OpenClip().Read(second));
        Assert.Equal(first, second);
        Assert.Equal(0f, first[0]);
        Assert.Equal(0f, first[^1]);
        Assert.InRange(first.Max(), 0.13f, 0.15f);
    }

    private static async Task WaitPrepared(LocalLab test, ClientWebSocket a)
    {
        while ((await test.Send(a, new("lab-status"))).Kind != "prepared")
            await Task.Delay(100, test.Token);
    }

    private sealed class PairingOutput : TextWriter
    {
        public override Encoding Encoding => Encoding.UTF8;
        public TaskCompletionSource<string> Code { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource TrustedReady { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override void WriteLine(string? value)
        {
            if (value?.StartsWith("One-time lab pairing code", StringComparison.Ordinal) == true)
                Code.TrySetResult(value.Split(' ')[^1]);
            if (value?.StartsWith("Trusted sender", StringComparison.Ordinal) == true)
                TrustedReady.TrySetResult();
        }
    }

    private sealed class SyntheticAudio(int rate, Func<int, float[]> samples, TimeSpan duration) : ILabAudio
    {
        private int starts;
        public int Starts => Volatile.Read(ref starts);
        public List<long> Origins { get; } = [];
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Stopped { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<AudioRecording> Capture(ProbeMode mode, string endpoint, ClientClockEpoch epoch, Action started,
            Action? beforeStart, CancellationToken token, bool retainChannels = false)
        {
            beforeStart?.Invoke();
            int attempt = Interlocked.Increment(ref starts);
            long origin = MonotonicClock.ReadClient(epoch).Nanoseconds / 100 * 100;
            Origins.Add(origin);
            started();
            Started.TrySetResult();
            try
            {
                await Task.Delay(duration, token);
                var data = samples(attempt).ToArray();
                int stride = rate / 100;
                var packets = Enumerable.Range(0, (data.Length + stride - 1) / stride).Select(i =>
                    new AudioPacket(i * stride, Math.Min(stride, data.Length - i * stride), (ulong)(i * stride),
                        (ulong)(origin / 100 + i * 100_000), AudioPacketFlags.None, false)).ToArray();
                return new(data, new(mode == ProbeMode.Capture ? ProbeKind.Microphone : ProbeKind.Loopback,
                    mode == ProbeMode.Capture ? "A synthetic endpoint" : "B synthetic endpoint",
                    endpoint, rate, 1, 0, epoch, new(Guid.NewGuid()), packets))
                {
                    Format = new(rate, 1, "Synthetic", 32, 32, 4, null, null),
                    InterleavedChannels = retainChannels ? data.ToArray() : null
                };
            }
            finally { Stopped.TrySetResult(); }
        }
    }

    private sealed class LocalLab(Process process, Uri address, string access, CancellationTokenSource timeout) : IAsyncDisposable
    {
        public string Access => access;
        public Uri Address => address;
        public CancellationToken Token => timeout.Token;
        public string Root { get; } = Directory.CreateTempSubdirectory("dlm-lab-test-").FullName;

        public static async Task<LocalLab> Start()
        {
            var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(65));
            string access = Wire.NewSecret();
            var (server, address) = await SessionTests.StartServer(access, timeout.Token);
            return new(server, address, access, timeout);
        }

        public LabRun Run(ILabAudio audio, TextWriter output, Action<CancellationToken>? countdown = null) =>
            new(address, access, audio, output, countdown ?? (_ => { }), "SyntheticTest");

        public JsonDocument Results() =>
            JsonDocument.Parse(File.ReadAllText(Directory.GetFiles(Root, "results.json", SearchOption.AllDirectories).Single()));

        public async Task<LobbyClient> OpenLobby(bool sender)
        {
            var lobby = new LobbyClient();
            try
            {
                await lobby.Open(Address, Access, sender, Token);
                return lobby;
            }
            catch
            {
                lobby.Dispose();
                throw;
            }
        }

        public async Task<ClientWebSocket> Connect(string role, string? code = null)
        {
            var socket = Socket(code, LabProtocol.Subprotocol, access);
            try
            {
                await socket.ConnectAsync(new(address, "lab/" + role), Token);
                return socket;
            }
            catch
            {
                socket.Dispose();
                throw;
            }
        }

        public async Task<ClientWebSocket> Register(string locator, string nonce, string proof, string code)
        {
            var socket = Socket(code, LabProtocol.Subprotocol, access);
            socket.Options.SetRequestHeader(LabPairing.LocatorHeader, locator);
            socket.Options.SetRequestHeader(LabPairing.NonceHeader, nonce);
            socket.Options.SetRequestHeader(LabPairing.ProofHeader, proof);
            try
            {
                await socket.ConnectAsync(new(address, LabPairing.ReceiverPath), Token);
                return socket;
            }
            catch
            {
                socket.Dispose();
                throw;
            }
        }

        public async Task Denied(string role, string? code, HttpStatusCode status, string protocol = LabProtocol.Subprotocol,
            string? access = null)
        {
            using var socket = Socket(code, protocol, access ?? Access);
            await Assert.ThrowsAsync<WebSocketException>(() => socket.ConnectAsync(new(address, "lab/" + role), Token));
            Assert.Equal(status, socket.HttpStatusCode);
        }

        private static ClientWebSocket Socket(string? code, string protocol, string access)
        {
            var socket = new ClientWebSocket();
            socket.Options.CollectHttpResponseDetails = true;
            socket.Options.AddSubProtocol(protocol);
            socket.Options.SetRequestHeader("Authorization", "Bearer " + access);
            if (code is not null)
                socket.Options.SetRequestHeader(LabProtocol.PairingHeader, code);
            return socket;
        }

        public Task<Message> Read(WebSocket socket) => Wire.ReadMessage(socket, Token, LabProtocol.MetadataLimit);

        public async Task<Message> Send(WebSocket socket, Message message)
        {
            await Wire.WriteMessage(socket, message, Token);
            return await Read(socket);
        }

        public async ValueTask DisposeAsync()
        {
            await timeout.CancelAsync();
            if (!process.HasExited)
                process.Kill();
            await process.WaitForExitAsync(CancellationToken.None);
            process.Dispose();
            timeout.Dispose();
            Directory.Delete(Root, recursive: true);
        }
    }
}
