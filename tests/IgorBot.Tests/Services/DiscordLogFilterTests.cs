using System.Net;

using FluentAssertions;

using IgorBot.Services;

using Serilog.Events;
using Serilog.Parsing;

namespace IgorBot.Tests.Services;

public sealed class DiscordLogFilterTests
{
    private const string Template = DiscordLogFilters.NonSuccessTemplate;

    [Theory]
    [InlineData("https://discord.com/api/v10/guilds/881303552696414290/members/244890837601878028")]
    [InlineData("https://discord.com/api/v10/guilds/1/bans/2")]
    [InlineData("https://discord.com/api/v10/guilds/1/members/2?foo=1")]
    public void ExpectedMemberAndBanNotFound_IsExcluded(string url)
    {
        DiscordLogFilters.IsExpectedMemberOrBanNotFound(Event(url, HttpStatusCode.NotFound)).Should().BeTrue();
        DiscordLogFilters.IsExpectedMemberOrBanNotFound(Event(url, "NotFound")).Should().BeTrue();
    }

    [Theory]
    [InlineData("https://discord.com/api/v10/guilds/1/channels/2")]
    [InlineData("https://discord.com/api/v10/guilds/1/messages/2")]
    [InlineData("https://discord.com/api/v10/guilds/1/members/2/roles/3")]
    [InlineData("https://discord.com/api/v10/guilds/1/bans")]
    public void OtherNotFoundWarnings_AreKept(string url)
    {
        DiscordLogFilters.IsExpectedMemberOrBanNotFound(Event(url, HttpStatusCode.NotFound)).Should().BeFalse();
    }

    [Theory]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.TooManyRequests)]
    [InlineData(HttpStatusCode.InternalServerError)]
    public void NonNotFoundWarnings_AreKept(HttpStatusCode code)
    {
        DiscordLogFilters.IsExpectedMemberOrBanNotFound(
            Event("https://discord.com/api/v10/guilds/1/members/2", code)).Should().BeFalse();
    }

    [Fact]
    public void NonWarningAndForeignSources_AreKept()
    {
        LogEvent information = Event(
            "https://discord.com/api/v10/guilds/1/members/2", HttpStatusCode.NotFound, LogEventLevel.Information);
        DiscordLogFilters.IsExpectedMemberOrBanNotFound(information).Should().BeFalse();

        LogEvent foreign = Event(
            "https://discord.com/api/v10/guilds/1/members/2",
            HttpStatusCode.NotFound,
            source: "IgorBot.Services.StatusPanelReconciliationService");
        DiscordLogFilters.IsExpectedMemberOrBanNotFound(foreign).Should().BeFalse();

        LogEvent otherTemplate = new(
            DateTimeOffset.UtcNow,
            LogEventLevel.Warning,
            null,
            new MessageTemplateParser().Parse("Something else {code} {url}"),
            [
                new LogEventProperty("SourceContext", new ScalarValue("DSharpPlus.Net.RestClient")),
                new LogEventProperty("code", new ScalarValue(HttpStatusCode.NotFound)),
                new LogEventProperty("url", new ScalarValue("https://discord.com/api/v10/guilds/1/bans/2"))
            ]);
        DiscordLogFilters.IsExpectedMemberOrBanNotFound(otherTemplate).Should().BeFalse();
    }

    private static LogEvent Event(
        string url,
        object code,
        LogEventLevel level = LogEventLevel.Warning,
        string source = "DSharpPlus.Net.RestClient") =>
        new(
            DateTimeOffset.UtcNow,
            level,
            null,
            new MessageTemplateParser().Parse(Template),
            [
                new LogEventProperty("SourceContext", new ScalarValue(source)),
                new LogEventProperty("code", new ScalarValue(code)),
                new LogEventProperty("url", new ScalarValue(url))
            ]);
}
