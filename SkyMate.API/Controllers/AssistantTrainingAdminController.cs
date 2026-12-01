using System.Text;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using SkyMate.Application.Interfaces.Chatbot;

namespace SkyMate.API.Controllers;

/// <summary>Lets authorized administrators export anonymized conversation turns as JSONL for training.</summary>
[ApiController]
[Authorize(Roles = "Admin")]
[Route("api/v1/admin/assistant/training-data")]
public sealed class AssistantTrainingAdminController(IChatbotConversationService conversationService) : ControllerBase
{
    [HttpGet("export")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    public async Task<IActionResult> Export(
        [FromQuery] bool onlyHelpful = true,
        CancellationToken cancellationToken = default)
    {
        var jsonl = await conversationService.ExportTrainingDataJsonlAsync(onlyHelpful, cancellationToken);
        var bytes = Encoding.UTF8.GetBytes(jsonl);
        return File(bytes, "application/x-ndjson", "skymate-training-data.jsonl");
    }
}