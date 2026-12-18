using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace MyAgents.Core;

/// <summary>
/// Decides how an <see cref="AgentMessage"/> sequence should be trimmed when the
/// message history exceeds the configured window.
/// </summary>
public interface IContextWindowTrimmer
{
    /// <summary>
    /// Returns a reduced sequence of messages that fits within the context window.
    /// </summary>
    /// <param name="messages">The full, ordered input message history.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>
    /// A (possibly identical) list of messages that should be passed to the inner
    /// pipeline. Must preserve order and must not exceed the configured window.
    /// </returns>
    ValueTask<IReadOnlyList<AgentMessage>> TrimAsync(
        IReadOnlyList<AgentMessage> messages,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Trims the message history by removing the oldest <em>non-system</em> messages
/// until the list contains at most <c>maxMessages</c> entries.
/// System messages (role == "system") are always retained at their original position.
/// </summary>
/// <remarks>
/// This is the default trimmer. It is suitable when the agent's context window is
/// expressed as a maximum message count rather than a token budget.
/// For token-budget trimming, implement <see cref="IContextWindowTrimmer"/> with
/// your own token-counting logic.
/// </remarks>
public sealed class SlidingWindowTrimmer : IContextWindowTrimmer
{
    private readonly int _maxMessages;

    /// <param name="maxMessages">
    /// Maximum number of non-system messages to keep. Must be at least 1.
    /// System messages are not counted toward this limit.
    /// </param>
    public SlidingWindowTrimmer(int maxMessages)
    {
        if (maxMessages < 1)
            throw new ArgumentOutOfRangeException(nameof(maxMessages), "Must be at least 1.");
        _maxMessages = maxMessages;
    }

    public ValueTask<IReadOnlyList<AgentMessage>> TrimAsync(
        IReadOnlyList<AgentMessage> messages,
        CancellationToken cancellationToken = default)
    {
        var nonSystemCount = messages.Count(static m => !IsSystem(m));
        if (nonSystemCount <= _maxMessages)
            return ValueTask.FromResult<IReadOnlyList<AgentMessage>>(messages);

        // Keep the most-recent non-system messages by filtering the original sequence, so
        // system messages stay at their original position relative to the turns around them.
        var toDrop = nonSystemCount - _maxMessages;
        var result = new List<AgentMessage>(messages.Count - toDrop);
        var dropped = 0;
        foreach (var m in messages)
        {
            if (!IsSystem(m) && dropped < toDrop)
            {
                dropped++;
                continue;
            }
            result.Add(m);
        }

        return ValueTask.FromResult<IReadOnlyList<AgentMessage>>(result.AsReadOnly());
    }

    private static bool IsSystem(AgentMessage message)
        => string.Equals(message.Role, "system", StringComparison.OrdinalIgnoreCase);
}

/// <summary>
/// Middleware that trims the incoming message history before forwarding the turn to
/// the inner pipeline. This prevents context-window overflow on long-running
/// conversations without modifying call-site code.
/// </summary>
/// <remarks>
/// <para>
/// Compose this middleware early in the pipeline (before telemetry and resilience
/// middleware) so that every downstream layer sees the already-trimmed history.
/// </para>
/// <para>
/// The trimmer is invoked on every turn. For conversations well within the window
/// the trimmer returns immediately with the original list, incurring no allocations.
/// </para>
/// <example>
/// <code>
/// var agent = new AgentDefinition(
///     Name: "MyAgent",
///     Features: new IAgentFeature[]
///     {
///         new ContextWindowFeature(maxMessages: 20),
///         new TelemetryFeature(),
///     });
/// </code>
/// </example>
/// </remarks>
public sealed partial class ContextWindowMiddleware : IAgentMiddleware
{
    private readonly IContextWindowTrimmer _trimmer;
    private readonly ILogger _logger;

    /// <param name="trimmer">
    /// The trimming strategy to apply. Defaults to <see cref="SlidingWindowTrimmer"/>
    /// with a 20-message window.
    /// </param>
    /// <param name="logger">Optional logger. Defaults to <see cref="NullLogger"/>.</param>
    public ContextWindowMiddleware(IContextWindowTrimmer? trimmer = null, ILogger<ContextWindowMiddleware>? logger = null)
    {
        _trimmer = trimmer ?? new SlidingWindowTrimmer(maxMessages: 20);
        _logger = logger ?? NullLogger<ContextWindowMiddleware>.Instance;
    }

    public async ValueTask<AgentTurnResult> InvokeAsync(
        AgentTurnContext context,
        Func<AgentTurnContext, CancellationToken, ValueTask<AgentTurnResult>> next,
        CancellationToken cancellationToken = default)
    {
        var trimmed = await _trimmer.TrimAsync(context.Messages, cancellationToken).ConfigureAwait(false);

        if (!ReferenceEquals(trimmed, context.Messages))
        {
            LogWindowTrimmed(_logger, context.Messages.Count, trimmed.Count, context.SessionId);
        }

        var effectiveContext = ReferenceEquals(trimmed, context.Messages)
            ? context
            : context with { Messages = trimmed };

        return await next(effectiveContext, cancellationToken).ConfigureAwait(false);
    }

    public async IAsyncEnumerable<AgentTurnResult> InvokeStreamingAsync(
        AgentTurnContext context,
        Func<AgentTurnContext, CancellationToken, IAsyncEnumerable<AgentTurnResult>> next,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var trimmed = await _trimmer.TrimAsync(context.Messages, cancellationToken).ConfigureAwait(false);

        if (!ReferenceEquals(trimmed, context.Messages))
        {
            LogWindowTrimmedStreaming(_logger, context.Messages.Count, trimmed.Count, context.SessionId);
        }

        var effectiveContext = ReferenceEquals(trimmed, context.Messages)
            ? context
            : context with { Messages = trimmed };

        await foreach (var chunk in next(effectiveContext, cancellationToken).ConfigureAwait(false))
            yield return chunk;
    }

    [LoggerMessage(
        EventId = 1,
        Level = LogLevel.Debug,
        Message = "Context window trimmed from {Original} to {Trimmed} messages. SessionId={SessionId}")]
    private static partial void LogWindowTrimmed(ILogger logger, int original, int trimmed, string sessionId);

    [LoggerMessage(
        EventId = 2,
        Level = LogLevel.Debug,
        Message = "Context window trimmed from {Original} to {Trimmed} messages (streaming). SessionId={SessionId}")]
    private static partial void LogWindowTrimmedStreaming(ILogger logger, int original, int trimmed, string sessionId);
}
    // ----------------------------------------------------------
    // Token-budget trimmer implementation
    // ----------------------------------------------------------

    /// <summary>
    /// Counts tokens in a text string. Implementations may target a specific
    /// tokenizer or use a heuristic approximation.
    /// </summary>
    public interface ITokenCounter
    {
        /// <summary>
        /// Returns the number of tokens contained in <paramref name="text"/>.
        /// </summary>
        /// <param name="text">The input text to measure; never <c>null</c>.</param>
        int CountTokens(string text);
    }

    /// <summary>
    /// Simple token counter that approximates 1 token per ~4 characters. This is
    /// the well‑known heuristic used by many BPE tokenizers when an exact
    /// tokenizer isn’t available.
    /// </summary>
    public sealed class CharacterTokenCounter : ITokenCounter, IContentTokenCounter
    {
        public int CountTokens(string text)
        {
            ArgumentNullException.ThrowIfNull(text);
            return TokensFor(text.Length);
        }

        /// <summary>
        /// Counts a content part. Text is measured exactly. A binary part is charged by the size of its base64
        /// encoding, which is the form it is sent in: 3 bytes become 4 characters, so a 3 000-byte image costs about
        /// 1 000 tokens under the same four-characters-per-token heuristic.
        /// </summary>
        /// <remarks>
        /// This is a deliberate, documented approximation rather than a free pass. It over-charges small images that a
        /// provider might price per tile and under-charges nothing, so a budget built on it trims early rather than
        /// late. Supply a provider-aware <see cref="IContentTokenCounter"/> for exact figures.
        /// </remarks>
        public int CountContent(AgentContent content)
        {
            ArgumentNullException.ThrowIfNull(content);
            return content switch
            {
                TextAgentContent text => CountTokens(text.Text),
                ImageAgentContent image => TokensFor(Base64Length(image.Data.Length)),
                DataAgentContent data => TokensFor(Base64Length(data.Data.Length)),
                AudioAgentContent audio => TokensFor(Base64Length(audio.Data.Length)),
                VideoAgentContent video => TokensFor(Base64Length(video.Data.Length)),
                DocumentAgentContent document => TokensFor(Base64Length(document.Data.Length)),
                UriImageAgentContent uri => CountTokens(uri.Uri.ToString()),
                _ => CountTokens(content.ToString() ?? string.Empty),
            };
        }

        private static int TokensFor(int characters) => Math.Max(1, (int)Math.Ceiling(characters / 4.0));

        private static int Base64Length(int byteCount) => ((byteCount + 2) / 3) * 4;
    }

    /// <summary>
    /// Trimmer that ensures the total token count for a conversation stays within
    /// a specified budget. System messages are never removed and always count
    /// toward the budget; non‑system messages are dropped oldest‑first until the
    /// remaining history fits. Remaining messages keep their original relative
    /// order, so system messages stay at their original position.
    /// </summary>
    public sealed class TokenBudgetTrimmer : IContextWindowTrimmer
    {
        private readonly int _maxTokens;
        private readonly ITokenCounter _tokenCounter;

        /// <param name="maxTokens">
        /// Maximum allowed token count for the entire message history. Must be at
        /// least 1.
        /// </param>
        /// <param name="tokenCounter">
        /// Optional token counter; if <c>null</c> a <see cref="CharacterTokenCounter"/>
        /// is used.
        /// </param>
        public TokenBudgetTrimmer(int maxTokens, ITokenCounter? tokenCounter = null)
        {
            if (maxTokens < 1)
                throw new ArgumentOutOfRangeException(nameof(maxTokens), "Must be at least 1.");

            _maxTokens = maxTokens;
            _tokenCounter = tokenCounter ?? new CharacterTokenCounter();
        }

        public ValueTask<IReadOnlyList<AgentMessage>> TrimAsync(
            IReadOnlyList<AgentMessage> messages,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(messages);

            // calculate total tokens across all messages (system + non-system)
            int total = 0;
            foreach (var m in messages)
                total += CountMessage(m);

            if (total <= _maxTokens)
                return ValueTask.FromResult(messages);

            var nonSystem = messages
                .Where(static m => !IsSystem(m))
                .ToList();

            // drop oldest non-system messages until we’re within budget or none remain
            int currentTotal = total;
            int dropIndex = 0;
            while (currentTotal > _maxTokens && dropIndex < nonSystem.Count)
            {
                var msg = nonSystem[dropIndex];
                currentTotal -= CountMessage(msg);
                dropIndex++;
            }

            // Rebuild from the original sequence, skipping the dropped non-system messages, so
            // the remaining messages keep their original relative order and system messages stay
            // at their original position. When every non-system message was dropped this leaves
            // only the system messages (even if they still exceed the budget).
            var result = new List<AgentMessage>(messages.Count - dropIndex);
            var droppedNonSystem = 0;
            foreach (var m in messages)
            {
                if (!IsSystem(m) && droppedNonSystem < dropIndex)
                {
                    droppedNonSystem++;
                    continue;
                }
                result.Add(m);
            }

            return ValueTask.FromResult<IReadOnlyList<AgentMessage>>(result.AsReadOnly());
        }

        private static bool IsSystem(AgentMessage message)
            => string.Equals(message.Role, "system", StringComparison.OrdinalIgnoreCase);

        /// <summary>
        /// Counts what a message actually contributes to the prompt. A message carrying
        /// <see cref="AgentMessage.ContentParts"/> is charged for its parts, because <see cref="AgentMessage.Content"/>
        /// is documented as a summary or empty in that case; the summary is added only when no text part already
        /// carries the same text, so a message is never counted twice.
        /// </summary>
        private int CountMessage(AgentMessage message)
        {
            var content = message.Content ?? string.Empty;
            if (message.ContentParts is not { Count: > 0 } parts)
                return _tokenCounter.CountTokens(content);

            var total = 0;
            var hasTextPart = false;
            if (_tokenCounter is IContentTokenCounter partCounter)
            {
                foreach (var part in parts)
                {
                    hasTextPart |= part is TextAgentContent;
                    total += partCounter.CountContent(part);
                }
            }
            else
            {
                // A counter that cannot estimate binary parts still measures the text parts it is given; leaving them
                // uncounted is what made a part-only message free.
                foreach (var part in parts)
                {
                    if (part is not TextAgentContent text)
                        continue;

                    hasTextPart = true;
                    total += _tokenCounter.CountTokens(text.Text);
                }
            }

            return hasTextPart ? total : total + _tokenCounter.CountTokens(content);
        }
    }