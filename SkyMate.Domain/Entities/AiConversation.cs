namespace SkyMate.Domain.Entities;

/// <summary>Represents a user-owned chatbot conversation, optionally associated with a trip.</summary>
public sealed class AiConversation
{
    public int Id { get; set; }
    /// <summary>The conversation owner. The API takes this value from the authenticated JWT.</summary>
    public int UserId { get; set; }
    /// <summary>The associated trip, or null for a general conversation.</summary>
    public int? TripId { get; set; }
    public string? Title { get; set; }
    public bool IsDeleted { get; set; }
    public DateTime? DeletedAt { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime? UpdatedAt { get; set; }

    /// <summary>Messages in this conversation. Deleting the conversation also deletes them.</summary>
    public ICollection<AiConversationMessage> Messages { get; set; } = new List<AiConversationMessage>();

    /// <summary>The associated trip, when this is a trip-linked conversation.</summary>
    public Trip? Trip { get; set; }
}
