using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using PrMonitor.Models;
using PrMonitor.Settings;

namespace PrMonitor.Services;

/// <summary>
/// Listens to GitHub event subscriptions (a preview, the API behind <c>gh event listen</c>) on your
/// own open PRs and triggers an early poll when one of them changes, so a finished CI run, a review
/// or a merge shows up within seconds instead of after the polling interval.
/// </summary>
/// <remarks>
/// Polling stays the source of truth: an event only says "something changed", and new PRs are
/// still found by the search poll. Each watched PR has one subscription, created with a short-lived
/// <c>gh event subscription create</c>, and one server-sent-events stream read in-process over
/// shared HTTP/2 connections. A long-running <c>gh event listen</c> per PR would cost ~65 MB each and
/// outlive the app when it is killed.
/// </remarks>
public sealed class PrEventService : IDisposable
{
    internal const int MaxWatchedPrs = 20;

    internal static readonly string[] EventTypes =
    [
        "com.github.pull_request.check_suite.status.changed.v1",
        "com.github.pull_request.state.changed.v1",
        "com.github.pull_request.review.submitted.v1",
        "com.github.pull_request.head.changed.v1",
        "com.github.pull_request.merge_conflict.v1",
    ];

    /// <summary>Wait after an event before polling, so check suites finishing together cost one poll.</summary>
    private static readonly TimeSpan EventDebounce = TimeSpan.FromSeconds(5);

    /// <summary>Minimum time between two event-triggered polls (each poll is three GraphQL searches).</summary>
    private static readonly TimeSpan MinTimeBetweenEventPolls = TimeSpan.FromSeconds(30);

    /// <summary>A stream that stays silent this long is reconnected, in case the connection died unnoticed.</summary>
    private static readonly TimeSpan StreamIdleTimeout = TimeSpan.FromMinutes(10);

    /// <summary>How long a stream must have stayed connected to count as healthy (see <see cref="NextFailureCount"/>).</summary>
    private static readonly TimeSpan MinHealthyConnection = TimeSpan.FromMinutes(1);

    /// <summary>After an inconclusive availability check (e.g. no network yet at startup), check again this often.</summary>
    internal static readonly TimeSpan AvailabilityRecheckInterval = TimeSpan.FromMinutes(5);

    private static readonly HttpClient Http = new(new SocketsHttpHandler
    {
        PooledConnectionLifetime = TimeSpan.FromHours(1),
        // The streams never end, so they must not queue behind the server's per-connection stream limit.
        EnableMultipleHttp2Connections = true,
    })
    {
        // Streams stay open indefinitely; idleness is handled by StreamIdleTimeout.
        Timeout = Timeout.InfiniteTimeSpan,
        DefaultRequestVersion = HttpVersion.Version20,
        DefaultVersionPolicy = HttpVersionPolicy.RequestVersionOrLower,
    };

    private sealed class Listener(CancellationTokenSource cts)
    {
        public CancellationTokenSource Cts { get; } = cts;

        /// <summary>Set when the PR left the watched list: its subscription is deleted to free a place under the account limit.</summary>
        public volatile bool DeleteSubscriptionOnStop;
    }

    internal sealed record Availability(bool IsReady, bool IsDefinitive, string Message);

    private readonly AppSettings _settings;
    private readonly DiagnosticsLogger _logger;
    private readonly object _gate = new();
    private readonly Dictionary<string, Listener> _listeners = new(StringComparer.OrdinalIgnoreCase);
    private readonly CancellationTokenSource _disposeCts = new();
    /// <summary>At most this many short-lived <c>gh</c> calls at once (~65 MB each), so 20 listeners starting together don't spike memory.</summary>
    private readonly SemaphoreSlim _ghSlots = new(2, 2);
    private PollingService? _polling;
    private Task<string?>? _tokenTask;
    /// <summary>True: usable. False: definitively not (preview not enabled, gh too old). Null: not known yet.</summary>
    private bool? _available;
    private bool _availabilityCheckRunning;
    private DateTimeOffset _lastAvailabilityCheck = DateTimeOffset.MinValue;
    private string? _lastAvailabilityProblem;
    private bool _refreshPending;
    private DateTimeOffset _lastEventRefresh = DateTimeOffset.MinValue;

    public PrEventService(AppSettings settings, DiagnosticsLogger logger)
    {
        _settings = settings;
        _logger = logger;
    }

    public void Subscribe(PollingService polling)
    {
        _polling = polling;
        polling.Polled += (_, snapshot) =>
        {
            MaybeRecheckAvailability();
            Reconcile(snapshot);
        };
    }

