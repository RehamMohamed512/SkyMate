using SkyMate.Application.DTOs.Chatbot;

namespace SkyMate.Application.Interfaces.Chatbot;

/// <summary>Defines conversation operations scoped to the authenticated owner.</summary>
public interface IChatbotConversationService
{
    /// <summary>Lists the owner's active conversations without loading their messages.</summary>
    Task<IReadOnlyList<ConversationSummary>> ListForUserAsync(
        int userId,
        CancellationToken cancellationToken = default);

    /// <summary>Creates and persists a conversation for the owner.</summary>
    Task<ConversationSummary?> CreateForUserAsync(
        int userId,
        int tripId,
        string? title,
        CancellationToken cancellationToken = default);

    /// <summary>Gets an active conversation only when it belongs to the owner.</summary>
    Task<ConversationSummary?> GetForUserAsync(
        int conversationId,
        int userId,
        CancellationToken cancellationToken = default);

    /// <summary>Soft-deletes an owned conversation so it is hidden from the user while retained for analysis.</summary>
    Task<bool> DeleteForUserAsync(
        int conversationId,
        int userId,
        CancellationToken cancellationToken = default);

    /// <summary>Lists messages only when the active conversation belongs to the owner.</summary>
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

    /// <summary>Records helpfulness feedback on an assistant message owned by the user.</summary>
    Task<bool> SetMessageFeedbackAsync(
        int conversationId,
        int messageId,
        int userId,
        bool isHelpful,
        CancellationToken cancellationToken = default);

    /// <summary>Exports user/assistant turn pairs as JSONL for model fine-tuning and evaluation.</summary>
    Task<string> ExportTrainingDataJsonlAsync(
        bool onlyHelpful = true,
        CancellationToken cancellationToken = default);
}