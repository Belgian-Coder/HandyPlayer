using System.Text.RegularExpressions;
using Xunit;

namespace HandyPlaylistPlayer.Tests;

/// <summary>
/// A test that sleeps a fixed time and then asserts fails on a slow or loaded build machine. Wait for the state with
/// <see cref="Waits"/>. A pause that must stay (it proves that something does not happen, or sets up a time) says why.
/// </summary>
public class FixedPauseTests
{
    [Fact]
    public void EveryFixedPause_SaysWhy()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root != null && !Directory.Exists(Path.Combine(root.FullName, "tests", "HandyPlaylistPlayer.Tests")))
            root = root.Parent;
        Assert.NotNull(root);

        var files = Directory.EnumerateFiles(Path.Combine(root.FullName, "tests"), "*.cs", SearchOption.AllDirectories)
            .Select(file => Path.GetRelativePath(root.FullName, file).Replace('\\', '/'))
            .Where(file => !file.Split('/').Any(part => part is "bin" or "obj"))
            .ToList();
        Assert.Contains("tests/HandyPlaylistPlayer.Tests/Waits.cs", files);

        var bare = new List<string>();
        foreach (var file in files)
        {
            // Without the text of strings: "https://" is no comment.
            var lines = File.ReadAllLines(Path.Combine(root.FullName, file))
                .Select(line => Regex.Replace(line, "\"(\\\\.|[^\"\\\\])*\"", "\"\"")).ToArray();
            for (var i = 0; i < lines.Length; i++)
                if (Regex.IsMatch(lines[i], @"\b(Task\.Delay|Thread\.Sleep)\(") && !lines[i].Contains("//")
                    && (i == 0 || !lines[i - 1].Contains("//")))
                    bare.Add($"{file}:{i + 1}");
        }
        Assert.True(bare.Count == 0, "A fixed pause without a comment:\n" + string.Join('\n', bare));
    }
}
