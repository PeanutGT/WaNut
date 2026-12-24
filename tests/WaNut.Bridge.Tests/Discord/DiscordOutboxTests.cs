using WaNut.Bridge.Discord;

namespace WaNut.Bridge.Tests.Discord;

public sealed class DiscordOutboxTests
{
    private readonly List<TimeSpan> _waits = [];
    private readonly VirtualTime _time = new();

    [Fact]
    public async Task RunAsync_BurstOfLinesAfterAQuietTime_IsOnePostAlmostAtOnce()
    {
        var poster = new FakePoster();
        var outbox = NewOutbox(poster);
        outbox.Enqueue(new("Steve joined"));
        outbox.Enqueue(new("Alex joined"));
        outbox.Complete();

        await outbox.RunAsync(CancellationToken.None);

        Assert.Equal("Steve joined\nAlex joined", Assert.Single(poster.Posts).Content);
        Assert.Equal([DiscordOutbox.QuickWindow], _waits);
    }

    [Fact]
    public async Task RunAsync_RateLimited_WaitsRetryAfterAndSendsTheSamePostAgain()
    {
        var poster = new FakePoster(new DiscordPostResult(DiscordPostOutcome.RateLimited, TimeSpan.FromSeconds(3)));
        var outbox = NewOutbox(poster);
        outbox.Enqueue(new("hello"));
        outbox.Complete();

        await outbox.RunAsync(CancellationToken.None);

        Assert.Equal(2, poster.Posts.Count);
        Assert.Same(poster.Posts[0], poster.Posts[1]);
        Assert.Contains(TimeSpan.FromSeconds(3), _waits);
    }

    [Fact]
    public async Task RunAsync_BucketEmptyAfterASend_WaitsBeforeTheNextPost()
    {
        var poster = new FakePoster(new DiscordPostResult(DiscordPostOutcome.Sent, TimeSpan.FromSeconds(2)));
        var outbox = NewOutbox(poster);
        outbox.Enqueue(new("one", "Steve"));
        outbox.Enqueue(new("two", "Alex"));
        outbox.Complete();

        await outbox.RunAsync(CancellationToken.None);

        Assert.Equal(2, poster.Posts.Count);
        Assert.Equal([DiscordOutbox.QuickWindow, TimeSpan.FromSeconds(2)], _waits);
    }

    [Fact]
    public async Task RunAsync_LinesKeepComing_CollectsThemForTheFullWindow()
    {
        var poster = new FakePoster();
        var outbox = NewOutbox(poster);
        outbox.Enqueue(new("one"));
        var run = outbox.RunAsync(CancellationToken.None);
        outbox.Enqueue(new("two"));
        outbox.Complete();

        await run;

        Assert.Equal([DiscordOutbox.QuickWindow, DiscordOutbox.BatchWindow], _waits);
    }

    [Fact]
    public async Task RunAsync_BucketRefilledDuringAQuietTime_DoesNotWaitForItAgain()
    {
        var poster = new FakePoster(new DiscordPostResult(DiscordPostOutcome.Sent, TimeSpan.FromSeconds(2)));
        var outbox = NewOutbox(poster);
        outbox.Enqueue(new("one"));
        var run = outbox.RunAsync(CancellationToken.None);
        _time.Now += TimeSpan.FromMinutes(1);
        outbox.Enqueue(new("two"));
        outbox.Complete();

        await run;

        Assert.Equal([DiscordOutbox.QuickWindow, DiscordOutbox.QuickWindow], _waits);
    }

    [Fact]
    public async Task RunAsync_Rejected_DropsThePostWithoutRetrying()
    {
        var poster = new FakePoster(new DiscordPostResult(DiscordPostOutcome.Rejected, StatusCode: 404));
        var log = new StringWriter();
        var outbox = new DiscordOutbox(poster, new BridgeLog(log), RecordWait);
        outbox.Enqueue(new("hello"));
        outbox.Complete();

        await outbox.RunAsync(CancellationToken.None);

        Assert.Single(poster.Posts);
        Assert.Contains("HTTP 404", log.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task RunAsync_DiscordCannotBeReached_KeepsThePostUntilItCan()
    {
        var unreachable = new DiscordPostResult(DiscordPostOutcome.Failed);
        var poster = new FakePoster(Enumerable.Repeat(unreachable, 100).ToArray());
        var log = new StringWriter();
        var outbox = new DiscordOutbox(poster, new BridgeLog(log), RecordWait);
        outbox.Enqueue(new("hello"));
        outbox.Complete();

        await outbox.RunAsync(CancellationToken.None);

        Assert.Equal(101, poster.Posts.Count);
        Assert.Equal(TimeSpan.FromSeconds(30), _waits.Max());
        Assert.Single(log.ToString().Split('\n'), line => line.Contains("Cannot reach Discord", StringComparison.Ordinal));
        Assert.Contains("Discord can be reached again", log.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task RunAsync_DiscordKeepsAnsweringWithServerErrors_GivesUpSoLaterPostsGetThrough()
    {
        var error = new DiscordPostResult(DiscordPostOutcome.Failed, StatusCode: 500);
        var poster = new FakePoster(Enumerable.Repeat(error, DiscordOutbox.MaxServerErrors).ToArray());
        var outbox = NewOutbox(poster);
        outbox.Enqueue(new("poison", "Steve"));
        outbox.Enqueue(new("fine", "Alex"));
        outbox.Complete();

        await outbox.RunAsync(CancellationToken.None);

        Assert.Equal(DiscordOutbox.MaxServerErrors + 1, poster.Posts.Count);
        Assert.Equal("fine", poster.Posts[^1].Content);
    }

    [Fact]
    public async Task Enqueue_QueueFull_DropsTheOldestLines()
    {
        var poster = new FakePoster();
        var outbox = NewOutbox(poster);
        for (var i = 0; i < DiscordOutbox.Capacity + 5; i++)
        {
            outbox.Enqueue(new($"line {i}", $"p{i}"));
        }

        outbox.Complete();

        await outbox.RunAsync(CancellationToken.None);

        // Every round is a flood of different players, so the lines are merged across them: nothing is sent per line.
        var lines = poster.Posts.SelectMany(post => post.Content!.Split('\n')).ToList();
        Assert.Equal(DiscordOutbox.Capacity, lines.Count);
        Assert.Equal("**p5**: line 5", lines[0]);
        Assert.True(poster.Posts.Count <= DiscordOutbox.Capacity / DiscordOutbox.MaxMessagesPerRound * DiscordOutbox.MaxPostsPerRound);
    }

    [Fact]
    public async Task RunAsync_FewPlayersTalking_KeepsEachUnderTheirOwnNameAndPicture()
    {
        var poster = new FakePoster();
        var outbox = NewOutbox(poster);
        outbox.Enqueue(new("hi", "Steve", "https://mc-heads.net/avatar/Steve/64"));
        outbox.Enqueue(new("hello", "Alex", "https://mc-heads.net/avatar/Alex/64"));
        outbox.Complete();

        await outbox.RunAsync(CancellationToken.None);

        Assert.Equal(["Steve", "Alex"], poster.Posts.Select(p => p.Username));
    }

    private DiscordOutbox NewOutbox(IDiscordPoster poster) => new(poster, new BridgeLog(TextWriter.Null), RecordWait, _time);

    private Task RecordWait(TimeSpan wait, CancellationToken cancellationToken)
    {
        _waits.Add(wait);
        _time.Now += wait;
        return Task.CompletedTask;
    }
}
