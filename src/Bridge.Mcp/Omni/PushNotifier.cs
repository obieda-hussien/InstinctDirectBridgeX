using Bridge.Core.Configuration;
using Bridge.Core.Security;
using Bridge.Core.Data;
using Bridge.Core.Domain;
using Bridge.Mcp.Security;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Bridge.Mcp.Omni;

/// <summary>
/// Rings the phone when something starts waiting for the owner.
///
/// It is a poller on purpose: the gate is in memory and the events that matter are rare, so a ten-second
/// sweep of "what is waiting now, compared with last time" needs no plumbing inside the gate and cannot
/// change how the gate behaves. A push that fails is a notification nobody got - it never affects the
/// request it was about.
/// </summary>
public sealed class PushNotifier : BackgroundService
{
    private readonly BridgeOptions _options;
    private readonly ConfirmationGate _confirmations;
    private readonly TaskStore _tasks;
    private readonly ILogger<PushNotifier> _log;
    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(15) };
    private HashSet<string> _seen = new(StringComparer.Ordinal);
    private HashSet<string> _finished = new(StringComparer.Ordinal);

    public PushNotifier(BridgeOptions options, ConfirmationGate confirmations, TaskStore tasks, ILogger<PushNotifier> log)
    {
        _options = options;
        _confirmations = confirmations;
        _tasks = tasks;
        _log = log;
    }

    /// <summary>
    /// The tasks a phone should hear about: top-level ones (a batch's steps are not separate news), in a final
    /// state. Keyed by id and state, so a task that failed and was retried into success is news twice.
    /// </summary>
    public static IReadOnlyList<string> FinishedNow(IEnumerable<TaskRecord> tasks) =>
        tasks.Where(task => task.ParentId is null)
            .Where(task => task.State is TaskState.Completed or TaskState.Failed or TaskState.Canceled)
            .Select(task => task.Id + ":" + task.State)
            .ToList();

    /// <summary>What appeared since the last sweep. Pure, so the rule is testable without a timer.</summary>
    public static IReadOnlyList<string> NewIds(IReadOnlySet<string> seen, IEnumerable<string> current) =>
        current.Where(id => !seen.Contains(id)).ToList();

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(10), stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            try
            {
                if (!_options.Mobile.Enabled) continue;
                var subscriptions = PushSubscriptionStore.ReadAll(_options.DataDirectory);
                if (subscriptions.Count == 0) continue;

                var waiting = _confirmations.Waiting().Select(p => p.Id).ToList();
                var fresh = NewIds(_seen, waiting);
                _seen = new HashSet<string>(waiting, StringComparer.Ordinal);

                // The second reason a phone rings: work finished. A task that reached a final state and was
                // not final last sweep is news; one that was already finished is not, so a restart does not
                // replay yesterday's completions.
                var finishedNow = FinishedNow(_tasks.List(50));
                var finishedFresh = NewIds(_finished, finishedNow);
                _finished = new HashSet<string>(finishedNow, StringComparer.Ordinal);

                if (fresh.Count == 0 && finishedFresh.Count == 0) continue;

                var keys = VapidKeys.LoadOrCreate(_options.DataDirectory);
                var now = DateTimeOffset.UtcNow;
                foreach (var subscription in subscriptions)
                {
                    var outcome = await PushSender.SendAsync(_http, subscription, keys, now, stoppingToken).ConfigureAwait(false);
                    if (outcome == PushOutcome.Gone)
                    {
                        // The phone unsubscribed, or the browser dropped it. Keeping it would mean posting to
                        // a dead endpoint on every event for ever.
                        PushSubscriptionStore.Remove(_options.DataDirectory, subscription.Id);
                        _log.LogInformation("push: dropped a subscription the service no longer knows");
                    }
                }
                _log.LogInformation("push: {Waiting} request(s) waiting, {Finished} task(s) finished, {Devices} device(s) told",
                    fresh.Count, finishedFresh.Count, subscriptions.Count);
            }
            catch (Exception error)
            {
                _log.LogDebug(error, "push: a sweep failed; the next one tries again");
            }
        }
    }

    public override void Dispose()
    {
        _http.Dispose();
        base.Dispose();
    }
}
