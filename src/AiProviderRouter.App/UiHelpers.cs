using System.Globalization;
using AiProviderRouter.Core.Models;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace AiProviderRouter.App;

public static class ThemeHelper
{
    public static Brush GetBrush(string key) => GetBrush(App.Current.CurrentTheme, key);

    public static Brush GetBrush(ElementTheme theme, string key)
    {
        var dictionaryKey = theme == ElementTheme.Light ? "Light" : "Default";
        var resources = Application.Current.Resources;
        if (resources.ThemeDictionaries.TryGetValue(dictionaryKey, out var dictionary) &&
            dictionary is ResourceDictionary themeDictionary &&
            themeDictionary.TryGetValue(key, out var value) &&
            value is Brush brush)
        {
            return brush;
        }

        if (resources.TryGetValue(key, out var fallback) && fallback is Brush fallbackBrush)
        {
            return fallbackBrush;
        }

        return new SolidColorBrush(Color.FromArgb(0, 0, 0, 0));
    }
}

public static class FormatHelper
{
    public static string Compact(long value)
    {
        var abs = Math.Abs(value);
        if (abs < 1000)
        {
            return value.ToString(CultureInfo.InvariantCulture);
        }

        if (abs < 1_000_000)
        {
            return (value / 1000.0).ToString(abs < 10_000 ? "0.00" : abs < 100_000 ? "0.0" : "0", CultureInfo.InvariantCulture) + "k";
        }

        return (value / 1_000_000.0).ToString("0.00", CultureInfo.InvariantCulture) + "M";
    }

    public static string Number(long value) => value.ToString("N0", CultureInfo.InvariantCulture);

    public static string Latency(double milliseconds)
    {
        if (milliseconds <= 0)
        {
            return "—";
        }

        if (milliseconds < 1)
        {
            return "<1 ms";
        }

        if (milliseconds < 1000)
        {
            return $"{milliseconds:0} ms";
        }

        return $"{milliseconds / 1000.0:0.00} s";
    }

    public static string Bytes(long bytes)
    {
        if (bytes < 1024)
        {
            return $"{bytes} B";
        }

        if (bytes < 1024 * 1024)
        {
            return $"{bytes / 1024.0:0.0} KB";
        }

        return $"{bytes / (1024.0 * 1024.0):0.00} MB";
    }

    public static string Uptime(TimeSpan span)
    {
        if (span.TotalSeconds < 60)
        {
            return $"{(int)Math.Max(0, span.TotalSeconds)}s";
        }

        if (span.TotalMinutes < 60)
        {
            return $"{(int)span.TotalMinutes}m";
        }

        if (span.TotalHours < 24)
        {
            return $"{(int)span.TotalHours}h {span.Minutes}m";
        }

        return $"{(int)span.TotalDays}d {span.Hours}h";
    }

    public static string ShortSession(string? sessionId)
    {
        if (string.IsNullOrEmpty(sessionId))
        {
            return "—";
        }

        return sessionId.Length <= 12 ? sessionId : sessionId[..12] + "…";
    }

    public static string SessionSourceLabel(SessionSource source) => source switch
    {
        SessionSource.Preserved => "Client-supplied header",
        SessionSource.DerivedFromConversation => "Injected · first user message fingerprint",
        SessionSource.DerivedFromKey => "Injected · explicit body key",
        SessionSource.DerivedFromPreviousResponse => "Injected · chained from previous response",
        SessionSource.Generated => "Injected · random (no conversation anchor)",
        _ => "Not present",
    };

    public static string OutcomeLabel(RequestRecord record) => record.Outcome switch
    {
        RequestOutcome.Success => "Success",
        RequestOutcome.HttpError => "Upstream HTTP error",
        RequestOutcome.UpstreamError => "Router / upstream failure",
        RequestOutcome.Canceled => "Canceled by client",
        _ => record.Outcome.ToString(),
    };

    public static string InFlightPhaseLabel(InFlightPhase phase) => phase switch
    {
        InFlightPhase.Preparing => "Preparing request",
        InFlightPhase.WaitingForUpstream => "Waiting for upstream",
        InFlightPhase.ReceivingResponse => "Receiving response",
        InFlightPhase.StreamingResponse => "Streaming response",
        _ => phase.ToString(),
    };

    public static TimeSpan UptimeFrom(DateTimeOffset? startedAtUtc) =>
        startedAtUtc is null ? TimeSpan.Zero : DateTimeOffset.UtcNow - startedAtUtc.Value;
}
