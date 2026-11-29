namespace SkyMate.API.DTOs.Chatbot;

/// <summary>Request payload for rating an assistant message.</summary>
public sealed record MessageFeedbackRequest(bool IsHelpful);