    /// <summary>
    /// Applies <see cref="AppSettings.UseEventSubscriptions"/>: stops every listener (and deletes its
    /// subscription) when it is off, and checks availability until it succeeds when it is on.
    /// </summary>
    public void ApplySettings()
    {
        if (!_settings.UseEventSubscriptions)
        {
            StopAll(deleteSubscriptions: true);
            return;
        }

        if (_available != true)
            _ = EnableAsync();
    }

    private void MaybeRecheckAvailability()
    {
        bool recheck;
        lock (_gate)
        {
            recheck = _settings.UseEventSubscriptions
                      && !_availabilityCheckRunning
                      && ShouldRecheckAvailability(_available, _lastAvailabilityCheck, DateTimeOffset.UtcNow);
        }
        if (recheck)
            _ = EnableAsync();
    }

    internal static bool ShouldRecheckAvailability(bool? available, DateTimeOffset lastCheck, DateTimeOffset now) =>
        available is null && now - lastCheck >= AvailabilityRecheckInterval;

    private async Task EnableAsync()
    {
        lock (_gate)
        {
            if (_availabilityCheckRunning) return;
            _availabilityCheckRunning = true;
        }
        try
        {
            await CheckAvailabilityAsync();
        }
        finally
        {
            lock (_gate) _availabilityCheckRunning = false;
        }
    }

    /// <summary>
    /// Checks with a call that creates nothing whether event subscriptions work for this account,
    /// and records the outcome: a successful check (also one run from the Settings window) starts the
    /// listeners, a definitive "no" keeps them off, an inconclusive failure is checked again later.
    /// </summary>
    public async Task<AnalyzerCheckResult> CheckAvailabilityAsync()
    {
        var (output, stderr, exitCode) = await GhCli.RunAsync(
            _logger, "PrEventService", CancellationToken.None, "event", "subscription", "list", "--json", "id");
        var result = ClassifyAvailability(exitCode, output, stderr);

        bool becameAvailable;
        lock (_gate)
        {
            becameAvailable = result.IsReady && _available != true;
            _lastAvailabilityCheck = DateTimeOffset.UtcNow;
            if (result.IsReady || result.IsDefinitive)
                _available = result.IsReady;
            else if (_available != true)
                _available = null; // inconclusive: never overrides a known state
        }

        if (result.IsReady)
        {
            _lastAvailabilityProblem = null;
            if (becameAvailable)
            {
                _logger.Info("PrEventService: event subscriptions available.");
                if (_polling?.LatestSnapshot is { } snapshot)
                    Reconcile(snapshot);
            }
        }
        else if (result.Message != _lastAvailabilityProblem)
        {
            _lastAvailabilityProblem = result.Message;
            _logger.Warn(result.IsDefinitive
                ? $"PrEventService: event subscriptions unavailable, staying on polling only. {result.Message}"
                : $"PrEventService: could not check event subscriptions, trying again later. {result.Message}");
        }

        return new(result.IsReady, result.Message);
    }

    internal static Availability ClassifyAvailability(int exitCode, string? output, string? stderr)
    {
        if (exitCode == 0)
            return new(true, true, "Event subscriptions are enabled for your account.");
        if (output is null && stderr is null)
            return new(false, false, "The GitHub CLI (gh) could not be run.");
        if (IsNotEnabled(stderr))
            return new(false, true, "Event subscriptions are not enabled for your GitHub account yet (preview).");
        if (stderr?.Contains("unknown command", StringComparison.OrdinalIgnoreCase) == true)
            return new(false, true, "Requires GitHub CLI 2.105 or newer.");

        return new(false, false, FirstLine(stderr) ?? $"gh exited with code {exitCode}.");
    }

    /// <summary>Whether GitHub says event subscriptions are not enabled for this account (gh stderr or an API 403 body).</summary>
    internal static bool IsNotEnabled(string? text) =>
        text is not null
        && text.Contains("event subscriptions", StringComparison.OrdinalIgnoreCase)
        && text.Contains("not enabled", StringComparison.OrdinalIgnoreCase);

    private static string? FirstLine(string? text) =>
        text?.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault();

