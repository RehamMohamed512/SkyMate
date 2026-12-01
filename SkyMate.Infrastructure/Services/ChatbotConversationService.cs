using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using SkyMate.Application.AI;
using SkyMate.Application.DTOs.Chatbot;
using SkyMate.Application.Interfaces.Chatbot;
using SkyMate.Domain.Entities;
using SkyMate.Domain.Enums;
using SkyMate.Infrastructure.AI;
using SkyMate.Infrastructure.Persistence;

namespace SkyMate.Infrastructure.Services;

/// <summary>Persists conversations owned by users and delegates text generation to the assistant service.</summary>
public sealed class ChatbotConversationService(
    AppDbContext dbContext,
    IAssistantService assistantService,
    IOptions<AssistantAiOptions> options,
    TimeProvider timeProvider) : IChatbotConversationService
{
    private static readonly JsonSerializerOptions JsonlOptions = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private readonly int _maxHistoryMessages = options.Value.MaxHistoryMessages;

    /// <inheritdoc />
    public async Task<IReadOnlyList<ConversationSummary>?> ListForUserAsync(
        int userId,
        int? tripId = null,
        bool generalOnly = false,
        CancellationToken cancellationToken = default)
    {
        if (tripId.HasValue)
        {
            var ownsTrip = await dbContext.Trips
                .AsNoTracking()
                .AnyAsync(trip => trip.Id == tripId.Value && trip.UserId == userId, cancellationToken);
            if (!ownsTrip)
            {
                return null;
            }
        }

        var query = dbContext.AiConversations
            .AsNoTracking()
            .Where(conversation => conversation.UserId == userId && !conversation.IsDeleted);

        if (tripId.HasValue)
        {
            query = query.Where(conversation => conversation.TripId == tripId.Value);
        }
        else if (generalOnly)
        {
            query = query.Where(conversation => conversation.TripId == null);
        }

        return await query
            .OrderByDescending(conversation => conversation.UpdatedAt)
            .ThenByDescending(conversation => conversation.Id)
            .Select(conversation => new ConversationSummary(
                conversation.Id,
                conversation.TripId,
                conversation.Title,
                conversation.CreatedAt,
                conversation.UpdatedAt))
            .ToListAsync(cancellationToken);
    }

    /// <inheritdoc />
    public async Task<ConversationSummary?> CreateForUserAsync(
        int userId,
        int? tripId,
        string? title,
        CancellationToken cancellationToken = default)
    {
        if (tripId.HasValue)
        {
            var ownsTrip = await dbContext.Trips
                .AsNoTracking()
                .AnyAsync(trip => trip.Id == tripId.Value && trip.UserId == userId, cancellationToken);
            if (!ownsTrip)
            {
                return null;
            }
        }

        var now = UtcNow();
        var conversation = new AiConversation
        {
            UserId = userId,
            TripId = tripId,
            Title = string.IsNullOrWhiteSpace(title) ? null : title.Trim(),
            CreatedAt = now,
            UpdatedAt = now
        };

        dbContext.AiConversations.Add(conversation);
        await dbContext.SaveChangesAsync(cancellationToken);
        return ToSummary(conversation);
    }

    /// <inheritdoc />
    public async Task<ConversationSummary?> GetForUserAsync(
        int conversationId,
        int userId,
        CancellationToken cancellationToken = default) => await dbContext.AiConversations
        .AsNoTracking()
        .Where(conversation => conversation.Id == conversationId && conversation.UserId == userId && !conversation.IsDeleted)
        .Select(conversation => new ConversationSummary(
            conversation.Id,
            conversation.TripId,
            conversation.Title,
            conversation.CreatedAt,
            conversation.UpdatedAt))
        .SingleOrDefaultAsync(cancellationToken);

    /// <inheritdoc />
    public async Task<bool> DeleteForUserAsync(
        int conversationId,
        int userId,
        CancellationToken cancellationToken = default)
    {
        var deletedAt = UtcNow();
        return await dbContext.AiConversations
            .Where(conversation => conversation.Id == conversationId && conversation.UserId == userId && !conversation.IsDeleted)
            .ExecuteUpdateAsync(
                setters => setters
                    .SetProperty(conversation => conversation.IsDeleted, true)
                    .SetProperty(conversation => conversation.DeletedAt, deletedAt),
                cancellationToken) > 0;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<ConversationMessageSummary>?> ListMessagesForUserAsync(
        int conversationId,
        int userId,
        CancellationToken cancellationToken = default)
    {
        var ownsConversation = await dbContext.AiConversations
            .AsNoTracking()
            .AnyAsync(conversation => conversation.Id == conversationId && conversation.UserId == userId && !conversation.IsDeleted,
                cancellationToken);
        if (!ownsConversation)
        {
            return null;
        }

        return await dbContext.AiConversationMessages
            .AsNoTracking()
            .Where(message => message.ConversationId == conversationId)
            .OrderBy(message => message.CreatedAt)
            .ThenBy(message => message.Id)
            .Select(message => new ConversationMessageSummary(
                message.Id,
                message.Role,
                message.Content,
                message.CreatedAt,
                message.IsHelpful))
            .ToListAsync(cancellationToken);
    }

    /// <inheritdoc />
    public async Task<ConversationTurnSummary?> SendMessageAsync(
        int conversationId,
        int userId,
        string content,
        CancellationToken cancellationToken = default)
    {
        var conversation = await dbContext.AiConversations
            .SingleOrDefaultAsync(item => item.Id == conversationId && item.UserId == userId && !item.IsDeleted,
                cancellationToken);
        if (conversation is null)
        {
            return null;
        }

        AssistantTripContext? tripContext = null;
        if (conversation.TripId.HasValue)
        {
            var trip = await dbContext.Trips
                .AsNoTracking()
                .Where(item => item.Id == conversation.TripId.Value && item.UserId == userId)
                .AsSplitQuery()
                .Include(item => item.TripInterests)
                    .ThenInclude(link => link.Interest)
                .Include(item => item.Days.OrderBy(day => day.DayNumber))
                    .ThenInclude(day => day.Activities.OrderBy(activity => activity.ActivityOrder))
                .SingleOrDefaultAsync(cancellationToken);
            if (trip is null)
            {
                return null;
            }

            // The conversation's saved trip is the context for each turn; callers cannot swap trips.
            tripContext = AssistantTripContextMapper.Map(trip);
        }

        var storedHistory = await dbContext.AiConversationMessages
            .AsNoTracking()
            .Where(message => message.ConversationId == conversationId)
            .OrderByDescending(message => message.CreatedAt)
            .ThenByDescending(message => message.Id)
            .Take(_maxHistoryMessages)
            .ToListAsync(cancellationToken);
        storedHistory.Reverse();

        // Generate before changing tracked state so provider failures do not leave a user-only turn.
        var history = storedHistory
            .Select(message => new AssistantLlmTurn(message.Role, message.Content, message.ProviderContextJson))
            .ToArray();
        var assistantResponse = await assistantService.GenerateReplyAsync(
            content,
            history,
            tripContext,
            cancellationToken);

        // The conversation may have been removed while the provider request was in flight.
        var stillOwned = await dbContext.AiConversations
            .AsNoTracking()
            .AnyAsync(item => item.Id == conversationId && item.UserId == userId && !item.IsDeleted, cancellationToken);
        if (!stillOwned)
        {
            return null;
        }

        var createdAt = UtcNow();
        conversation.UpdatedAt = createdAt;
        var userMessage = new AiConversationMessage
        {
            ConversationId = conversationId,
            Role = ConversationRole.User,
            Content = content,
            CreatedAt = createdAt
        };
        var assistantMessage = new AiConversationMessage
        {
            ConversationId = conversationId,
            Role = ConversationRole.Assistant,
            Content = assistantResponse.Text,
            ProviderContextJson = assistantResponse.ProviderContextJson,
            CreatedAt = createdAt
        };

        dbContext.AiConversationMessages.AddRange(userMessage, assistantMessage);
        // One SaveChanges call keeps the message pair and updated timestamp in one transaction.
        await dbContext.SaveChangesAsync(cancellationToken);

        return new ConversationTurnSummary(
            ToSummary(userMessage),
            ToSummary(assistantMessage));
    }

    /// <inheritdoc />
    public async Task<bool> SetMessageFeedbackAsync(
        int conversationId,
        int messageId,
        int userId,
        bool isHelpful,
        CancellationToken cancellationToken = default)
    {
        var message = await dbContext.AiConversationMessages
            .SingleOrDefaultAsync(
                item => item.Id == messageId
                    && item.ConversationId == conversationId
                    && item.Role == ConversationRole.Assistant
                    && item.Conversation.UserId == userId
                    && !item.Conversation.IsDeleted,
                cancellationToken);
        if (message is null)
        {
            return false;
        }

        message.IsHelpful = isHelpful;
        await dbContext.SaveChangesAsync(cancellationToken);
        return true;
    }

    /// <inheritdoc />
    public async Task<string> ExportTrainingDataJsonlAsync(
        bool onlyHelpful = true,
        CancellationToken cancellationToken = default)
    {
        // Includes soft-deleted conversations so retained data remains available for training.
        var messages = await dbContext.AiConversationMessages
            .AsNoTracking()
            .OrderBy(message => message.ConversationId)
            .ThenBy(message => message.CreatedAt)
            .ThenBy(message => message.Id)
            .Select(message => new
            {
                message.ConversationId,
                message.Role,
                message.Content,
                message.IsHelpful
            })
            .ToListAsync(cancellationToken);

        var sb = new StringBuilder();
        foreach (var group in messages.GroupBy(message => message.ConversationId))
        {
            var ordered = group.ToList();
            for (var i = 0; i < ordered.Count - 1; i++)
            {
                if (ordered[i].Role != ConversationRole.User || ordered[i + 1].Role != ConversationRole.Assistant)
                {
                    continue;
                }

                if (onlyHelpful && ordered[i + 1].IsHelpful != true)
                {
                    continue;
                }

                var record = new
                {
                    messages = new[]
                    {
                        new { role = "user", content = ordered[i].Content },
                        new { role = "assistant", content = ordered[i + 1].Content }
                    }
                };
                sb.AppendLine(JsonSerializer.Serialize(record, JsonlOptions));
            }
        }

        return sb.ToString();
    }

    private DateTime UtcNow() => timeProvider.GetUtcNow().UtcDateTime;

    private static ConversationSummary ToSummary(AiConversation conversation) => new(
        conversation.Id,
        conversation.TripId,
        conversation.Title,
        conversation.CreatedAt,
        conversation.UpdatedAt);

    private static ConversationMessageSummary ToSummary(AiConversationMessage message) => new(
        message.Id,
        message.Role,
        message.Content,
        message.CreatedAt,
        message.IsHelpful);
}