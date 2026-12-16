using System.Text.Json;
using Microsoft.Agents.Hosting.Cli.Core;

namespace Microsoft.Agents.Hosting.Cli.Tests;

public sealed class CommandLineArgumentTests
{
    [Theory]
    [InlineData("dev")]
    [InlineData("f0f0f0f0-1111-2222-3333-444444444444")]
    [InlineData("cr1_agent.v2:+x")]
    [InlineData(@"C:\Users\me\fork-1")]
    [InlineData("--agent-id")]
    public void Quote_ForWindows_LeavesAValueThatNeedsNoQuotingUnchanged(string value)
    {
        Assert.Equal(value, CommandLineArgument.Quote(value, forWindows: true));
    }

    [Theory]
    [InlineData("dev")]
    [InlineData("/home/me/fork-1")]
    [InlineData("cr1_agent.v2:+x")]
    [InlineData("-a.b:c")]
    public void Quote_OutsideWindows_LeavesAValueThatNeedsNoQuotingUnchanged(string value)
    {
        Assert.Equal(value, CommandLineArgument.Quote(value, forWindows: false));
    }

    [Theory]
    [InlineData(@"C:\Users\me\My Agents", @"'C:\Users\me\My Agents'")]
    [InlineData(@"C:\work\$HOME", @"'C:\work\$HOME'")]
    [InlineData("$(whoami)", "'$(whoami)'")]
    [InlineData("agent`1", "'agent`1'")]
    [InlineData(@"say ""hi""", @"'say ""hi""'")]
    [InlineData("/tmp/O'Brien/$HOME", "'/tmp/O''Brien/$HOME'")]
    [InlineData("O\u2019Brien \u2018a\u2019 \u201Ab\u201B", "'O\u2019\u2019Brien \u2018\u2018a\u2019\u2019 \u201A\u201Ab\u201B\u201B'")]
    [InlineData("say \u201Chi\u201D \u201E$x", "'say \u201Chi\u201D \u201E$x'")]
    [InlineData(@"C:\My Agents\", @"'C:\My Agents\'")]
    [InlineData("", "''")]
    [InlineData("@team", "'@team'")]
    [InlineData("=dev", "'=dev'")]
    [InlineData("dev,", "'dev,'")]
    [InlineData("Café", "'Café'")]
    [InlineData("-a.b", "'-a.b'")]
    [InlineData("-dev:", "'-dev:'")]
    public void Quote_ForWindows_WrapsTheValueInAPowerShellLiteral(string value, string expected)
    {
        Assert.Equal(expected, CommandLineArgument.Quote(value, forWindows: true));
    }

    [Theory]
    [InlineData("My Agents", "'My Agents'")]
    [InlineData(@"say ""hi""", @"'say ""hi""'")]
    [InlineData("it's", @"'it'\''s'")]
    [InlineData("", "''")]
    [InlineData("Cost $5 and `whoami`", "'Cost $5 and `whoami`'")]
    [InlineData(@"C:\dir", @"'C:\dir'")]
    [InlineData("=dev", "'=dev'")]
    [InlineData("Sales!Bot", "'Sales!Bot'")]
    public void Quote_OutsideWindows_WrapsTheValueInSingleQuotes(string value, string expected)
    {
        Assert.Equal(expected, CommandLineArgument.Quote(value, forWindows: false));
    }

    [Fact]
    public void Quote_UsesTheShellOfThisPlatform()
    {
        Assert.Equal(OperatingSystem.IsWindows() ? "'it''s'" : @"'it'\''s'", CommandLineArgument.Quote("it's"));
    }

    [Theory]
    [InlineData("""{"name":"fic","audiences":["api://AzureADTokenExchange"]}""", """'{\"name\":\"fic\",\"audiences\":[\"api://AzureADTokenExchange\"]}'""")]
    [InlineData("""{"path":"C:\\dir\\"}""", """'{\"path\":\"C:\\dir\\\\\"}'""")]
    [InlineData("""{"owner":"O'Brien"}""", """'{\"owner\":\"O''Brien\"}'""")]
    public void QuoteJson_ForWindows_EscapesTheDoubleQuotesInAPowerShellLiteral(string json, string expected)
    {
        Assert.Equal(expected, CommandLineArgument.QuoteJson(json, forWindows: true));
    }

    [Theory]
    [InlineData("""{"name":"fic","audiences":["api://AzureADTokenExchange"]}""", """'{"name":"fic","audiences":["api://AzureADTokenExchange"]}'""")]
    [InlineData("""{"path":"/dir\\"}""", """'{"path":"/dir\\"}'""")]
    [InlineData("""{"owner":"O'Brien"}""", """'{"owner":"O'\''Brien"}'""")]
    public void QuoteJson_OutsideWindows_WrapsTheJsonInSingleQuotes(string json, string expected)
    {
        Assert.Equal(expected, CommandLineArgument.QuoteJson(json, forWindows: false));
    }

    [Fact]
    public void QuoteJson_UsesTheShellOfThisPlatform()
    {
        Assert.Equal(OperatingSystem.IsWindows() ? """'{\"a\":1}'""" : """'{"a":1}'""", CommandLineArgument.QuoteJson("""{"a":1}"""));
    }

    [Fact]
    public void QuoteJson_ForWindows_EscapesTheCharactersCmdInterpretsSoTheJsonArrivesUnchanged()
    {
        var quoted = CommandLineArgument.QuoteJson("""{"subject":"%USERNAME%!PATH!^a|b (c)"}""", forWindows: true);

        Assert.Equal("""'{\"subject\":\"\u0025USERNAME\u0025\u0021PATH\u0021\u005ea\u007cb \u0028c\u0029\"}'""", quoted);
        Assert.Equal("%USERNAME%!PATH!^a|b (c)", JsonDocument.Parse(quoted[1..^1].Replace("\\\"", "\"", StringComparison.Ordinal)).RootElement.GetProperty("subject").GetString());
    }

    [Fact]
    public void QuoteJson_OutsideWindows_KeepsTheCharactersCmdWouldInterpret()
    {
        Assert.Equal("""'{"subject":"%USERNAME%!^|()"}'""", CommandLineArgument.QuoteJson("""{"subject":"%USERNAME%!^|()"}""", forWindows: false));
    }
}
