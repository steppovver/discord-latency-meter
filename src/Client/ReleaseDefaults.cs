namespace DelayMeasure.Client;

internal static class ReleaseDefaults
{
    internal static string? Token { get; } = ReadToken();

    private static string? ReadToken()
    {
        using var resource = typeof(ReleaseDefaults).Assembly.GetManifestResourceStream("DelayMeasure.ReleaseToken");
        if (resource is null)
            return null;
        using var reader = new StreamReader(resource);
        return reader.ReadToEnd().Trim();
    }
}