    /// <summary>
    /// The PRs to watch: your own, auto-merge first, then the rest; only github.com (event
    /// subscriptions don't exist on GitHub Enterprise), at most <paramref name="max"/>.
    /// </summary>
    internal static List<PullRequestInfo> SelectWatchedPrs(PollSnapshot snapshot, string? username, int max)
    {
        var ownHotfixes = snapshot.HotfixPrs
            .Where(p => !string.IsNullOrEmpty(username) && p.Author.Equals(username, StringComparison.OrdinalIgnoreCase));

        return snapshot.AutoMergePrs
            .Concat(ownHotfixes)
            .Concat(snapshot.MyPrs)
            .Concat(snapshot.DraftPrs)
            .Where(p => p.Url.StartsWith("https://github.com/", StringComparison.OrdinalIgnoreCase))
            .DistinctBy(p => p.Key, StringComparer.OrdinalIgnoreCase)
            .Take(max)
            .ToList();
    }

    /// <summary>
    /// Whether a line of the event stream carries an event. Server-sent events put the payload on
    /// <c>data:</c> lines; comments (<c>:</c>) and the <c>event:</c>/<c>id:</c>/<c>retry:</c> fields
    /// don't. A bare JSON line counts too, so a stream without SSE framing still works.
    /// </summary>
    internal static bool IsEventLine(string line) =>
        line.Length > 0
        && line[0] != ':'
        && !line.StartsWith("event:", StringComparison.Ordinal)
        && !line.StartsWith("id:", StringComparison.Ordinal)
        && !line.StartsWith("retry:", StringComparison.Ordinal);

