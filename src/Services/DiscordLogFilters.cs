using System.Net;

using Serilog.Events;

namespace IgorBot.Services;

/// <summary>
///     Drops Discord warnings for member and ban lookups that reconciliation expects to 404.
/// </summary>
internal static class DiscordLogFilters
{
    internal const string NonSuccessTemplate =
        "Received non-success status code {code} making a request to {url}";

    public static bool IsExpectedMemberOrBanNotFound(LogEvent logEvent)
    {
        if (logEvent.Level != LogEventLevel.Warning ||
            logEvent.MessageTemplate.Text != NonSuccessTemplate)
        {
            return false;
        }

        if (!logEvent.Properties.TryGetValue("SourceContext", out LogEventPropertyValue? source) ||
            source is not ScalarValue { Value: string context } ||
            !context.StartsWith("DSharpPlus.Net.", StringComparison.Ordinal))
        {
            return false;
        }

        if (!logEvent.Properties.TryGetValue("code", out LogEventPropertyValue? code) || !IsNotFound(code))
        {
            return false;
        }

        return logEvent.Properties.TryGetValue("url", out LogEventPropertyValue? url) &&
               url is ScalarValue { Value: string address } &&
               IsMemberOrBanLookup(address);
    }

    private static bool IsNotFound(LogEventPropertyValue value)
    {
        if (value is not ScalarValue scalar)
        {
            return false;
        }

        return scalar.Value switch
        {
            HttpStatusCode.NotFound => true,
            int number => number == (int)HttpStatusCode.NotFound,
            long number => number == (long)HttpStatusCode.NotFound,
            string text => text.Equals("NotFound", StringComparison.OrdinalIgnoreCase) || text == "404",
            _ => false
        };
    }

    internal static bool IsMemberOrBanLookup(string url)
    {
        const string guilds = "/guilds/";
        int guildsAt = url.IndexOf(guilds, StringComparison.Ordinal);
        if (guildsAt < 0)
        {
            return false;
        }

        int idStart = guildsAt + guilds.Length;
        int idEnd = url.IndexOf('/', idStart);
        if (idEnd <= idStart || !AllDigits(url.AsSpan(idStart, idEnd - idStart)))
        {
            return false;
        }

        ReadOnlySpan<char> rest = url.AsSpan(idEnd);
        if (rest.StartsWith("/members/", StringComparison.Ordinal))
        {
            return TrailingSnowflake(rest["/members/".Length..]);
        }

        if (rest.StartsWith("/bans/", StringComparison.Ordinal))
        {
            return TrailingSnowflake(rest["/bans/".Length..]);
        }

        return false;
    }

    private static bool TrailingSnowflake(ReadOnlySpan<char> value)
    {
        int end = value.IndexOfAny('?', '#', '/');
        ReadOnlySpan<char> id = end < 0 ? value : value[..end];
        if (id.IsEmpty || !AllDigits(id))
        {
            return false;
        }

        return end < 0 || value[end] is '?' or '#';
    }

    private static bool AllDigits(ReadOnlySpan<char> value)
    {
        foreach (char character in value)
        {
            if (!char.IsDigit(character))
            {
                return false;
            }
        }

        return true;
    }
}
