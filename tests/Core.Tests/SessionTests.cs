using System.Diagnostics;
using System.Net.WebSockets;
using DelayMeasure.Protocol;
using Xunit;

namespace DelayMeasure.Core.Tests;

public sealed class SessionTests
{
    [Fact]
    public async Task KestrelTwoClientsOnlyRelayOneBoundedReferenceAfterBothClose()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        CancellationToken cancel = timeout.Token;
        string access = Wire.NewSecret();
        var (process, address) = await StartServer(access, cancel);
        using (process)
        {
            try
            {
                using var unauthorized = Socket(Wire.NewSecret());
                await Assert.ThrowsAsync<WebSocketException>(() => unauthorized.ConnectAsync(new(address, "session/a"), cancel));
                using var a = Socket(access);
                await a.ConnectAsync(new(address, "session/a"), cancel);
                var welcome = await Wire.ReadMessage(a, cancel);
                Assert.Equal("welcome", welcome.Kind);
                Assert.NotEqual(Guid.Empty, welcome.Epoch);
                Assert.Equal(64, welcome.Text?.Length);

                using var wrong = Socket(access, Wire.NewSecret());
                await Assert.ThrowsAsync<WebSocketException>(() => wrong.ConnectAsync(new(address, "session/b"), cancel));
                using var b = Socket(access, welcome.Text);
                await b.ConnectAsync(new(address, "session/b"), cancel);
                Assert.Equal(welcome.Epoch, (await Wire.ReadMessage(b, cancel)).Epoch);
                using var duplicate = Socket(access, welcome.Text);
                await Assert.ThrowsAsync<WebSocketException>(() => duplicate.ConnectAsync(new(address, "session/b"), cancel));

                var sync = await Send(a, new("sync", Seq: 9, T1: 3000), cancel);
                Assert.Equal(welcome.Epoch, sync.Epoch);
                Assert.Equal(9ul, sync.Seq);
                Assert.Equal(3000, sync.T1);
                Assert.True(sync.T3 >= sync.T2);
                Assert.Equal("error", (await Send(a, new("arm"), cancel)).Kind);
                Assert.Equal("error", (await Send(b, new("offer", Center: 12000), cancel)).Kind);
                Assert.Equal("ok", (await Send(b, new("prepare"), cancel)).Kind);
                Assert.Equal("ok", (await Send(a, new("arm"), cancel)).Kind);
                Assert.Equal("error", (await Send(a, new("closed"), cancel)).Kind);
                Assert.Equal("ok", (await Send(b, new("ready"), cancel)).Kind);
                Assert.Equal("ok", (await Send(a, new("closed"), cancel)).Kind);
                Assert.Equal("error", (await Send(a, new("offer", Center: 12000), cancel)).Kind);
                Assert.Equal("ok", (await Send(b, new("closed"), cancel)).Kind);
                Assert.Equal("waiting", (await Send(b, new("reference"), cancel)).Kind);

                var (source, receiver) = SyntheticSpeech.Create(true);
                var reference = SpeechMatcher.SelectReference(SpeechMatcher.Resample(source, SyntheticSpeech.SourceRate));
                var pcm = Pcm16.Encode(reference.Samples);
                Assert.Equal("upload", (await Send(a, new("offer", Center: reference.CenterSample), cancel)).Kind);
                await a.SendAsync(pcm.AsMemory(0, 17), WebSocketMessageType.Binary, false, cancel);
                await a.SendAsync(pcm.AsMemory(17), WebSocketMessageType.Binary, true, cancel);
                Assert.Equal("stored", (await Wire.ReadMessage(a, cancel)).Kind);
                Assert.Equal("error", (await Send(a, new("offer", Center: reference.CenterSample), cancel)).Kind);
                var marker = await Send(b, new("reference"), cancel);
                Assert.Equal("SenderClockUnavailable", marker.Text);
                Assert.Null(marker.Projection);
                var received = await Wire.ReadReference(b, cancel);
                Assert.Equal(pcm, received);
                var match = SpeechMatcher.Match(Pcm16.Decode(received),
                    SpeechMatcher.Resample(receiver, SyntheticSpeech.ReceiverRate));
                Assert.True(match.Found, match.ToString());
                Assert.Equal(SyntheticSpeech.ShiftMs, (match.ReceiverStartSample + 12000 - marker.Center) / 16);
                Assert.Equal("error", (await Send(b, new("reference"), cancel)).Kind);
                Assert.Equal("ok", (await Send(b, new("result", Text: "Matched"), cancel)).Kind);
                Assert.Equal("Matched", (await Send(a, new("status"), cancel)).Text);

                await a.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "", cancel);
                var disconnected = await Record.ExceptionAsync(() => Wire.ReadMessage(b, cancel));
                Assert.True(disconnected is EndOfStreamException or WebSocketException, disconnected?.ToString());
            }
            finally
            {
                if (!process.HasExited)
                    process.Kill();
                await process.WaitForExitAsync(CancellationToken.None);
            }
        }
    }

    private static ClientWebSocket Socket(string access, string? invitation = null)
    {
        var client = new ClientWebSocket();
        client.Options.AddSubProtocol(Wire.Subprotocol);
        client.Options.SetRequestHeader("Authorization", "Bearer " + access);
        if (invitation is not null)
            client.Options.SetRequestHeader(Wire.InvitationHeader, invitation);
        return client;
    }

    private static async Task<Message> Send(WebSocket socket, Message message, CancellationToken token)
    {
        await Wire.WriteMessage(socket, message, token);
        return await Wire.ReadMessage(socket, token);
    }

    private static async Task<(Process Process, Uri Address)> StartServer(string access, CancellationToken token)
    {
        var output = new DirectoryInfo(AppContext.BaseDirectory);
        var directory = output;
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "DelayMeasure.slnx")))
            directory = directory.Parent;
        if (directory is null || output.Parent is null)
            throw new InvalidOperationException("Could not locate Server build output.");
        string server = Path.Combine(directory.FullName, "src", "Server", "bin", output.Parent.Name, "net10.0", "Server.dll");
        var info = new ProcessStartInfo(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            CreateNoWindow = true,
        };
        info.ArgumentList.Add(server);
        info.ArgumentList.Add("--urls");
        info.ArgumentList.Add("http://127.0.0.1:0");
        info.Environment["DLM_TOKEN"] = access;
        info.Environment["Logging__LogLevel__Microsoft.Hosting.Lifetime"] = "Information";
        info.Environment["Logging__LogLevel__Microsoft.AspNetCore"] = "Warning";
        var process = Process.Start(info) ?? throw new InvalidOperationException("Could not start Kestrel.");
        try
        {
            const string listening = "Now listening on: http://";
            while (await process.StandardOutput.ReadLineAsync(token) is { } line)
            {
                int prefix = line.IndexOf(listening, StringComparison.Ordinal);
                if (prefix >= 0)
                    return (process, new Uri("ws://" + line[(prefix + listening.Length)..].Trim()));
            }
            throw new InvalidOperationException("Kestrel exited before listening.");
        }
        catch
        {
            if (!process.HasExited)
                process.Kill();
            process.Dispose();
            throw;
        }
    }
}