    /// <summary>
    /// The subscription id in an events URL (<c>https://api.github.com/event-subscriptions/{id}/events</c>),
    /// or null when the URL has another shape.
    /// </summary>
    internal static string? SubscriptionIdFromEventsUrl(string eventsUrl)
    {
        const string prefix = "https://api.github.com/event-subscriptions/";
        const string suffix = "/events";
        if (!eventsUrl.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
            || !eventsUrl.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
            return null;

        var id = eventsUrl[prefix.Length..^suffix.Length];
        return id.Length > 0 && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-') ? id : null;
    }

    /// <summary>Wait before the next connection attempt: short after a normal end, backing off after failures.</summary>
    internal static TimeSpan RetryDelay(int consecutiveFailures) => consecutiveFailures <= 0
        ? TimeSpan.FromSeconds(5)
        : TimeSpan.FromSeconds(Math.Min(30 * Math.Pow(2, consecutiveFailures - 1), 15 * 60));

    /// <summary>
    /// The failure count after an attempt: a stream that stayed connected for a while was healthy,
    /// whatever ended it (idle timeout, sleep, network drop), so the next attempt comes quickly.
    /// Anything shorter (a failed create, a 404 right after creating, a stream that drops at once)
    /// counts as a failure, so a lasting problem backs off instead of looping every few seconds.
    /// </summary>
    internal static int NextFailureCount(int failures, TimeSpan connectedFor) =>
        connectedFor >= MinHealthyConnection ? 0 : failures + 1;

    // ── Listeners ───────────────────────────────────────────────────────

    private void Reconcile(PollSnapshot snapshot)
    {
        lock (_gate)
        {
            if (_disposeCts.IsCancellationRequested || !_settings.UseEventSubscriptions || _available != true)
                return;

            var wanted = SelectWatchedPrs(snapshot, _settings.GitHubUsername, MaxWatchedPrs)
                .ToDictionary(p => p.Key, p => p.Url, StringComparer.OrdinalIgnoreCase);

            foreach (var key in _listeners.Keys.Where(k => !wanted.ContainsKey(k)).ToList())
            {
                _listeners[key].DeleteSubscriptionOnStop = true;
                Stop(_listeners[key]);
                _listeners.Remove(key);
            }

            foreach (var (key, url) in wanted)
            {
                if (_listeners.ContainsKey(key)) continue;
                var listener = new Listener(CancellationTokenSource.CreateLinkedTokenSource(_disposeCts.Token));
                var token = listener.Cts.Token; // read now: Stop may dispose the source before the task runs
                _listeners[key] = listener;
                _ = Task.Run(() => ListenAsync(key, url, listener, token));
            }
        }
    }

    private void StopAll(bool deleteSubscriptions = false)
    {
        lock (_gate)
        {
            foreach (var listener in _listeners.Values)
            {
                listener.DeleteSubscriptionOnStop = deleteSubscriptions;
                Stop(listener);
            }
            _listeners.Clear();
        }
    }

    private static void Stop(Listener listener)
    {
        listener.Cts.Cancel();
        listener.Cts.Dispose();
    }

    private enum StreamOutcome { Ended, Gone, Unauthorized, NotEnabled, Failed }

    /// <summary>Keeps one PR's subscription stream open until cancelled, reconnecting as needed.</summary>
    private async Task ListenAsync(string key, string prUrl, Listener listener, CancellationToken ct)
    {
        string? eventsUrl = null;
        string? lastProblem = null;
        var failures = 0;

        try
        {
            while (!ct.IsCancellationRequested)
            {
                StreamOutcome outcome;
                string? problem = null;
                var connectedFor = TimeSpan.Zero;
                try
                {
                    if (eventsUrl is null)
                    {
                        string? createProblem;
                        (eventsUrl, outcome, createProblem) = await CreateSubscriptionAsync(prUrl, ct);
                        problem = createProblem;
                    }
                    else
                    {
                        outcome = StreamOutcome.Failed;
                    }

                    if (eventsUrl is not null)
                        (outcome, problem, connectedFor) = await StreamAsync(key, eventsUrl, ct);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception ex)
                {
                    // Before the stream connected. OperationCanceledException without ct: the idle timeout
                    // fired. Anything unexpected is caught too: a dead loop would never be restarted.
                    outcome = StreamOutcome.Failed;
                    problem = ex switch
                    {
                        OperationCanceledException => "the event stream did not answer",
                        HttpRequestException or IOException => ex.Message,
                        _ => $"unexpected {ex.GetType().Name}: {ex.Message}",
                    };
                }

                switch (outcome)
                {
                    case StreamOutcome.NotEnabled:
                        _logger.Warn("PrEventService: GitHub reports event subscriptions are not enabled; stopping all listeners.");
                        lock (_gate) _available = false;
                        StopAll();
                        return;
                    case StreamOutcome.Gone:
                        eventsUrl = null; // expired (24 h) or deleted: create it again
                        problem ??= "the subscription was not found (expired?); creating it again";
                        break;
                    case StreamOutcome.Unauthorized:
                        lock (_gate) _tokenTask = null;
                        break;
                }

                failures = NextFailureCount(failures, connectedFor);
                if (problem is not null && problem != lastProblem)
                    _logger.Warn($"PrEventService: {key}: {problem}");
                lastProblem = problem;

                await Task.Delay(RetryDelay(failures), ct);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Stopped while waiting to reconnect.
        }
        finally
        {
            if (listener.DeleteSubscriptionOnStop && eventsUrl is not null && !_disposeCts.IsCancellationRequested)
                _ = DeleteSubscriptionAsync(key, eventsUrl);
        }
    }

    /// <summary>
    /// Creates (or reuses: creation is idempotent) the subscription and returns its events URL,
    /// or null with the reason it failed.
    /// </summary>
    private async Task<(string? EventsUrl, StreamOutcome Failure, string? Problem)> CreateSubscriptionAsync(
        string prUrl, CancellationToken ct)
    {
        string? output, stderr;
        int exitCode;
        await _ghSlots.WaitAsync(ct);
        try
        {
            (output, stderr, exitCode) = await GhCli.RunAsync(_logger, "PrEventService", ct,
                "event", "subscription", "create", "--resource", prUrl, "--event", string.Join(",", EventTypes),
                "--json", "eventsUrl", "--jq", ".eventsUrl");
        }
        finally
        {
            _ghSlots.Release();
        }
        ct.ThrowIfCancellationRequested();

        if (exitCode == 0 && output?.Trim() is { Length: > 0 } url
            && url.StartsWith("https://api.github.com/", StringComparison.OrdinalIgnoreCase))
            return (url, StreamOutcome.Failed, null);

        if (IsNotEnabled(stderr))
            return (null, StreamOutcome.NotEnabled, null);

        var reason = FirstLine(stderr)
                     ?? (output is null ? "gh could not be run or timed out" : $"gh exited with code {exitCode}");
        return (null, StreamOutcome.Failed, $"could not create the event subscription: {reason}");
    }

    /// <summary>Deletes the subscription of a PR that is no longer watched, freeing a place under the account limit.</summary>
    private async Task DeleteSubscriptionAsync(string key, string eventsUrl)
    {
        if (SubscriptionIdFromEventsUrl(eventsUrl) is not { } id)
            return;

        var ct = _disposeCts.Token;
        try
        {
            await _ghSlots.WaitAsync(ct);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        try
        {
            var (output, stderr, exitCode) = await GhCli.RunAsync(_logger, "PrEventService", ct,
                "event", "subscription", "delete", id);
            if (exitCode == 0)
                _logger.Info($"PrEventService: {key}: subscription deleted.");
            else if (output is not null)
                _logger.Warn($"PrEventService: {key}: could not delete subscription {id}: {FirstLine(stderr) ?? $"exit {exitCode}"}");
        }
        finally
        {
            _ghSlots.Release();
        }
    }

    private async Task<(StreamOutcome Outcome, string? Problem, TimeSpan ConnectedFor)> StreamAsync(
        string key, string eventsUrl, CancellationToken ct)
    {
        Task<string?> tokenTask;
        lock (_gate) tokenTask = _tokenTask ??= FetchTokenAsync();
        var token = await tokenTask.WaitAsync(ct);
        if (token is null)
        {
            lock (_gate) if (ReferenceEquals(_tokenTask, tokenTask)) _tokenTask = null;
            return (StreamOutcome.Failed, "could not get a GitHub token via 'gh auth token'", TimeSpan.Zero);
        }

        using var request = new HttpRequestMessage(HttpMethod.Get, eventsUrl);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        request.Headers.Accept.ParseAdd("text/event-stream");
        request.Headers.UserAgent.ParseAdd("PrMonitor");

        using var idle = CancellationTokenSource.CreateLinkedTokenSource(ct);
        idle.CancelAfter(StreamIdleTimeout);
        using var response = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, idle.Token);

        if (!response.IsSuccessStatusCode)
        {
            var body = await response.Content.ReadAsStringAsync(idle.Token);
            var status = (int)response.StatusCode;
            (StreamOutcome, string?) result = response.StatusCode switch
            {
                HttpStatusCode.NotFound or HttpStatusCode.Gone => (StreamOutcome.Gone, null),
                HttpStatusCode.Unauthorized => (StreamOutcome.Unauthorized, "the GitHub token was refused (401)"),
                HttpStatusCode.Forbidden when IsNotEnabled(body) => (StreamOutcome.NotEnabled, null),
                _ => (StreamOutcome.Failed, $"the event stream returned {status}"),
            };
            return (result.Item1, result.Item2, TimeSpan.Zero);
        }

        _logger.Info($"PrEventService: {key}: listening.");
        var connected = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(idle.Token));
            while (await reader.ReadLineAsync(idle.Token) is { } line)
            {
                idle.CancelAfter(StreamIdleTimeout);
                if (IsEventLine(line))
                {
                    _logger.Info($"PrEventService: {key}: event received: {(line.Length > 160 ? line[..160] + "…" : line)}");
                    OnEvent();
                }
            }
            return (StreamOutcome.Ended, null, connected.Elapsed);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            // Silent for StreamIdleTimeout: reconnect, in case the connection died unnoticed.
            return (StreamOutcome.Ended, null, connected.Elapsed);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException)
        {
            // Dropped after connecting, e.g. after sleep or a network change.
            return (StreamOutcome.Failed, $"the event stream dropped: {ex.Message}", connected.Elapsed);
        }
    }

