using System.Text.RegularExpressions;
using Xunit;

namespace DelayMeasure.Core.Tests;

public sealed class ConsoleTextTests
{
    [Fact]
    public void ConsoleMessageSourcesUseAsciiOutsideRussianConsoleFlow()
    {
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "DelayMeasure.slnx")))
            root = root.Parent;
        Assert.NotNull(root);

        // CLI messages also come from exceptions and server replies in these projects.
        string[] projects = ["Client", "Core", "Protocol", "Server", "WindowsAudio"];
        var escapes = new Regex(@"\\(?:u[0-9a-fA-F]{4}|U[0-9a-fA-F]{8}|x[0-9a-fA-F]{1,4})");
        foreach (string project in projects)
        {
            string directory = Path.Combine(root.FullName, "src", project);
            foreach (string file in Directory.EnumerateFiles(directory, "*.cs", SearchOption.AllDirectories))
            {
                string path = Path.GetRelativePath(directory, file);
                if (path.Split(Path.DirectorySeparatorChar).Any(part => part is "bin" or "obj"))
                    continue;

                if (project == "Client" && path is ("Menu.cs" or "LabPresentation.cs" or "LobbyClient.cs" or
                    "LabRun.cs" or "LatestReport.cs" or "SetupAudio.cs"))
                    continue;

                int lineNumber = 0;
                foreach (string line in File.ReadLines(file))
                {
                    lineNumber++;
                    bool ascii = line.All(char.IsAscii) && escapes.Matches(line)
                        .All(escape => Convert.ToUInt32(escape.Value[2..], 16) <= 0x7f);
                    Assert.True(ascii, $"Non-ASCII text in src/{project}/{path}:{lineNumber}");
                }
            }
        }
    }
}
