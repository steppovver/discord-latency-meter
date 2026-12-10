using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;
using DelayMeasure.Protocol;

namespace DelayMeasure.Client;

internal sealed record TrustedPeer(string Name, string Server, string Secret)
{
    [JsonIgnore] public string Locator => Derive("locator");
    [JsonIgnore] public string Confirmation => Derive("enrollment")[..16];
    public string Proof(string nonce) => Derive("receiver:" + nonce);
    public string JoinCode(string nonce) => Derive("join:" + nonce);

    private string Derive(string purpose)
    {
        byte[] key = Convert.FromHexString(Secret);
        try
        {
            return Convert.ToHexString(HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(
                "DelayMeter trusted pair v1\n" + Server + "\n" + purpose)));
        }
        finally { CryptographicOperations.ZeroMemory(key); }
    }

    public static TrustedPeer? Select(TrustedPeer[] peers, Uri server, string? name)
    {
        var available = peers.Where(peer => peer.Server == server.AbsoluteUri).ToArray();
        if (name is not null)
            return available.FirstOrDefault(peer => peer.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
                ?? throw new ArgumentException("No trusted peer with that name on this server. Run DelayMeter trust list.");
        if (available.Length > 1)
            throw new ArgumentException("Select a trusted peer with --peer <name>. Run DelayMeter trust list.");
        if (available.Length == 0 && peers.Length != 0)
            throw new ArgumentException("Saved peers are registered for a different server. Pair on this server or explicitly use --one-time.");
        return available.SingleOrDefault();
    }
}

internal static class TrustedPair
{
    public static async Task<string> Discover(Uri server, string access, TrustedPeer peer, CancellationToken token)
    {
        using var wait = CancellationTokenSource.CreateLinkedTokenSource(token);
        wait.CancelAfter(TimeSpan.FromSeconds(LabProtocol.PairingSeconds));
        using var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
        { Timeout = TimeSpan.FromSeconds(TrialTiming.ExchangeSeconds) };
        var address = new UriBuilder(new Uri(server, LabPairing.DiscoveryPath))
        { Scheme = server.Scheme == "wss" ? "https" : "http", Port = server.Port }.Uri;
        try
        {
            while (true)
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, address);
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", access);
                request.Headers.Add(LabPairing.LocatorHeader, peer.Locator);
                using var response = await http.SendAsync(request, wait.Token);
                if (response.StatusCode == HttpStatusCode.OK)
                {
                    if (response.Content.Headers.ContentType?.MediaType != "application/json" ||
                        response.Content.Headers.ContentLength > 1024)
                        throw new LabException("IncompatibleTrustedPairing");
                    await response.Content.LoadIntoBufferAsync(1024, wait.Token);
                    var offer = await response.Content.ReadFromJsonAsync<LabPairOffer>(wait.Token);
                    if (offer is null || !LabPairing.IsSecret(offer.Nonce) || !LabPairing.IsSecret(offer.Proof) ||
                        !Wire.SecretEquals(peer.Proof(offer.Nonce), offer.Proof))
                        throw new LabException("TrustedPeerVerificationFailed");
                    return peer.JoinCode(offer.Nonce);
                }
                if (response.StatusCode != HttpStatusCode.NotFound)
                    throw new LabException(response.StatusCode == HttpStatusCode.Unauthorized
                        ? "AccessDenied" : "IncompatibleTrustedPairing");
                await Task.Delay(TimeSpan.FromSeconds(1), wait.Token);
            }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new LabException("TrustedPeerTimeout");
        }
        catch (HttpRequestException)
        {
            throw new LabException("TrustedPeerConnectionFailed");
        }
    }
}