    /// <summary>One shared token lookup, so listeners starting together run one <c>gh auth token</c>.</summary>
    private async Task<string?> FetchTokenAsync()
    {
        // The token itself is never logged.
        await _ghSlots.WaitAsync();
        try
        {
            var (output, _, exitCode) = await GhCli.RunAsync(_logger, "PrEventService", CancellationToken.None, "auth", "token");
            return exitCode == 0 && !string.IsNullOrWhiteSpace(output) ? output.Trim() : null;
        }
        finally
        {
            _ghSlots.Release();
        }
    }

    /// <summary>Schedules one poll for any burst of events, no sooner than the debounce and the minimum gap allow.</summary>
    private void OnEvent()
    {
        TimeSpan wait;
        lock (_gate)
        {
            if (_refreshPending) return;
            _refreshPending = true;
            var earliest = _lastEventRefresh + MinTimeBetweenEventPolls - DateTimeOffset.UtcNow;
            wait = earliest > EventDebounce ? earliest : EventDebounce;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(wait, _disposeCts.Token);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            lock (_gate)
            {
                // Cleared before polling: an event during the poll schedules the next one.
                _refreshPending = false;
                _lastEventRefresh = DateTimeOffset.UtcNow;
            }
            if (!_disposeCts.IsCancellationRequested && _polling is { } polling)
                await polling.RequestRefreshAsync();
        });
    }

    public void Dispose()
    {
        // _disposeCts is cancelled, not disposed: a debounce task may still read its token.
        _disposeCts.Cancel();
        StopAll();
    }
}
