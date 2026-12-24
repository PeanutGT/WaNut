namespace WaNut.Bridge.Discord;

/// <summary>A Discord message as the bridge needs it, away from the Discord library's types.</summary>
/// <param name="AuthorName">The server nickname, else the display name, else the username.</param>
/// <param name="IsWebhook">Posted by a webhook, which includes the bridge's own posts.</param>
/// <param name="Content">Mentions already turned into readable "@name" text.</param>
/// <param name="Reply">The message this one answers, when Discord still has it.</param>
public sealed record InboundMessage(
    ulong ChannelId,
    ulong AuthorId,
    string AuthorName,
    bool IsBot,
    bool IsWebhook,
    IReadOnlyList<ulong> RoleIds,
    string Content,
    IReadOnlyList<InboundAttachment>? Attachments = null,
    InboundReply? Reply = null)
{
    public IReadOnlyList<InboundAttachment> Files => Attachments ?? [];

    /// <summary>The names of the stickers in the message.</summary>
    public IReadOnlyList<string> Stickers { get; init; } = [];

    /// <summary>The content comes from a message someone forwarded; Discord does not say who wrote it.</summary>
    public bool IsForwarded { get; init; }
}
