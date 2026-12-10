namespace DelayMeasure.Protocol;

public sealed record LabPairOffer(string Nonce, string Proof);

public static class LabPairing
{
    public const string LocatorHeader = "X-DelayMeter-Peer";
    public const string NonceHeader = "X-DelayMeter-Nonce";
    public const string ProofHeader = "X-DelayMeter-Proof";
    public const string DiscoveryPath = "/lab/peer";
    public const string ReceiverPath = "/lab/trusted-b";

    public static bool IsSecret(string? value) =>
        value is { Length: 64 } && value.All(c => c is >= '0' and <= '9' or >= 'A' and <= 'F');
}
