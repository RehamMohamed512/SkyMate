using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
using SkyMate.API.DTOs.Chatbot;
using SkyMate.API.DTOs.Auth;
using SkyMate.Application.DTOs.Chatbot;
using SkyMate.Domain.Entities;
using SkyMate.Domain.Enums;
using SkyMate.Infrastructure.Persistence;
using SkyMate.Infrastructure.Identity;
using SkyMate.UnitTests.Authentication;

namespace SkyMate.UnitTests.Chatbot;

/// <summary>HTTP and persistence tests for user-owned, trip-associated conversations.</summary>
public sealed class ChatbotLifecycleAndAuthorizationTests : IDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() }
    };
    private readonly AuthApiFactory _factory = new();
    private readonly HttpClient _client;
    private readonly Dictionary<string, int> _registeredUserIds = new(StringComparer.OrdinalIgnoreCase);
    private int? _currentUserId;

    public ChatbotLifecycleAndAuthorizationTests() => _client = _factory.CreateClient();

    [Fact]
    public async Task UserCanCreateTripConversationsAndListThemByUpdatedAt()
    {
        await RegisterAsync("trip-list@example.com");
        await LoginAsync("trip-list@example.com");

        var first = await CreateConversationAsync("First conversation");
        var second = await CreateConversationAsync("Second conversation");
        Assert.NotEqual(first.Id, second.Id);

        using (var scope = _factory.Services.CreateScope())
        {
            var context = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var firstEntity = await context.AiConversations.SingleAsync(item => item.Id == first.Id);
            firstEntity.UpdatedAt = DateTime.UtcNow.AddMinutes(5);
            await context.SaveChangesAsync();
        }

        var listResponse = await _client.GetAsync("/api/v1/conversations");
        Assert.Equal(HttpStatusCode.OK, listResponse.StatusCode);
        var conversations = await listResponse.Content.ReadFromJsonAsync<ConversationResponse[]>(JsonOptions);
        Assert.NotNull(conversations);
        Assert.Equal(first.Id, conversations[0].Id);
        Assert.Equal(second.Id, conversations[1].Id);
        Assert.Equal(first.TripId, conversations[0].TripId);
        Assert.Equal(second.TripId, conversations[1].TripId);

        using var readScope = _factory.Services.CreateScope();
        var readContext = readScope.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.Equal(2, await readContext.AiConversations.CountAsync());
        Assert.Empty(await readContext.AiConversationMessages.ToListAsync());
    }

    [Fact]
    public async Task UsersCanCreateAndRetrieveGeneralAndTripConversationsThroughTheCollectionEndpoint()
    {
        var userId = await RegisterAsync("conversation-types@example.com");
        await LoginAsync("conversation-types@example.com");

        var generalOneResponse = await _client.PostAsJsonAsync(
            "/api/v1/conversations", new { title = "General one" });
        var generalTwoResponse = await _client.PostAsJsonAsync(
            "/api/v1/conversations", new { title = "General two" });
        Assert.Equal(HttpStatusCode.Created, generalOneResponse.StatusCode);
        Assert.Equal(HttpStatusCode.Created, generalTwoResponse.StatusCode);
        var generalOne = (await generalOneResponse.Content.ReadFromJsonAsync<ConversationResponse>(JsonOptions))!;
        var generalTwo = (await generalTwoResponse.Content.ReadFromJsonAsync<ConversationResponse>(JsonOptions))!;
        Assert.Null(generalOne.TripId);
        Assert.Null(generalTwo.TripId);
        Assert.NotEqual(generalOne.Id, generalTwo.Id);

        int tripId;
        using (var scope = _factory.Services.CreateScope())
        {
            var context = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var trip = AddTrip(userId, DateOnly.FromDateTime(DateTime.UtcNow).AddDays(3));
            context.Trips.Add(trip);
            await context.SaveChangesAsync();
            tripId = trip.Id;
        }

        var tripOneResponse = await _client.PostAsJsonAsync(
            "/api/v1/conversations", new { title = "Trip one", tripId });
        var tripTwoResponse = await _client.PostAsJsonAsync(
            "/api/v1/conversations", new { title = "Trip two", tripId });
        Assert.Equal(HttpStatusCode.Created, tripOneResponse.StatusCode);
        Assert.Equal(HttpStatusCode.Created, tripTwoResponse.StatusCode);
        var tripOne = (await tripOneResponse.Content.ReadFromJsonAsync<ConversationResponse>(JsonOptions))!;
        var tripTwo = (await tripTwoResponse.Content.ReadFromJsonAsync<ConversationResponse>(JsonOptions))!;
        Assert.Equal(tripId, tripOne.TripId);
        Assert.Equal(tripId, tripTwo.TripId);
        Assert.NotEqual(tripOne.Id, tripTwo.Id);

        var generalListResponse = await _client.GetAsync("/api/v1/conversations?generalOnly=true");
        Assert.Equal(HttpStatusCode.OK, generalListResponse.StatusCode);
        var generalList = (await generalListResponse.Content.ReadFromJsonAsync<ConversationResponse[]>(JsonOptions))!;
        Assert.Equal(2, generalList.Length);
        Assert.All(generalList, conversation => Assert.Null(conversation.TripId));

        var tripListResponse = await _client.GetAsync($"/api/v1/conversations?tripId={tripId}");
        Assert.Equal(HttpStatusCode.OK, tripListResponse.StatusCode);
        var tripList = (await tripListResponse.Content.ReadFromJsonAsync<ConversationResponse[]>(JsonOptions))!;
        Assert.Equal(2, tripList.Length);
        Assert.All(tripList, conversation => Assert.Equal(tripId, conversation.TripId));

        Assert.Equal(HttpStatusCode.BadRequest,
            (await _client.GetAsync($"/api/v1/conversations?tripId={tripId}&generalOnly=true")).StatusCode);

        var allListResponse = await _client.GetAsync("/api/v1/conversations");
        Assert.Equal(HttpStatusCode.OK, allListResponse.StatusCode);
        Assert.Equal(4, (await allListResponse.Content.ReadFromJsonAsync<ConversationResponse[]>(JsonOptions))!.Length);

        using var swagger = JsonDocument.Parse(await _client.GetStringAsync("/swagger/v1/swagger.json"));
        var paths = swagger.RootElement.GetProperty("paths");
        Assert.False(paths.TryGetProperty("/api/v1/conversations/general", out _));
        Assert.False(paths.TryGetProperty("/api/v1/conversations/trips/{tripId}", out _));
        var collectionOperations = paths.GetProperty("/api/v1/conversations");
        Assert.True(collectionOperations.TryGetProperty("get", out var getOperation));
        Assert.True(collectionOperations.TryGetProperty("post", out _));
        Assert.Equal(2, collectionOperations.EnumerateObject().Count());

        var listParameters = getOperation.GetProperty("parameters").EnumerateArray().ToArray();
        foreach (var parameterName in new[] { "tripId", "generalOnly" })
        {
            var parameter = Assert.Single(listParameters,
                item => item.GetProperty("name").GetString() == parameterName);
            Assert.False(parameter.TryGetProperty("required", out var isRequired) && isRequired.GetBoolean());
        }

        var requestSchema = swagger.RootElement
            .GetProperty("components")
            .GetProperty("schemas")
            .GetProperty(nameof(CreateConversationRequest));
        Assert.False(requestSchema.TryGetProperty("required", out var requiredProperties) &&
                     requiredProperties.EnumerateArray().Any(property => property.GetString() == "tripId"));
    }

    [Fact]
    public async Task GeneralConversationCanExchangeMessagesWithoutTripContext()
    {
        await RegisterAsync("general-chat@example.com");
        await LoginAsync("general-chat@example.com");

        var createResponse = await _client.PostAsJsonAsync(
            "/api/v1/conversations", new { title = "A general chat" });
        Assert.Equal(HttpStatusCode.Created, createResponse.StatusCode);
        var conversation = (await createResponse.Content.ReadFromJsonAsync<ConversationResponse>(JsonOptions))!;
        Assert.Null(conversation.TripId);

        foreach (var content in new[] { "Suggest a quiet city break.", "Keep it under two hours by train." })
        {
            var messageResponse = await _client.PostAsJsonAsync(
                $"/api/v1/conversations/{conversation.Id}/messages", new { content });
            Assert.Equal(HttpStatusCode.Created, messageResponse.StatusCode);
        }

        using var providerScope = _factory.Services.CreateScope();
        var provider = providerScope.ServiceProvider.GetRequiredService<TestAssistantLlmClient>();
        var request = provider.Requests.Last();
        Assert.Equal(3, request.Messages.Count);
        Assert.Equal("Suggest a quiet city break.", request.Messages[0].Content);
        Assert.Equal("Keep it under two hours by train.", request.Messages[2].Content);
        Assert.Contains("CURRENT TRIP CONTEXT JSON FOR THIS MESSAGE", request.SystemInstruction, StringComparison.Ordinal);
        Assert.Contains($"{Environment.NewLine}null{Environment.NewLine}", request.SystemInstruction, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SendingMessagePersistsBothRolesAndUsesSavedHistory()
    {
        await RegisterAsync("history@example.com");
        await LoginAsync("history@example.com");
        var conversation = await CreateConversationAsync("History");

        var firstResponse = await _client.PostAsJsonAsync(
            $"/api/v1/conversations/{conversation.Id}/messages",
            new { content = "Suggest a quiet city break." });
        Assert.Equal(HttpStatusCode.Created, firstResponse.StatusCode);
        var firstTurn = await firstResponse.Content.ReadFromJsonAsync<ConversationTurnResponse>(JsonOptions);
        Assert.NotNull(firstTurn);
        Assert.Equal(ConversationRole.User, firstTurn.UserMessage.Role);
        Assert.Equal(ConversationRole.Assistant, firstTurn.AssistantMessage.Role);
        Assert.Equal("Travel reply: Suggest a quiet city break.", firstTurn.AssistantMessage.Content);

        var secondResponse = await _client.PostAsJsonAsync(
            $"/api/v1/conversations/{conversation.Id}/messages",
            new { content = "Keep it under two hours by train." });
        Assert.Equal(HttpStatusCode.Created, secondResponse.StatusCode);

        using (var scope = _factory.Services.CreateScope())
        {
            var context = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var messages = await context.AiConversationMessages
                .Where(item => item.ConversationId == conversation.Id)
                .OrderBy(item => item.CreatedAt)
                .ThenBy(item => item.Id)
                .ToListAsync();
            Assert.Equal(4, messages.Count);
            Assert.Equal(
                new[] { ConversationRole.User, ConversationRole.Assistant, ConversationRole.User, ConversationRole.Assistant },
                messages.Select(message => message.Role));
            var updatedAt = await context.AiConversations
                .Where(item => item.Id == conversation.Id)
                .Select(item => item.UpdatedAt)
                .SingleAsync();
            Assert.NotNull(updatedAt);
        }

        using var providerScope = _factory.Services.CreateScope();
        var provider = providerScope.ServiceProvider.GetRequiredService<TestAssistantLlmClient>();
        var request = provider.Requests.Last();
        Assert.Equal(3, request.Messages.Count);
        Assert.Equal(ConversationRole.User, request.Messages[0].Role);
        Assert.Equal(ConversationRole.Assistant, request.Messages[1].Role);
        Assert.Equal("Keep it under two hours by train.", request.Messages[2].Content);
        Assert.Contains("Reply in the same language", request.SystemInstruction, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SendingMessageLimitsProviderContextToConfiguredRecentHistory()
    {
        var userId = await RegisterAsync("history-window@example.com");
        await LoginAsync("history-window@example.com");
        var conversation = await CreateConversationAsync("History limit");
        var firstMessageTime = DateTime.UtcNow.AddHours(-1);

        using (var scope = _factory.Services.CreateScope())
        {
            var context = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var trip = await context.Trips.SingleAsync(item => item.Id == conversation.TripId);
            trip.Destination = "ConfidentialDestination";
            context.AiConversationMessages.AddRange(
                new AiConversationMessage
                {
                    ConversationId = conversation.Id,
                    Role = ConversationRole.User,
                    Content = "Old question outside history window",
                    CreatedAt = firstMessageTime
                },
                new AiConversationMessage
                {
                    ConversationId = conversation.Id,
                    Role = ConversationRole.Assistant,
                    Content = "Old answer outside history window",
                    CreatedAt = firstMessageTime.AddMinutes(1)
                },
                new AiConversationMessage
                {
                    ConversationId = conversation.Id,
                    Role = ConversationRole.User,
                    Content = "Recent question",
                    CreatedAt = firstMessageTime.AddMinutes(2)
                },
                new AiConversationMessage
                {
                    ConversationId = conversation.Id,
                    Role = ConversationRole.Assistant,
                    Content = "Recent answer",
                    CreatedAt = firstMessageTime.AddMinutes(3)
                });
            await context.SaveChangesAsync();
        }

        var response = await _client.PostAsJsonAsync(
            $"/api/v1/conversations/{conversation.Id}/messages",
            new { content = "Current question" });
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);

        using var providerScope = _factory.Services.CreateScope();
        var provider = providerScope.ServiceProvider.GetRequiredService<TestAssistantLlmClient>();
        var request = provider.Requests.Last();
        Assert.Equal(
            new[] { "Recent question", "Recent answer", "Current question" },
            request.Messages.Select(message => message.Content));
        Assert.DoesNotContain(request.Messages, message => message.Content.StartsWith("Old ", StringComparison.Ordinal));
        var serializedRequest = JsonSerializer.Serialize(request);
        Assert.DoesNotContain("history-window@example.com", serializedRequest, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("ConfidentialDestination", serializedRequest, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TripContextIsOwnerCheckedAndUsesTheConversationTripForEveryMessage()
    {
        var ownerId = await RegisterAsync("trip-context-owner@example.com");
        var otherId = await RegisterAsync("trip-context-other@example.com");
        await LoginAsync("trip-context-owner@example.com");
        int tripId;

        using (var scope = _factory.Services.CreateScope())
        {
            var context = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var trip = AddTrip(ownerId, DateOnly.FromDateTime(DateTime.UtcNow).AddDays(-10));
            trip.Destination = "TripContextDestination";
            trip.DaysNumber = 2;
            trip.TravellersCount = 2;
            trip.Pace = Pace.Relaxed;
            trip.TripInterests.Add(new TripInterest { Interest = new Interest { Name = "Museums" } });
            trip.Days.Add(new TripDay
            {
                DayNumber = 1,
                Date = trip.StartDate,
                WeekDay = "Monday",
                Activities =
                [
                    new Activity
                    {
                        ActivityOrder = 1,
                        Name = "Quiet museum",
                        Description = "Museum note",
                        LocationName = "Old Town",
                        ActivityType = ActivityType.Culture,
                        EstimatedCost = 25,
                        CostBasis = CostBasis.PerPerson,
                        StartTime = new TimeOnly(10, 0),
                        EndTime = new TimeOnly(12, 0)
                    }
                ]
            });
            context.Trips.Add(trip);
            await context.SaveChangesAsync();
            tripId = trip.Id;
        }

        var ownerConversation = await CreateConversationAsync("Trip questions", tripId);

        var tripMessage = await _client.PostAsJsonAsync(
            $"/api/v1/conversations/{ownerConversation.Id}/messages",
            new { content = "ما تكلفة المتحف؟" });
        Assert.Equal(HttpStatusCode.Created, tripMessage.StatusCode);

        using (var scope = _factory.Services.CreateScope())
        {
            var provider = scope.ServiceProvider.GetRequiredService<TestAssistantLlmClient>();
            var request = provider.Requests.Last();
            Assert.Equal("ما تكلفة المتحف؟", request.Messages.Last().Content);
            Assert.Contains("TripContextDestination", request.SystemInstruction, StringComparison.Ordinal);
            Assert.Contains("\"pace\":\"Relaxed\"", request.SystemInstruction, StringComparison.Ordinal);
            Assert.Contains("\"interests\":[\"Museums\"]", request.SystemInstruction, StringComparison.Ordinal);
            Assert.Contains("\"totalForGroup\":50", request.SystemInstruction, StringComparison.Ordinal);
            Assert.DoesNotContain($"\"tripId\":{tripId}", request.SystemInstruction, StringComparison.Ordinal);
            Assert.Contains("Reply in the same language", request.SystemInstruction, StringComparison.Ordinal);
        }

        var englishMessage = await _client.PostAsJsonAsync(
            $"/api/v1/conversations/{ownerConversation.Id}/messages",
            new { content = "What does SkyMate do?" });
        Assert.Equal(HttpStatusCode.Created, englishMessage.StatusCode);
        using (var scope = _factory.Services.CreateScope())
        {
            var provider = scope.ServiceProvider.GetRequiredService<TestAssistantLlmClient>();
            var request = provider.Requests.Last();
            Assert.Equal("What does SkyMate do?", request.Messages.Last().Content);
            Assert.Contains("TripContextDestination", request.SystemInstruction, StringComparison.Ordinal);
            Assert.Contains("Museums", request.SystemInstruction, StringComparison.Ordinal);
        }

        await LoginAsync("trip-context-other@example.com");
        var otherConversation = await CreateConversationAsync("No other user's trip");
        var otherMessage = await _client.PostAsJsonAsync(
            $"/api/v1/conversations/{otherConversation.Id}/messages",
            new { content = "Show me my itinerary" });
        Assert.Equal(HttpStatusCode.Created, otherMessage.StatusCode);
        using (var scope = _factory.Services.CreateScope())
        {
            var provider = scope.ServiceProvider.GetRequiredService<TestAssistantLlmClient>();
            Assert.DoesNotContain("TripContextDestination", provider.Requests.Last().SystemInstruction, StringComparison.Ordinal);
        }

        using var verifyScope = _factory.Services.CreateScope();
        var verifyContext = verifyScope.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.Equal(tripId, (await verifyContext.AiConversations.SingleAsync(item => item.Id == ownerConversation.Id)).TripId);
        Assert.Null(typeof(AiConversationMessage).GetProperty("TripId"));
        Assert.Equal(4, await verifyContext.AiConversationMessages.CountAsync(message => message.ConversationId == ownerConversation.Id));
        Assert.True(await verifyContext.Trips.AnyAsync(item => item.Id == tripId && item.UserId == ownerId));
        Assert.True(await verifyContext.Trips.AnyAsync(item => item.UserId == otherId));
    }

    [Fact]
    public async Task AssistantEnforcesTenMessagesPerMinutePerAuthenticatedUser()
    {
        await RegisterAsync("rate-limit-one@example.com");
        await RegisterAsync("rate-limit-two@example.com");
        await LoginAsync("rate-limit-one@example.com");
        var firstConversation = await CreateConversationAsync("First user");

        HttpResponseMessage? last = null;
        for (var message = 0; message < 10; message++)
        {
            last = await _client.PostAsJsonAsync(
                $"/api/v1/conversations/{firstConversation.Id}/messages",
                new { content = $"Message {message}" });
            Assert.Equal(HttpStatusCode.Created, last.StatusCode);
        }

        last = await _client.PostAsJsonAsync(
            $"/api/v1/conversations/{firstConversation.Id}/messages",
            new { content = "Over the limit" });
        Assert.Equal(HttpStatusCode.TooManyRequests, last.StatusCode);
        Assert.Contains("assistant_rate_limited", await last.Content.ReadAsStringAsync(), StringComparison.Ordinal);

        await LoginAsync("rate-limit-two@example.com");
        var secondConversation = await CreateConversationAsync("Second user");
        Assert.Equal(HttpStatusCode.Created,
            (await _client.PostAsJsonAsync(
                $"/api/v1/conversations/{secondConversation.Id}/messages",
                new { content = "My own quota" })).StatusCode);
    }

    [Fact]
    public async Task ProviderFailureDoesNotPersistAnIncompleteTurn()
    {
        await RegisterAsync("provider-failure@example.com");
        await LoginAsync("provider-failure@example.com");
        var conversation = await CreateConversationAsync("No partial write");
        DateTime? previousUpdatedAt;
        using (var scope = _factory.Services.CreateScope())
        {
            var context = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            previousUpdatedAt = (await context.AiConversations.SingleAsync(item => item.Id == conversation.Id)).UpdatedAt;
            scope.ServiceProvider.GetRequiredService<TestAssistantLlmClient>().FailRequests = true;
        }

        var response = await _client.PostAsJsonAsync(
            $"/api/v1/conversations/{conversation.Id}/messages",
            new { content = "This request should fail." });
        Assert.Equal(HttpStatusCode.BadGateway, response.StatusCode);

        using var verifyScope = _factory.Services.CreateScope();
        var verifyContext = verifyScope.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.Empty(await verifyContext.AiConversationMessages
            .Where(message => message.ConversationId == conversation.Id)
            .ToListAsync());
        Assert.Equal(previousUpdatedAt,
            (await verifyContext.AiConversations.SingleAsync(item => item.Id == conversation.Id)).UpdatedAt);
    }

    [Fact]
    public async Task BlankMessageReturnsBadRequestWithoutCallingProvider()
    {
        await RegisterAsync("blank-message@example.com");
        await LoginAsync("blank-message@example.com");
        var conversation = await CreateConversationAsync("Validation");

        var response = await _client.PostAsJsonAsync(
            $"/api/v1/conversations/{conversation.Id}/messages",
            new { content = "   " });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        using var scope = _factory.Services.CreateScope();
        var provider = scope.ServiceProvider.GetRequiredService<TestAssistantLlmClient>();
        Assert.Empty(provider.Requests);
    }

    [Fact]
    public async Task MessageOverOneThousandCharactersReturnsTheDocumentedClientError()
    {
        await RegisterAsync("long-message@example.com");
        await LoginAsync("long-message@example.com");
        var conversation = await CreateConversationAsync("Length limit");

        var response = await _client.PostAsJsonAsync(
            $"/api/v1/conversations/{conversation.Id}/messages",
            new { content = new string('x', 1001) });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("message_too_long", await response.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        using var scope = _factory.Services.CreateScope();
        Assert.Empty(scope.ServiceProvider.GetRequiredService<TestAssistantLlmClient>().Requests);
    }

    [Fact]
    public async Task KnowledgeBaseIsAdminOnlyEditableAndSeedDefaultsDoNotOverwriteRows()
    {
        const string email = "knowledge-admin@example.com";
        int adminId;
        using (var scope = _factory.Services.CreateScope())
        {
            var userManager = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
            var admin = new ApplicationUser
            {
                UserName = email,
                Email = email,
                EmailConfirmed = true,
                FirstName = "Knowledge",
                LastName = "Admin"
            };
            var created = await userManager.CreateAsync(admin, "SkyMatePass1");
            Assert.True(created.Succeeded, string.Join(";", created.Errors.Select(error => error.Code)));
            var assigned = await userManager.AddToRoleAsync(admin, "Admin");
            Assert.True(assigned.Succeeded, string.Join(";", assigned.Errors.Select(error => error.Code)));
            adminId = admin.Id;
        }

        await RegisterAsync("knowledge-user@example.com");
        await LoginAsync("knowledge-user@example.com");
        Assert.Equal(HttpStatusCode.Forbidden,
            (await _client.GetAsync("/api/v1/admin/assistant/knowledge-base")).StatusCode);

        await LoginAsync(email);
        var seed = await _client.PostAsJsonAsync("/api/v1/admin/assistant/knowledge-base/seed-defaults", new { });
        Assert.Equal(HttpStatusCode.OK, seed.StatusCode);
        Assert.Contains("\"added\":0", await seed.Content.ReadAsStringAsync(), StringComparison.OrdinalIgnoreCase);
        Assert.Contains("\"alreadyPresent\":17", await seed.Content.ReadAsStringAsync(), StringComparison.OrdinalIgnoreCase);
        var repeatSeed = await _client.PostAsJsonAsync("/api/v1/admin/assistant/knowledge-base/seed-defaults", new { });
        Assert.Equal(HttpStatusCode.OK, repeatSeed.StatusCode);
        Assert.Contains("\"added\":0", await repeatSeed.Content.ReadAsStringAsync(), StringComparison.OrdinalIgnoreCase);
        Assert.Contains("\"alreadyPresent\":17", await repeatSeed.Content.ReadAsStringAsync(), StringComparison.OrdinalIgnoreCase);

        var create = await _client.PostAsJsonAsync(
            "/api/v1/admin/assistant/knowledge-base",
            new { title = "Managed entry", content = "Initial text", isActive = true });
        Assert.Equal(HttpStatusCode.Created, create.StatusCode);
        var createdEntry = await create.Content.ReadFromJsonAsync<KnowledgeBaseEntrySummary>(JsonOptions);
        Assert.NotNull(createdEntry);
        var update = await _client.PutAsJsonAsync(
            $"/api/v1/admin/assistant/knowledge-base/{createdEntry.Id}",
            new { title = "Managed entry", content = "Updated without a code change", isActive = true });
        Assert.Equal(HttpStatusCode.OK, update.StatusCode);
        Assert.Contains("Updated without a code change", await update.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.NoContent,
            (await _client.DeleteAsync($"/api/v1/admin/assistant/knowledge-base/{createdEntry.Id}")).StatusCode);

        using var verifyScope = _factory.Services.CreateScope();
        var context = verifyScope.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.Equal(18, await context.KnowledgeBaseEntries.CountAsync());
        Assert.Equal(17, await context.KnowledgeBaseEntries.CountAsync(entry => entry.IsActive));
        Assert.False(await context.KnowledgeBaseEntries.AnyAsync(entry => entry.Id == createdEntry.Id && entry.IsActive));
        Assert.True(await context.Users.AnyAsync(user => user.Id == adminId));
    }

    [Fact]
    public async Task UsersCannotReadSendOrDeleteAnotherUsersConversation()
    {
        await RegisterAsync("owner@example.com");
        await RegisterAsync("other@example.com");
        await LoginAsync("owner@example.com");
        var conversation = await CreateConversationAsync("Private");

        await LoginAsync("other@example.com");
        Assert.Equal(HttpStatusCode.NotFound,
            (await _client.GetAsync($"/api/v1/conversations/{conversation.Id}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound,
            (await _client.GetAsync($"/api/v1/conversations/{conversation.Id}/messages")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound,
            (await _client.PostAsJsonAsync(
                $"/api/v1/conversations/{conversation.Id}/messages",
                new { content = "Unauthorized" })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound,
            (await _client.DeleteAsync($"/api/v1/conversations/{conversation.Id}")).StatusCode);
        var otherUsersConversationsResponse = await _client.GetAsync("/api/v1/conversations");
        Assert.Equal(HttpStatusCode.OK, otherUsersConversationsResponse.StatusCode);
        Assert.Empty((await otherUsersConversationsResponse.Content
            .ReadFromJsonAsync<ConversationResponse[]>(JsonOptions))!);

        using var scope = _factory.Services.CreateScope();
        var context = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.True(await context.AiConversations.AnyAsync(item => item.Id == conversation.Id));
    }

    [Fact]
    public async Task UserCanReadAndPermanentlyDeleteConversationAndMessages()
    {
        await RegisterAsync("delete-conversation@example.com");
        await LoginAsync("delete-conversation@example.com");
        var conversation = await CreateConversationAsync("Delete me");
        var tripId = conversation.TripId!.Value;
        Assert.Equal(HttpStatusCode.Created,
            (await _client.PostAsJsonAsync(
                $"/api/v1/conversations/{conversation.Id}/messages",
                new { content = "Save this pair." })).StatusCode);

        var messagesResponse = await _client.GetAsync($"/api/v1/conversations/{conversation.Id}/messages");
        Assert.Equal(HttpStatusCode.OK, messagesResponse.StatusCode);
        Assert.Equal(2, (await messagesResponse.Content.ReadFromJsonAsync<ConversationMessageResponse[]>(JsonOptions))!.Length);
        Assert.Equal(HttpStatusCode.OK,
            (await _client.GetAsync($"/api/v1/conversations/{conversation.Id}")).StatusCode);

        Assert.Equal(HttpStatusCode.NoContent,
            (await _client.DeleteAsync($"/api/v1/conversations/{conversation.Id}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound,
            (await _client.GetAsync($"/api/v1/conversations/{conversation.Id}")).StatusCode);

        using var scope = _factory.Services.CreateScope();
        var context = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var deletedConversation = await context.AiConversations.SingleAsync(item => item.Id == conversation.Id);
        Assert.True(deletedConversation.IsDeleted);
        Assert.NotNull(deletedConversation.DeletedAt);
        Assert.Equal(2, await context.AiConversationMessages.CountAsync(item => item.ConversationId == conversation.Id));
        Assert.True(await context.Trips.AnyAsync(item => item.Id == tripId));
    }

    [Fact]
    public async Task ExistingConversationWithoutRecoverableTripLinkRemainsReadableAndDeletable()
    {
        var userId = await RegisterAsync("legacy-conversation@example.com");
        await LoginAsync("legacy-conversation@example.com");
        int conversationId;
        using (var scope = _factory.Services.CreateScope())
        {
            var context = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var conversation = new AiConversation
            {
                UserId = userId,
                Title = "Legacy history",
                Messages = [new AiConversationMessage
                {
                    Role = ConversationRole.User,
                    Content = "Keep this existing history."
                }]
            };
            context.AiConversations.Add(conversation);
            await context.SaveChangesAsync();
            conversationId = conversation.Id;
        }

        var listResponse = await _client.GetAsync("/api/v1/conversations");
        Assert.Equal(HttpStatusCode.OK, listResponse.StatusCode);
        Assert.Contains((await listResponse.Content.ReadFromJsonAsync<ConversationResponse[]>(JsonOptions))!,
            item => item.Id == conversationId && item.TripId is null);
        var messagesResponse = await _client.GetAsync($"/api/v1/conversations/{conversationId}/messages");
        Assert.Equal(HttpStatusCode.OK, messagesResponse.StatusCode);
        Assert.Equal("Keep this existing history.", (await messagesResponse.Content
            .ReadFromJsonAsync<ConversationMessageResponse[]>(JsonOptions))!.Single().Content);

        Assert.Equal(HttpStatusCode.NoContent,
            (await _client.DeleteAsync($"/api/v1/conversations/{conversationId}")).StatusCode);
        using var verifyScope = _factory.Services.CreateScope();
        var verifyContext = verifyScope.ServiceProvider.GetRequiredService<AppDbContext>();
        var deletedConversation = await verifyContext.AiConversations.SingleAsync(item => item.Id == conversationId);
        Assert.True(deletedConversation.IsDeleted);
        Assert.NotNull(deletedConversation.DeletedAt);
        Assert.True(await verifyContext.AiConversationMessages.AnyAsync(item => item.ConversationId == conversationId));
    }

    [Fact]
    public async Task GeminiContinuationMetadataIsPersistedPrivatelyAndNeverReturnedByMessagesApi()
    {
        await RegisterAsync("provider-metadata@example.com");
        await LoginAsync("provider-metadata@example.com");
        var conversation = await CreateConversationAsync("Private provider metadata");
        const string providerMetadata = "[{\"type\":\"thought\",\"signature\":\"opaque-test-signature\"}]";
        using (var scope = _factory.Services.CreateScope())
        {
            scope.ServiceProvider.GetRequiredService<TestAssistantLlmClient>().ProviderContextJsonToReturn = providerMetadata;
        }

        var response = await _client.PostAsJsonAsync(
            $"/api/v1/conversations/{conversation.Id}/messages",
            new { content = "Remember this turn." });
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var responseBody = await response.Content.ReadAsStringAsync();
        Assert.DoesNotContain("opaque-test-signature", responseBody, StringComparison.Ordinal);

        using var scopeAfterWrite = _factory.Services.CreateScope();
        var context = scopeAfterWrite.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.Equal(providerMetadata, await context.AiConversationMessages
            .Where(message => message.ConversationId == conversation.Id && message.Role == ConversationRole.Assistant)
            .Select(message => message.ProviderContextJson)
            .SingleAsync());

        var messagesResponse = await _client.GetAsync($"/api/v1/conversations/{conversation.Id}/messages");
        Assert.DoesNotContain("opaque-test-signature", await messagesResponse.Content.ReadAsStringAsync(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task CompletedTripConversationAndMessagesRemainAvailableAndProtectTheirTrip()
    {
        var userId = await RegisterAsync("completed-trip@example.com");
        await LoginAsync("completed-trip@example.com");
        int tripId;
        using (var scope = _factory.Services.CreateScope())
        {
            var context = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var trip = AddTrip(userId, DateOnly.FromDateTime(DateTime.UtcNow).AddDays(-10));
            trip.Destination = "Completed destination";
            context.Trips.Add(trip);
            await context.SaveChangesAsync();
            tripId = trip.Id;
            Assert.True(trip.HasEndedOn(DateOnly.FromDateTime(DateTime.UtcNow)));
        }

        var conversation = await CreateConversationAsync("Completed trip", tripId);
        Assert.Equal(HttpStatusCode.Created,
            (await _client.PostAsJsonAsync(
                $"/api/v1/conversations/{conversation.Id}/messages",
                new { content = "Keep this completed-trip history." })).StatusCode);

        using (var scope = _factory.Services.CreateScope())
        {
            var context = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var trip = await context.Trips.SingleAsync(item => item.Id == tripId);
            context.Trips.Remove(trip);
            await Assert.ThrowsAsync<DbUpdateException>(() => context.SaveChangesAsync());
        }

        var listResponse = await _client.GetAsync("/api/v1/conversations");
        Assert.Equal(HttpStatusCode.OK, listResponse.StatusCode);
        Assert.Contains((await listResponse.Content.ReadFromJsonAsync<ConversationResponse[]>(JsonOptions))!,
            item => item.Id == conversation.Id && item.TripId == tripId);
        Assert.Equal(HttpStatusCode.OK,
            (await _client.GetAsync($"/api/v1/conversations/{conversation.Id}")).StatusCode);
        var messagesResponse = await _client.GetAsync($"/api/v1/conversations/{conversation.Id}/messages");
        Assert.Equal(HttpStatusCode.OK, messagesResponse.StatusCode);
        Assert.Equal(2, (await messagesResponse.Content.ReadFromJsonAsync<ConversationMessageResponse[]>(JsonOptions))!.Length);

        using var verifyScope = _factory.Services.CreateScope();
        var verifyContext = verifyScope.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.True(await verifyContext.Trips.AnyAsync(item => item.Id == tripId));
        Assert.True(await verifyContext.AiConversations.AnyAsync(item => item.Id == conversation.Id));
        Assert.Equal(2, await verifyContext.AiConversationMessages
            .CountAsync(item => item.ConversationId == conversation.Id));
    }

    [Fact]
    public async Task ConversationCanOnlyBeCreatedForAnOwnedTrip()
    {
        var ownerId = await RegisterAsync("conversation-owner@example.com");
        var otherId = await RegisterAsync("conversation-other@example.com");
        await LoginAsync("conversation-owner@example.com");
        int otherTripId;
        using (var scope = _factory.Services.CreateScope())
        {
            var context = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var trip = AddTrip(otherId, DateOnly.FromDateTime(DateTime.UtcNow));
            context.Trips.Add(trip);
            await context.SaveChangesAsync();
            otherTripId = trip.Id;
        }

        var response = await _client.PostAsJsonAsync(
            "/api/v1/conversations",
            new { title = "Cross-user trip", tripId = otherTripId });
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound,
            (await _client.GetAsync($"/api/v1/conversations?tripId={otherTripId}")).StatusCode);

        using var verifyScope = _factory.Services.CreateScope();
        var verifyContext = verifyScope.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.False(await verifyContext.AiConversations.AnyAsync(item => item.UserId == ownerId));
    }

    [Fact]
    public async Task DeletingAnAccountAlsoDeletesItsTripsConversationsAndMessages()
    {
        var userId = await RegisterAsync("delete-account@example.com");
        await LoginAsync("delete-account@example.com");
        var conversation = await CreateConversationAsync("Account cleanup");
        Assert.Equal(HttpStatusCode.Created,
            (await _client.PostAsJsonAsync(
                $"/api/v1/conversations/{conversation.Id}/messages",
                new { content = "This is removed with the account." })).StatusCode);

        using (var scope = _factory.Services.CreateScope())
        {
            var userManager = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
            var user = await userManager.FindByIdAsync(userId.ToString());
            Assert.NotNull(user);
            var deleted = await userManager.DeleteAsync(user);
            Assert.True(deleted.Succeeded, string.Join(";", deleted.Errors.Select(error => error.Code)));
        }

        using var verifyScope = _factory.Services.CreateScope();
        var verifyContext = verifyScope.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.False(await verifyContext.Users.AnyAsync(user => user.Id == userId));
        Assert.False(await verifyContext.Trips.AnyAsync(trip => trip.UserId == userId));
        Assert.False(await verifyContext.AiConversations.AnyAsync(item => item.UserId == userId));
        Assert.False(await verifyContext.AiConversationMessages.AnyAsync(item => item.ConversationId == conversation.Id));
    }

    [Fact]
    public async Task InvalidConversationIdsReturnNotFoundAndUnauthenticatedRequestsReturnUnauthorized()
    {
        Assert.Equal(HttpStatusCode.Unauthorized, (await _client.GetAsync("/api/v1/conversations")).StatusCode);
        await RegisterAsync("invalid-id@example.com");
        await LoginAsync("invalid-id@example.com");
        Assert.Equal(HttpStatusCode.NotFound, (await _client.GetAsync("/api/v1/conversations/999999")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound,
            (await _client.GetAsync("/api/v1/conversations/999999/messages")).StatusCode);
    }

    [Fact]
    public async Task AuthenticatedAdminWithoutUserRoleCannotUseConversationEndpoints()
    {
        const string email = "admin-only@example.com";
        using (var scope = _factory.Services.CreateScope())
        {
            var userManager = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
            var admin = new ApplicationUser
            {
                UserName = email,
                Email = email,
                EmailConfirmed = true,
                FirstName = "Test",
                LastName = "Admin"
            };
            var created = await userManager.CreateAsync(admin, "SkyMatePass1");
            Assert.True(created.Succeeded, string.Join(";", created.Errors.Select(error => error.Code)));
            var assigned = await userManager.AddToRoleAsync(admin, "Admin");
            Assert.True(assigned.Succeeded, string.Join(";", assigned.Errors.Select(error => error.Code)));
        }

        await LoginAsync(email);

        Assert.Equal(HttpStatusCode.Forbidden, (await _client.GetAsync("/api/v1/conversations")).StatusCode);
    }

    [Fact]
    public async Task UserCanRateAssistantReplyAndAdminCanExportTrainingDataAsJsonl()
    {
        const string adminEmail = "training-admin@example.com";
        using (var scope = _factory.Services.CreateScope())
        {
            var userManager = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
            var admin = new ApplicationUser
            {
                UserName = adminEmail,
                Email = adminEmail,
                FirstName = "Training",
                LastName = "Admin",
                EmailConfirmed = true
            };
            var created = await userManager.CreateAsync(admin, "SkyMatePass1");
            Assert.True(created.Succeeded, string.Join(";", created.Errors.Select(error => error.Code)));
            var assigned = await userManager.AddToRoleAsync(admin, "Admin");
            Assert.True(assigned.Succeeded, string.Join(";", assigned.Errors.Select(error => error.Code)));
        }

        await RegisterAsync("feedback-user@example.com");
        await LoginAsync("feedback-user@example.com");
        var conversation = await CreateConversationAsync("Feedback and export");

        var firstTurn = await (await _client.PostAsJsonAsync(
            $"/api/v1/conversations/{conversation.Id}/messages",
            new { content = "Helpful question" }))
            .Content.ReadFromJsonAsync<ConversationTurnResponse>(JsonOptions);
        var secondTurn = await (await _client.PostAsJsonAsync(
            $"/api/v1/conversations/{conversation.Id}/messages",
            new { content = "Unhelpful question" }))
            .Content.ReadFromJsonAsync<ConversationTurnResponse>(JsonOptions);
        Assert.NotNull(firstTurn);
        Assert.NotNull(secondTurn);

        // User messages cannot be rated.
        Assert.Equal(HttpStatusCode.NotFound,
            (await _client.PostAsJsonAsync(
                $"/api/v1/conversations/{conversation.Id}/messages/{firstTurn.UserMessage.Id}/feedback",
                new { isHelpful = true })).StatusCode);

        // Rate assistant replies 👍 and 👎.
        Assert.Equal(HttpStatusCode.NoContent,
            (await _client.PostAsJsonAsync(
                $"/api/v1/conversations/{conversation.Id}/messages/{firstTurn.AssistantMessage.Id}/feedback",
                new { isHelpful = true })).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent,
            (await _client.PostAsJsonAsync(
                $"/api/v1/conversations/{conversation.Id}/messages/{secondTurn.AssistantMessage.Id}/feedback",
                new { isHelpful = false })).StatusCode);

        var messages = await (await _client.GetAsync($"/api/v1/conversations/{conversation.Id}/messages"))
            .Content.ReadFromJsonAsync<ConversationMessageResponse[]>(JsonOptions);
        Assert.NotNull(messages);
        Assert.True(messages.Single(m => m.Id == firstTurn.AssistantMessage.Id).IsHelpful);
        Assert.False(messages.Single(m => m.Id == secondTurn.AssistantMessage.Id).IsHelpful);

        // Soft-delete the conversation; data must still be exportable by Admin.
        Assert.Equal(HttpStatusCode.NoContent,
            (await _client.DeleteAsync($"/api/v1/conversations/{conversation.Id}")).StatusCode);

        // Regular users cannot export training data.
        Assert.Equal(HttpStatusCode.Forbidden,
            (await _client.GetAsync("/api/v1/admin/assistant/training-data/export")).StatusCode);

        await LoginAsync(adminEmail);
        var helpfulOnlyResponse = await _client.GetAsync("/api/v1/admin/assistant/training-data/export?onlyHelpful=true");
        Assert.Equal(HttpStatusCode.OK, helpfulOnlyResponse.StatusCode);
        Assert.Equal("application/x-ndjson", helpfulOnlyResponse.Content.Headers.ContentType?.MediaType);
        var helpfulJsonl = await helpfulOnlyResponse.Content.ReadAsStringAsync();
        Assert.Contains("Helpful question", helpfulJsonl, StringComparison.Ordinal);
        Assert.DoesNotContain("Unhelpful question", helpfulJsonl, StringComparison.Ordinal);

        var allResponse = await _client.GetAsync("/api/v1/admin/assistant/training-data/export?onlyHelpful=false");
        Assert.Equal(HttpStatusCode.OK, allResponse.StatusCode);
        var allJsonl = await allResponse.Content.ReadAsStringAsync();
        Assert.Contains("Helpful question", allJsonl, StringComparison.Ordinal);
        Assert.Contains("Unhelpful question", allJsonl, StringComparison.Ordinal);
    }

    private async Task<int> RegisterAsync(string email)
    {
        var response = await _client.PostAsJsonAsync("/api/v1/auth/register", new
        {
            firstName = "Sky",
            lastName = "Mate",
            email,
            password = "SkyMatePass1",
            confirmPassword = "SkyMatePass1"
        });
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var id = (await response.Content.ReadFromJsonAsync<RegisterResponse>(JsonOptions))!.Id;
        var message = _factory.Services.GetRequiredService<CapturingEmailSender>()
            .Latest(email, "Confirm your SkyMate email");
        var body = WebUtility.HtmlDecode(message.HtmlBody);
        var link = Regex.Match(body, "href=\"([^\"]+)\"");
        Assert.True(link.Success);
        var token = QueryHelpers.ParseQuery(new Uri(link.Groups[1].Value).Fragment[1..])["token"].ToString();
        Assert.Equal(HttpStatusCode.NoContent,
            (await _client.PostAsJsonAsync("/api/v1/auth/confirm-email", new { email, token })).StatusCode);
        _registeredUserIds[email] = id;
        return id;
    }

    private async Task LoginAsync(string email)
    {
        var response = await _client.PostAsJsonAsync("/api/v1/auth/login", new
        {
            email,
            password = "SkyMatePass1"
        });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var login = (await response.Content.ReadFromJsonAsync<LoginResponse>(JsonOptions))!;
        _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", login.AccessToken);
        _currentUserId = _registeredUserIds.GetValueOrDefault(email);
    }

    private async Task<ConversationResponse> CreateConversationAsync(string title, int? tripId = null)
    {
        Assert.NotNull(_currentUserId);
        if (tripId is null)
        {
            using var scope = _factory.Services.CreateScope();
            var context = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var trip = AddTrip(_currentUserId.Value, DateOnly.FromDateTime(DateTime.UtcNow).AddDays(1));
            context.Trips.Add(trip);
            await context.SaveChangesAsync();
            tripId = trip.Id;
        }

        var response = await _client.PostAsJsonAsync("/api/v1/conversations", new { title, tripId });
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<ConversationResponse>(JsonOptions))!;
    }

    private static Trip AddTrip(int userId, DateOnly startDate) => new()
    {
        UserId = userId,
        Destination = "Cairo",
        Budget = 1000,
        Currency = "USD",
        DaysNumber = 2,
        TravellersCount = 1,
        StartDate = startDate,
        Pace = Pace.Balanced
    };

    public void Dispose()
    {
        _client.Dispose();
        _factory.Dispose();
    }
}