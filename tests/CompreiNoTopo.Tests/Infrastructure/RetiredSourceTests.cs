using System.Text.RegularExpressions;
using Xunit;

namespace CompreiNoTopo.Tests.Infrastructure;

/// The holder had one scraped source removed on 2027-01-01. Its name is written here in two parts, so that this file passes too.
public class RetiredSourceTests
{
    private static readonly Regex Name = new("status" + "[ _.-]?" + "invest", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly string[] Generated = ["bin", "obj", "node_modules", "artifacts", "__pycache__"];

    [Theory]
    [InlineData("Invest")]
    [InlineData(" Invest")]
    [InlineData("-invest.com.br")]
    public void EverySpellingIsFound(string rest) => Assert.Matches(Name, "x Status" + rest);

    [Fact]
    public void TheRemovedSourceDoesNotComeBack()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(root.FullName, "CompreiNoTopo.sln"))) root = root.Parent!;
        static IEnumerable<FileInfo> Files(DirectoryInfo folder) => folder.EnumerateFiles()
            .Concat(folder.EnumerateDirectories().Where(d => !Generated.Contains(d.Name)).SelectMany(Files));
        var files = new[] { "src", "tools", "tests", "docs", "openspec", ".github" }
            .SelectMany(d => Files(new(Path.Combine(root.FullName, d)))).Append(new(Path.Combine(root.FullName, "README.md"))).ToArray();
        Assert.Contains(files, f => f.Name == "RetiredSourceTests.cs");
        Assert.Empty(files.Where(f => Name.IsMatch(f.Name) || Name.IsMatch(File.ReadAllText(f.FullName)))
            .Select(f => Path.GetRelativePath(root.FullName, f.FullName)));
    }
}
