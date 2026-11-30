using SkyMate.Application.DTOs.Chatbot;

namespace SkyMate.Application.Interfaces.Chatbot;

/// <summary>Defines conversation operations scoped to the authenticated owner.</summary>
public interface IChatbotConversationService
{
    /// <summary>Lists the owner's conversations, optionally filtered by trip or general type.</summary>
    Task<IReadOnlyList<ConversationSummary>?> ListForUserAsync(
        int userId,
        int? tripId = null,
        bool generalOnly = false,
        CancellationToken cancellationToken = default);

    /// <summary>Creates and persists a conversation for the owner.</summary>
    Task<ConversationSummary?> CreateForUserAsync(
        int userId,
        int? tripId,
        string? title,
        CancellationToken cancellationToken = default);

    /// <summary>Gets a conversation only when it belongs to the owner.</summary>
    Task<ConversationSummary?> GetForUserAsync(
        int conversationId,
        int userId,
        CancellationToken cancellationToken = default);

    /// <summary>Soft-deletes an owned conversation while preserving its messages and trip.</summary>
    Task<bool> DeleteForUserAsync(
        int conversationId,
        int userId,
        CancellationToken cancellationToken = default);

    /// <summary>Lists messages only when the conversation belongs to the owner.</summary>
    Task<IReadOnlyList<ConversationMessageSummary>?> ListMessagesForUserAsync(
        int conversationId,
        int userId,
        CancellationToken cancellationToken = default);

    /// <summary>Generates and atomically persists a user/assistant message pair.</summary>
    Task<ConversationTurnSummary?> SendMessageAsync(
        int conversationId,
        int userId,
        string content,
        CancellationToken cancellationToken = default);

    /// <summary>Sets helpfulness feedback on an assistant message within an owned conversation.</summary>
    Task<bool> SetMessageFeedbackAsync(
        int conversationId,
        int messageId,
        int userId,
        bool isHelpful,
        CancellationToken cancellationToken = default);

    /// <summary>Exports conversation turns as JSONL for model training.</summary>
    Task<string> ExportTrainingDataJsonlAsync(
        bool onlyHelpful = true,
        CancellationToken cancellationToken = default);
}