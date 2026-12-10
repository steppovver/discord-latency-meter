using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DelayMeasure.WindowsAudio;

namespace DelayMeasure.Client;

internal sealed record SavedEndpoint(string Id, string Name)
{
    public AudioEndpoint Resolve(IReadOnlyList<AudioEndpoint> active) =>
        active.FirstOrDefault(e => e.Id == Id) is { Id: not null } endpoint ? endpoint :
            throw new InvalidOperationException($"Saved audio device '{Name}' is unavailable. Reconnect it or run DelayMeter setup to select it again.");
}

internal sealed record SavedWave(string Path, string Sha256);
internal sealed record SenderSettings(SavedEndpoint Microphone, SavedEndpoint? Output, string Mode,
    int Volume, int Rounds, int PauseMs, SavedWave? Wave);
internal sealed record LabSettings(string? Role = null, string? Server = null, SenderSettings? A = null,
    SavedEndpoint? B = null)
{
    // A retains the previous JSON format. Old profiles can contain either CLI mode.
    public SenderSettings? ManualA { get; init; }
    public string? LastSenderMode { get; init; }

    public SenderSettings? SenderFor(string mode) => mode switch
    {
        "manual" => ManualA ?? (A is { Mode: "manual" } ? A : null),
        "playback" => A is { Mode: "playback" } ? A : null,
        _ => null
    };

    public LabSettings WithSender(SenderSettings sender) => sender.Mode == "manual"
        ? this with { Role = "a", ManualA = sender, LastSenderMode = sender.Mode }
        : this with { Role = "a", A = sender, LastSenderMode = sender.Mode, ManualA = SenderFor("manual") };
}

