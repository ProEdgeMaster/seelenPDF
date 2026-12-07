using Seelen.PrintSupport.Core.Profiles;
using Xunit;

namespace Seelen.PrintSupport.Tests;

public sealed class TemplateEngineTests
{
    [Fact]
    public void ResolveFileName_ReplacesTokensAndSanitizesInvalidChars()
    {
        var ts = new DateTimeOffset(2026, 12, 6, 14, 5, 9, TimeSpan.Zero);
        var ctx = new TemplateContext("Invoice: Q4/2026*", "Report <Final>", "Ana", ts, Counter: 3);

        var name = TemplateEngine.ResolveFileName("<Date>_<Title>_#<Counter>", ctx);

        Assert.Equal("2026-12-06_Report _Final__#3", name);
    }

    [Fact]
    public void ResolveFolder_BlocksPathTraversalAndExpandsTokens()
    {
        var ts = new DateTimeOffset(2026, 12, 6, 14, 5, 9, TimeSpan.Zero);
        var ctx = new TemplateContext("Job", Timestamp: ts);

        Assert.Null(TemplateEngine.ResolveFolder(@"C:\Docs\..\Secret", ctx));

        var ok = TemplateEngine.ResolveFolder(@"%USERPROFILE%\PDFs\<Date>", ctx);
        Assert.NotNull(ok);
        Assert.EndsWith("2026-12-06", ok);
    }

    [Fact]
    public void ResolveUniqueFilePath_IncrementsWhenFileExists()
    {
        using var dir = new TempDir("SeelenUnique_");
        var first = Path.Combine(dir.Path, "report.pdf");
        File.WriteAllText(first, "1");

        var second = TemplateEngine.ResolveUniqueFilePath(dir.Path, "report", ".pdf", uniqueOnly: true);
        Assert.Equal(Path.Combine(dir.Path, "report (2).pdf"), second);

        var overwrite = TemplateEngine.ResolveUniqueFilePath(dir.Path, "report", ".pdf", uniqueOnly: false);
        Assert.Equal(first, overwrite);
    }

    [Fact]
    public void ResolveFolder_SanitizesUncAndSeparatorInjectionInTokens()
    {
        var ctx = new TemplateContext(@"\\evil\share\..\escape", @"sub\dir:evil");
        var folder = TemplateEngine.ResolveFolder(@"C:\PDFs\<PrintJobName>\<Title>", ctx);

        Assert.NotNull(folder);
        Assert.StartsWith(@"C:\PDFs\", folder, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(@"\\evil", folder);
    }
}
