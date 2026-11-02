using Decklet.Core.Parsing;
using Xunit;

namespace Decklet.Core.Tests;

public class TerminalRulesTests
{
    [Fact]
    public void ParseSplitsOnFirstEquals()
    {
        var rules = TerminalRules.Parse("nginx.exe=start /b nginx.exe --flag=1");
        Assert.Single(rules);
        Assert.Equal("nginx.exe", rules[0].DetectFile);
        Assert.Equal("start /b nginx.exe --flag=1", rules[0].Command);
    }

    [Fact]
    public void ParseSkipsCommentsBlanksAndBadLines()
    {
        var rules = TerminalRules.Parse("""
            # 注释行
            nginx.exe=start /b nginx

            package.json=npm run dev
            没有等号的行
            =只有指令
            """);
        Assert.Equal(2, rules.Count);
        Assert.Equal("nginx.exe", rules[0].DetectFile);
        Assert.Equal("package.json", rules[1].DetectFile);
    }

    [Fact]
    public void ParseAllowsEmptyCommand()
    {
        var rules = TerminalRules.Parse("just-open=");
        Assert.Single(rules);
        Assert.Equal("", rules[0].Command);
    }

    [Fact]
    public void ParseNullReturnsEmpty() => Assert.Empty(TerminalRules.Parse(null));

    [Fact]
    public void ParseReadsAdminAndKeepTags()
    {
        var rules = TerminalRules.Parse("svc.exe=run svc|admin|keep");
        Assert.Single(rules);
        Assert.Equal("run svc", rules[0].Command);
        Assert.True(rules[0].Admin);
        Assert.True(rules[0].Keep);
    }

    [Fact]
    public void ParseAdminTagCaseInsensitiveAndAlone()
    {
        var rules = TerminalRules.Parse("a.exe=cmd|ADMIN");
        Assert.Single(rules);
        Assert.True(rules[0].Admin);
        Assert.Null(rules[0].Keep);
        Assert.Equal("cmd", rules[0].Command);
    }

    [Fact]
    public void ParsePlainLineHasNoOverrides()
    {
        var rules = TerminalRules.Parse("a.exe=cmd");
        Assert.Null(rules[0].Admin);
        Assert.Null(rules[0].Keep);
    }

    [Fact]
    public void ToLineRoundTripsTags()
    {
        var rule = new TerminalRule("nginx.exe", "start /b nginx.exe", Admin: true);
        var parsed = TerminalRules.Parse(TerminalRules.ToLine(rule));
        Assert.Single(parsed);
        Assert.Equal("start /b nginx.exe", parsed[0].Command);
        Assert.True(parsed[0].Admin);
        Assert.Null(parsed[0].Keep);
    }

    [Fact]
    public void ToLineOmitsUnsetTags()
    {
        var line = TerminalRules.ToLine(new TerminalRule("a.exe", "cmd"));
        Assert.Equal("a.exe=cmd", line);
    }

    [Fact]
    public void MatchFindsExistingFilesInOrder()
    {
        var dir = Path.Combine(Path.GetTempPath(), "decklet-rules-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            File.WriteAllText(Path.Combine(dir, "package.json"), "{}");
            File.WriteAllText(Path.Combine(dir, "docker-compose.yml"), "");
            var rules = TerminalRules.Parse("""
                nginx.exe=start /b nginx
                docker-compose.yml=docker compose up -d
                package.json=npm run dev
                """);

            var matched = TerminalRules.Match(rules, dir);

            Assert.Equal(["docker-compose.yml", "package.json"], matched.Select(m => m.DetectFile));
            Assert.Equal("docker compose up -d", matched[0].Command);
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    [Fact]
    public void MatchReturnsEmptyWhenNothingExists()
    {
        var dir = Path.Combine(Path.GetTempPath(), "decklet-rules-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var rules = TerminalRules.Parse("nginx.exe=start /b nginx");
            Assert.Empty(TerminalRules.Match(rules, dir));
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    [Fact]
    public void MatchIsCaseInsensitiveOnWindowsFileNames()
    {
        var dir = Path.Combine(Path.GetTempPath(), "decklet-rules-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            File.WriteAllText(Path.Combine(dir, "Nginx.EXE"), "");
            var rules = TerminalRules.Parse("nginx.exe=start /b nginx");
            Assert.Single(TerminalRules.Match(rules, dir));
        }
        finally { Directory.Delete(dir, recursive: true); }
    }
}
