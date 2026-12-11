using PrMonitor.Models;
using PrMonitor.Services;
using Xunit;

namespace PrMonitor.Tests.Services;

public class PrEventServiceTests
{
    private static PullRequestInfo PR(int number, string author = "me", string host = "https://github.com") => new()
    {
        Number = number,
        Title = "Test",
        Url = $"{host}/org/repo/pull/{number}",
        Repository = "org/repo",
        Author = author,
    };

    // ── Availability check ─────────────────────────────────────────────

    [Theory]
    [InlineData(0, "[]", "", true, true, "Event subscriptions are enabled for your account.")]
    [InlineData(-1, null, null, false, false, "The GitHub CLI (gh) could not be run.")]
    [InlineData(1, "", "event subscriptions are in preview and not enabled for this account: HTTP 403: Event subscriptions are not enabled for this account (https://api.github.com/event-subscriptions)\n",
        false, true, "Event subscriptions are not enabled for your GitHub account yet (preview).")]
    [InlineData(1, "", "unknown command \"event\" for \"gh\"\n", false, true, "Requires GitHub CLI 2.105 or newer.")]
    [InlineData(1, "", "\nHTTP 502: Bad Gateway\nsecond line\n", false, false, "HTTP 502: Bad Gateway")]
    [InlineData(1, "", "HTTP 403: SAML SSO is not enabled for this token\n", false, false, "HTTP 403: SAML SSO is not enabled for this token")]
    [InlineData(4, "", "", false, false, "gh exited with code 4.")]
    public void ClassifyAvailability_MapsGhOutcomeToMessage_OnlyDefinitiveWhenGitHubOrGhSaysNo(
        int exitCode, string? output, string? stderr, bool ready, bool definitive, string message)
    {
        var result = PrEventService.ClassifyAvailability(exitCode, output, stderr);

        Assert.Equal(ready, result.IsReady);
        Assert.Equal(definitive, result.IsDefinitive);
        Assert.Equal(message, result.Message);
    }

    [Theory]
    [InlineData(null, 5, true)]    // inconclusive, long enough ago
    [InlineData(null, 4, false)]   // inconclusive, too recent
    [InlineData(false, 60, false)] // definitively unavailable: only a Settings save checks again
    [InlineData(true, 60, false)]  // available
    public void ShouldRecheckAvailability_OnlyAfterAnInconclusiveCheck(bool? available, int minutesAgo, bool expected)
    {
        var now = new DateTimeOffset(2026, 12, 11, 12, 0, 0, TimeSpan.Zero);

        Assert.Equal(expected, PrEventService.ShouldRecheckAvailability(available, now.AddMinutes(-minutesAgo), now));
    }

    // ── Subscription cleanup ───────────────────────────────────────────

    [Theory]
    [InlineData("https://api.github.com/event-subscriptions/sub_dcbed6bd4db4/events", "sub_dcbed6bd4db4")]
    [InlineData("https://api.github.com/event-subscriptions//events", null)]
    [InlineData("https://api.github.com/event-subscriptions/sub_1/other", null)]
    [InlineData("https://api.github.com/event-subscriptions/a b/events", null)]
    [InlineData("https://example.com/event-subscriptions/sub_1/events", null)]
    public void SubscriptionIdFromEventsUrl_OnlyAcceptsTheEventsUrlShape(string eventsUrl, string? expected)
    {
        Assert.Equal(expected, PrEventService.SubscriptionIdFromEventsUrl(eventsUrl));
    }

    // ── Watched PRs ────────────────────────────────────────────────────

    [Fact]
    public void SelectWatchedPrs_OwnPrsOnly_AutoMergeFirst_GitHubComOnly_Deduplicated()
    {
        var snapshot = new PollSnapshot
        {
            AutoMergePrs = [PR(1)],
            HotfixPrs = [PR(2), PR(3, author: "someone-else")],
            MyPrs = [PR(4), PR(1), PR(5, host: "https://ghe.example.com")],
            DraftPrs = [PR(6)],
            ReviewRequestedPrs = [PR(7, author: "someone-else")],
        };

        var watched = PrEventService.SelectWatchedPrs(snapshot, "Me", max: 20);

        Assert.Equal([1, 2, 4, 6], watched.Select(p => p.Number));
    }

    [Fact]
    public void SelectWatchedPrs_MoreThanMax_KeepsTheFirst()
    {
        var snapshot = new PollSnapshot { AutoMergePrs = [PR(1), PR(2)], MyPrs = [PR(3)] };

        var watched = PrEventService.SelectWatchedPrs(snapshot, "me", max: 2);

        Assert.Equal([1, 2], watched.Select(p => p.Number));
    }

    // ── Stream parsing ─────────────────────────────────────────────────

    [Theory]
    [InlineData("data: {\"type\":\"com.github.pull_request.state.changed.v1\"}", true)]
    [InlineData("{\"type\":\"com.github.pull_request.state.changed.v1\"}", true)]
    [InlineData("", false)]
    [InlineData(": keep-alive", false)]
    [InlineData("event: message", false)]
    [InlineData("id: 42", false)]
    [InlineData("retry: 3000", false)]
    public void IsEventLine_OnlyPayloadLinesCount(string line, bool isEvent)
    {
        Assert.Equal(isEvent, PrEventService.IsEventLine(line));
    }

    // ── Reconnect backoff ──────────────────────────────────────────────

    [Theory]
    [InlineData(0, 5)]
    [InlineData(1, 30)]
    [InlineData(3, 120)]
    [InlineData(10, 900)]
    public void RetryDelay_BacksOffAfterFailures_CappedAtFifteenMinutes(int failures, int seconds)
    {
        Assert.Equal(TimeSpan.FromSeconds(seconds), PrEventService.RetryDelay(failures));
    }

    [Theory]
    [InlineData(0, 0, 1)]      // create or connect failed
    [InlineData(3, 30, 4)]     // stream dropped (or 404'd) right after connecting
    [InlineData(5, 60, 0)]     // connected for a while: healthy, whatever ended it
    [InlineData(5, 600, 0)]    // idle timeout after 10 minutes
    public void NextFailureCount_ResetsOnlyAfterAHealthyConnection(int failures, int connectedSeconds, int expected)
    {
        Assert.Equal(expected, PrEventService.NextFailureCount(failures, TimeSpan.FromSeconds(connectedSeconds)));
    }
}
