using System.Threading.Channels;
using WaNut.Bridge.Rcon;

namespace WaNut.Bridge.Discord;

/// <summary>
/// The queue between the game and Discord. After a quiet time a line goes out almost at once; when lines keep coming,
/// those within <see cref="BatchWindow"/> of each other go out as one post, and while Discord asks the bridge to wait, new lines pile up and are merged into the next post instead
/// of being sent one by one. While Discord cannot be reached at all, the post being sent and the queue behind it wait
/// for the network to come back. When the queue is full (Discord down for a long time) the oldest lines are dropped.
/// </summary>
public sealed class DiscordOutbox
{
    public const int Capacity = 500;

    /// <summary>Rate-limit answers in a row before a post is given up.</summary>
    public const int MaxAttempts = 5;

    /// <summary>
    /// HTTP 5xx answers before a post is given up, about eight minutes: long enough for a short Discord outage, but one
    /// post that Discord can never handle does not block the rest for good.
    /// </summary>
    public const int MaxServerErrors = 20;

    public const int MaxMessagesPerRound = 100;

    /// <summary>
    /// More posts than this in one round is a flood (about what a rate-limit window allows, 5 per 2 seconds, over
    /// the 300 ms batch window); the round is then merged across players so no line has to wait for its own request.
    /// </summary>
    public const int MaxPostsPerRound = 5;

    /// <summary>The wait for the first line after a quiet time: just enough to take along the lines read from the log with it.</summary>
    public static readonly TimeSpan QuickWindow = TimeSpan.FromMilliseconds(25);

    public static readonly TimeSpan BatchWindow = TimeSpan.FromMilliseconds(300);

    private static readonly TimeSpan QuietTime = TimeSpan.FromSeconds(1);

    private static readonly TimeSpan FirstRetry = TimeSpan.FromSeconds(2);

    private static readonly TimeSpan MaxRetry = TimeSpan.FromSeconds(30);

    private readonly IDiscordPoster _poster;
    private readonly BridgeLog _log;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;
    private readonly Channel<OutgoingMessage> _queue;
    private readonly TimeProvider _time;
    private TimeSpan? _lastSent;
    private TimeSpan _bucketRefill;
    private bool _reachable = true;
    private int _dropped;

    public DiscordOutbox(IDiscordPoster poster, BridgeLog log, Func<TimeSpan, CancellationToken, Task>? delay = null, TimeProvider? time = null)
    {
        _poster = poster;
        _log = log;
        _delay = delay ?? Task.Delay;
        _time = time ?? TimeProvider.System;
        _queue = Channel.CreateBounded<OutgoingMessage>(
            new BoundedChannelOptions(Capacity) { FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true },
            _ => OnDropped());
    }

    public void Enqueue(OutgoingMessage message) => _queue.Writer.TryWrite(message);

    /// <summary>No more lines will come; <see cref="RunAsync"/> ends once the queue is empty.</summary>
    public void Complete() => _queue.Writer.TryComplete();

    public async Task RunAsync(CancellationToken cancellationToken)
    {
        var reader = _queue.Reader;
        while (await reader.WaitToReadAsync(cancellationToken).ConfigureAwait(false))
        {
            // An empty rate-limit bucket is waited out here, so that lines arriving meanwhile join the same post.
            var window = _lastSent is { } last && Now - last < QuietTime ? BatchWindow : QuickWindow;
            var bucket = BucketWait();
            await _delay(bucket > window ? bucket : window, cancellationToken).ConfigureAwait(false);
            var batch = new List<OutgoingMessage>();
            while (batch.Count < MaxMessagesPerRound && reader.TryRead(out var message))
            {
                batch.Add(message);
            }

            var posts = DiscordBatcher.Merge(batch);
            if (posts.Count > MaxPostsPerRound)
            {
                posts = DiscordBatcher.Merge(batch, collapseSenders: true);
            }

            foreach (var post in posts)
            {
                await SendAsync(post, cancellationToken).ConfigureAwait(false);
            }

            _lastSent = Now;
        }
    }

    private async Task SendAsync(DiscordPost post, CancellationToken cancellationToken)
    {
        var retry = new Backoff(FirstRetry, MaxRetry);
        var rateLimits = 0;
        var serverErrors = 0;
        while (true)
        {
            if (BucketWait() is var bucket && bucket > TimeSpan.Zero)
            {
                await _delay(bucket, cancellationToken).ConfigureAwait(false);
            }

            var result = await _poster.PostAsync(post, cancellationToken).ConfigureAwait(false);
            NoteReachable(result.Outcome != DiscordPostOutcome.Failed || result.StatusCode is not null);
            switch (result.Outcome)
            {
                case DiscordPostOutcome.Sent:
                    _bucketRefill = Now + result.Wait;
                    return;
                case DiscordPostOutcome.Rejected:
                    _log.Error($"Discord refused a message (HTTP {result.StatusCode}). Check the webhook URL, bot token and channel permissions.");
                    return;
                case DiscordPostOutcome.RateLimited when ++rateLimits < MaxAttempts:
                    await _delay(result.Wait, cancellationToken).ConfigureAwait(false);
                    break;
                // Without an answer it is the network, not this post: it waits, and the queue holds what comes after it.
                case DiscordPostOutcome.Failed when result.StatusCode is null || ++serverErrors < MaxServerErrors:
                    await _delay(retry.Next(), cancellationToken).ConfigureAwait(false);
                    break;
                default:
                    _log.Warn($"Gave up on a Discord message after repeated HTTP {result.StatusCode} answers.");
                    return;
            }
        }
    }

    private TimeSpan Now => _time.GetElapsedTime(0);

    private TimeSpan BucketWait() => _bucketRefill > Now ? _bucketRefill - Now : TimeSpan.Zero;

    private void NoteReachable(bool reachable)
    {
        if (reachable == _reachable)
        {
            return;
        }

        _reachable = reachable;
        if (reachable)
        {
            _log.Info("Discord can be reached again; sending what waited.");
        }
        else
        {
            _log.Warn("Cannot reach Discord; messages wait until it is back.");
        }
    }

    private void OnDropped()
    {
        var dropped = Interlocked.Increment(ref _dropped);
        if (dropped == 1 || dropped % 100 == 0)
        {
            _log.Warn($"Discord is not keeping up; {dropped} old messages were dropped so far.");
        }
    }
}