internal sealed class SettingsStore(string root)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    public const string DefaultServer = "wss://delaymeter.steppovver.site";
    public static SettingsStore Local() => new(Path.Combine(
        Environment.GetEnvironmentVariable("LOCALAPPDATA") ??
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DelayMeter"));

    public string Reports => Path.Combine(root, "reports");
    public string WavePath => Path.Combine(root, "audio", "speech.wav");
    private string SettingsPath => Path.Combine(root, "settings.json");
    private string TokenPath => Path.Combine(root, "token.dpapi");

    public LabSettings Load() => File.Exists(SettingsPath)
        ? JsonSerializer.Deserialize<LabSettings>(File.ReadAllBytes(SettingsPath), Json)
            ?? throw new InvalidDataException("Invalid settings. Run DelayMeter config reset or setup.")
        : new();

    public void Save(LabSettings settings) => Write(SettingsPath, JsonSerializer.SerializeToUtf8Bytes(settings, Json));

    public bool HasToken => File.Exists(TokenPath);
    public void SetToken(string value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Any(c => c < 33 || c > 126))
            throw new ArgumentException("Enter a nonempty server token without whitespace.");
        Protect(TokenPath, Encoding.UTF8.GetBytes(value));
    }

    public void RevokeToken() => File.Delete(TokenPath);

    public void Reset()
    {
        RevokeToken();
        File.Delete(TrustPath("a"));
        File.Delete(TrustPath("b"));
        File.Delete(SettingsPath);
    }

    public (Uri Server, string Token) Connection(LabSettings? settings = null, Func<string, string?>? environment = null)
    {
        environment ??= Environment.GetEnvironmentVariable;
        var uri = ParseServer(environment("DLM_SERVER") ?? (settings ?? Load()).Server ?? DefaultServer);
        var access = environment("DLM_TOKEN") ?? ReadToken() ?? ReleaseDefaults.Token;
        if (string.IsNullOrWhiteSpace(access))
            throw new ArgumentException("Run DelayMeter setup or set DLM_TOKEN to the server's access token.");
        return (uri, access);
    }

    private string? ReadToken()
    {
        if (!HasToken)
            return null;
        byte[] bytes = Unprotect(TokenPath, "Run DelayMeter config token.");
        try { return Encoding.UTF8.GetString(bytes); }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    public static Uri ParseServer(string? address)
    {
        if (!Uri.TryCreate(address, UriKind.Absolute, out var uri) || uri.AbsolutePath != "/" ||
            uri.UserInfo.Length != 0 || uri.Query.Length != 0 || uri.Fragment.Length != 0 ||
            (uri.Scheme != "wss" && !(uri.Scheme == "ws" && uri.IsLoopback)))
            throw new ArgumentException("Run DelayMeter setup or set DLM_SERVER to wss://host[:port]. Local testing may use ws://localhost:port.");
        return uri;
    }

    public TrustedPeer[] Peers(string role)
    {
        string path = TrustPath(role);
        if (!File.Exists(path))
            return [];
        byte[] bytes = Unprotect(path, "Run DelayMeter trust clear and pair again.");
        try { return JsonSerializer.Deserialize<TrustedPeer[]>(bytes) ?? throw new InvalidDataException("Invalid trust settings."); }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    public void SavePeers(string role, TrustedPeer[] peers) =>
        Protect(TrustPath(role), JsonSerializer.SerializeToUtf8Bytes(peers));

    public void ClearPeers(string role) => File.Delete(TrustPath(role));

    private string TrustPath(string role) => role switch
    {
        "a" => Path.Combine(root, "trust-a.dpapi"),
        "b" => Path.Combine(root, "trust-b.dpapi"),
        _ => throw new ArgumentException("Run setup and select A or B first.")
    };

    private static void Protect(string path, byte[] bytes)
    {
        try { Write(path, CurrentUserProtection.Transform(bytes, Path.GetFileName(path), decrypt: false)); }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    private static byte[] Unprotect(string path, string recovery)
    {
        try { return CurrentUserProtection.Transform(File.ReadAllBytes(path), Path.GetFileName(path), decrypt: true); }
        catch (CryptographicException) { throw new InvalidDataException($"Windows could not unlock the saved data. {recovery}"); }
    }

    private static void Write(string path, byte[] bytes)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllBytes(temp, bytes);
            File.Move(temp, path, overwrite: true);
        }
        finally { File.Delete(temp); }
    }
}

internal static class CurrentUserProtection
{
    public static byte[] Transform(byte[] data, string purpose, bool decrypt)
    {
        byte[] entropy = Encoding.UTF8.GetBytes("DelayMeter:1:" + purpose);
        var inputPin = GCHandle.Alloc(data, GCHandleType.Pinned);
        var entropyPin = GCHandle.Alloc(entropy, GCHandleType.Pinned);
        Blob output = default;
        try
        {
            var input = new Blob(data.Length, inputPin.AddrOfPinnedObject());
            var scope = new Blob(entropy.Length, entropyPin.AddrOfPinnedObject());
            const int noUi = 1;
            bool success = decrypt
                ? CryptUnprotectData(ref input, 0, ref scope, 0, 0, noUi, out output)
                : CryptProtectData(ref input, null, ref scope, 0, 0, noUi, out output);
            if (!success)
                throw new CryptographicException(Marshal.GetLastPInvokeError());
            byte[] result = new byte[output.Size];
            Marshal.Copy(output.Data, result, 0, result.Length);
            return result;
        }
        finally
        {
            if (output.Data != 0)
            {
                if (decrypt)
                    for (int i = 0; i < output.Size; i++)
                        Marshal.WriteByte(output.Data, i, 0);
                LocalFree(output.Data);
            }
            entropyPin.Free();
            inputPin.Free();
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private readonly struct Blob(int size, nint data)
    {
        public readonly int Size = size;
        public readonly nint Data = data;
    }

    [DllImport("Crypt32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptProtectData(ref Blob input, string? description, ref Blob entropy, nint reserved,
        nint prompt, int flags, out Blob output);

    [DllImport("Crypt32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptUnprotectData(ref Blob input, nint description, ref Blob entropy, nint reserved,
        nint prompt, int flags, out Blob output);

    [DllImport("Kernel32.dll")]
    private static extern nint LocalFree(nint memory);
}
