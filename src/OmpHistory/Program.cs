using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.HttpOverrides;
using OmpHistory.Components;
using OmpHistory.Data;
using OmpHistory.Models;
using OmpHistory.Services;

var builder = WebApplication.CreateBuilder(args);
builder.WebHost.UseStaticWebAssets();

var urls = builder.Configuration["Urls"] ?? Environment.GetEnvironmentVariable("ASPNETCORE_URLS");
if (string.IsNullOrWhiteSpace(urls))
{
    var envUrl = Environment.GetEnvironmentVariable("OMP_HISTORY_URL")?.Trim().TrimEnd('/');
    var envPort = Environment.GetEnvironmentVariable("OMP_HISTORY_PORT")?.Trim();
    if (!string.IsNullOrWhiteSpace(envUrl))
    {
        builder.WebHost.UseUrls(envUrl);
    }
    else if (!string.IsNullOrWhiteSpace(envPort))
    {
        builder.WebHost.UseUrls($"http://localhost:{envPort}");
    }
    else
    {
        builder.WebHost.UseUrls("http://localhost:5180");
    }
}

builder.Services.AddHttpContextAccessor();
builder.Services.AddSingleton<HistoryNotifier>();
builder.Services.AddSingleton<ActiveSessionTracker>();
builder.Services.AddSingleton<HistoryRepository>(sp =>
{
    var config = sp.GetRequiredService<IConfiguration>();
    var notifier = sp.GetRequiredService<HistoryNotifier>();
    var dbPath = config["Database:Path"];
    if (string.IsNullOrWhiteSpace(dbPath))
    {
        dbPath = Path.Combine(builder.Environment.ContentRootPath, "omp-history.db");
    }
    return new HistoryRepository(dbPath, notifier);
});
builder.Services.AddSingleton<GitCompareService>();
builder.Services.AddSingleton<NtfyService>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<NtfyService>());

builder.Services.AddRazorComponents()
    .AddInteractiveServerComponents();

var app = builder.Build();

var forwardedHeadersOptions = new ForwardedHeadersOptions
{
    ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto,
    RequireHeaderSymmetry = false
};
forwardedHeadersOptions.KnownIPNetworks.Clear();
forwardedHeadersOptions.KnownProxies.Clear();
app.UseForwardedHeaders(forwardedHeadersOptions);

var configuredPathBase = builder.Configuration["PathBase"] ?? Environment.GetEnvironmentVariable("OMP_HISTORY_PATH_BASE");
if (!string.IsNullOrWhiteSpace(configuredPathBase))
{
    var normalizedPathBase = "/" + configuredPathBase.Trim().Trim('/');
    app.UsePathBase(normalizedPathBase);
}

app.Use(async (context, next) =>
{
    var forwardedPrefix = context.Request.Headers["X-Forwarded-Prefix"].FirstOrDefault();
    if (!string.IsNullOrWhiteSpace(forwardedPrefix))
    {
        context.Request.PathBase = new PathString("/" + forwardedPrefix.Trim().Trim('/'));
    }
    await next();
});

var configuredAuth = (builder.Configuration["BasicAuth"] ?? Environment.GetEnvironmentVariable("OMP_HISTORY_AUTH"))?.Trim();
if (!string.IsNullOrWhiteSpace(configuredAuth))
{
    var expectedCredentials = configuredAuth.Contains(':') ? configuredAuth : $"omp:{configuredAuth}";
    var expectedBytes = Encoding.UTF8.GetBytes(expectedCredentials);

    app.Use(async (context, next) =>
    {
        var authHeader = context.Request.Headers.Authorization.FirstOrDefault();
        if (!string.IsNullOrWhiteSpace(authHeader) && authHeader.StartsWith("Basic ", StringComparison.OrdinalIgnoreCase))
        {
            var token = authHeader["Basic ".Length..].Trim();
            try
            {
                var decodedBytes = Convert.FromBase64String(token);
                if (CryptographicOperations.FixedTimeEquals(decodedBytes, expectedBytes))
                {
                    await next();
                    return;
                }
            }
            catch
            {
                // Invalid base64
            }
        }

        context.Response.Headers.WWWAuthenticate = "Basic realm=\"OMP History\", charset=\"UTF-8\"";
        context.Response.StatusCode = StatusCodes.Status401Unauthorized;
        await context.Response.WriteAsync("Unauthorized");
    });
}

if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler("/Error", createScopeForErrors: true);
}
app.UseStatusCodePagesWithReExecute("/not-found", createScopeForStatusCodePages: true);
app.UseAntiforgery();
var api = app.MapGroup("/api");

api.MapGet("/repos", (HistoryRepository repo) =>
    Results.Ok(repo.GetRepos()));

api.MapGet("/repos/{repoName}/sessions", (string repoName, HistoryRepository repo) =>
    Results.Ok(repo.GetSessionsByRepo(repoName)));

api.MapGet("/sessions", (string? repo, HistoryRepository repository) =>
{
    if (!string.IsNullOrWhiteSpace(repo))
    {
        return Results.Ok(repository.GetSessionsByRepo(repo));
    }
    return Results.Ok(repository.GetAllSessions());
});

api.MapGet("/sessions/{sessionId}", (string sessionId, HistoryRepository repo) =>
{
    var session = repo.GetSession(sessionId);
    return session is not null ? Results.Ok(session) : Results.NotFound(new { error = "Session not found" });
});

api.MapGet("/sessions/{sessionId}/export-jsonl", (string sessionId, string? cwd, string? model, HistoryRepository repo) =>
{
    var jsonl = repo.ExportSessionJsonl(sessionId, cwd, model);
    if (jsonl is null)
    {
        return Results.NotFound(new { error = "Session not found" });
    }
    return Results.Text(jsonl, "application/x-ndjson", Encoding.UTF8);
});

api.MapPost("/sessions", (CreateSessionRequest req, HistoryRepository repo, ActiveSessionTracker tracker) =>
{
    if (string.IsNullOrWhiteSpace(req.SessionId))
    {
        return Results.BadRequest(new { error = "sessionId is required" });
    }

    repo.UpsertSession(req.SessionId, req.Repo, req.Name, req.RepoPath);
    tracker.RecordHeartbeat(req.SessionId);
    return Results.Created($"/api/sessions/{req.SessionId}", new
    {
        sessionId = req.SessionId,
        repo = req.Repo,
        name = req.Name
    });
});

api.MapPut("/sessions/{sessionId}", (string sessionId, RenameSessionRequest req, HistoryRepository repo, ActiveSessionTracker tracker) =>
{
    if (string.IsNullOrWhiteSpace(req.Name))
    {
        return Results.BadRequest(new { error = "name is required" });
    }

    var updated = repo.RenameSession(sessionId, req.Name, req.Repo, req.RepoPath);
    tracker.RecordHeartbeat(sessionId);
    return updated ? Results.Ok(new { sessionId, name = req.Name }) : Results.NotFound(new { error = "Session not found" });
});

api.MapDelete("/sessions/{sessionId}", (string sessionId, HistoryRepository repo) =>
{
    var deleted = repo.DeleteSession(sessionId);
    return deleted ? Results.NoContent() : Results.NotFound(new { error = "Session not found" });
});

api.MapGet("/deleted-sessions", (HistoryRepository repo) =>
    Results.Ok(repo.GetDeletedSessionIds()));

api.MapGet("/sessions/{sessionId}/conversations", (string sessionId, HistoryRepository repo) =>
    Results.Ok(repo.GetConversations(sessionId)));

api.MapPost("/conversations", (
    CreateConversationRequest req,
    HttpRequest httpRequest,
    HistoryRepository repo,
    ActiveSessionTracker tracker,
    NtfyService ntfyService) =>
{
    if (string.IsNullOrWhiteSpace(req.SessionId))
    {
        return Results.BadRequest(new { error = "sessionId is required" });
    }

    var record = repo.AddConversation(
        req.SessionId,
        req.Prompt ?? string.Empty,
        req.ResponseMd ?? string.Empty,
        req.Repo,
        req.SessionName,
        req.RepoPath,
        req.DiffPatch,
        req.GitTreeBefore,
        req.GitTreeAfter,
        req.CreditsUsed,
        req.CostUsd,
        req.TotalTokens,
        req.Model,
        req.SuggestionIds,
        req.ThoughtsMd,
        req.IsPending,
        req.ConversationId);
    tracker.RecordHeartbeat(req.SessionId);
    if (req.CopilotQuota is not null)
    {
        tracker.UpdateCopilotQuota(req.CopilotQuota);
    }

    if (!record.IsPending)
    {
        string? publicBaseUrl = null;
        if (httpRequest.Host.HasValue)
        {
            var pathBase = httpRequest.PathBase.HasValue ? httpRequest.PathBase.Value : string.Empty;
            publicBaseUrl = $"{httpRequest.Scheme}://{httpRequest.Host.Value}{pathBase}".TrimEnd('/');
        }
        _ = ntfyService.NotifyTurnCompletedAsync(record, req.Repo, req.SessionName, publicBaseUrl);
    }

    return Results.Created($"/api/sessions/{req.SessionId}/conversations/{record.Id}", record);
});

api.MapPut("/conversations/{conversationId:long}", (
    long conversationId,
    UpdateConversationRequest req,
    HttpRequest httpRequest,
    HistoryRepository repo,
    ActiveSessionTracker tracker,
    NtfyService ntfyService) =>
{
    var existing = repo.GetTurnDetails(conversationId)?.Conversation;
    var wasPending = existing?.IsPending ?? false;

    var updated = repo.UpdateConversation(conversationId, req);
    if (updated is null)
    {
        return Results.NotFound(new { error = "Conversation not found" });
    }

    tracker.RecordHeartbeat(updated.SessionId, req.Repo);
    if (req.CopilotQuota is not null)
    {
        tracker.UpdateCopilotQuota(req.CopilotQuota);
    }

    if (wasPending && !updated.IsPending && !string.IsNullOrWhiteSpace(updated.ResponseMd))
    {
        string? publicBaseUrl = null;
        if (httpRequest.Host.HasValue)
        {
            var pathBase = httpRequest.PathBase.HasValue ? httpRequest.PathBase.Value : string.Empty;
            publicBaseUrl = $"{httpRequest.Scheme}://{httpRequest.Host.Value}{pathBase}".TrimEnd('/');
        }
        _ = ntfyService.NotifyTurnCompletedAsync(updated, req.Repo, req.SessionName, publicBaseUrl);
    }

    return Results.Ok(updated);
});

api.MapDelete("/conversations/{conversationId:long}", (long conversationId, HistoryRepository repo) =>
    repo.DeleteConversation(conversationId) ? Results.NoContent() : Results.NotFound());

api.MapGet("/settings", (HistoryRepository repo) =>
    Results.Ok(repo.GetAppSettings()));

api.MapPut("/settings", (AppSettingsRecord settings, HistoryRepository repo) =>
    Results.Ok(repo.SaveAppSettings(settings)));

api.MapPost("/ntfy/test", async (HttpRequest httpRequest, NtfyService ntfyService) =>
{
    string? publicBaseUrl = null;
    if (httpRequest.Host.HasValue)
    {
        var pathBase = httpRequest.PathBase.HasValue ? httpRequest.PathBase.Value : string.Empty;
        publicBaseUrl = $"{httpRequest.Scheme}://{httpRequest.Host.Value}{pathBase}".TrimEnd('/');
    }
    var (ok, message) = await ntfyService.SendTestNotificationAsync(publicBaseUrl);
    return ok ? Results.Ok(new { ok = true, message }) : Results.BadRequest(new { ok = false, message });
});
api.MapGet("/active-sessions", (ActiveSessionTracker tracker) =>
    Results.Ok(tracker.GetActiveSessionIds()));

api.MapGet("/copilot-quota", (ActiveSessionTracker tracker) =>
    Results.Ok(tracker.LatestCopilotQuota));

api.MapPost("/sessions/{sessionId}/heartbeat", async (string sessionId, HttpRequest httpRequest, HistoryRepository repo, ActiveSessionTracker tracker) =>
{
    string? hbRepo = null;
    if (httpRequest.ContentLength is > 0)
    {
        try
        {
            var hb = await httpRequest.ReadFromJsonAsync<ActiveSessionHeartbeatRequest>();
            hbRepo = hb?.Repo;
            if (!string.IsNullOrWhiteSpace(hb?.RepoPath))
            {
                repo.UpdateSessionRepoPath(sessionId, hb.RepoPath);
            }
            if (hb?.CopilotQuota is not null)
            {
                tracker.UpdateCopilotQuota(hb.CopilotQuota);
            }
        }
        catch
        {
            // ignore optional heartbeat body parse errors
        }
    }

    tracker.RecordHeartbeat(sessionId, hbRepo);
    var items = tracker.DequeuePendingFeedback(sessionId);
    var resumeSessionId = tracker.DequeuePendingResume(sessionId, hbRepo);
    var deletedSessionIds = repo.GetDeletedSessionIds();
    return Results.Ok(new { sessionId, items, resumeSessionId, deletedSessionIds });
});

api.MapPost("/sessions/{sessionId}/resume", (string sessionId, HistoryRepository repo, ActiveSessionTracker tracker) =>
{
    var session = repo.GetSession(sessionId);
    var deliveredToActive = tracker.RequestResumeSession(sessionId, session?.Repo);
    return Results.Ok(new { sessionId, deliveredToActive });
});

api.MapGet("/sessions/{sessionId}/feedback/pending", (string sessionId, ActiveSessionTracker tracker) =>
{
    var items = tracker.DequeuePendingFeedback(sessionId);
    return Results.Ok(new { sessionId, items });
});

api.MapPost("/sessions/{sessionId}/feedback", (string sessionId, CreateFeedbackRequest req, ActiveSessionTracker tracker) =>
{
    if (string.IsNullOrWhiteSpace(req.Comment))
    {
        return Results.BadRequest(new { error = "comment is required" });
    }

    var item = tracker.EnqueueFeedback(sessionId, req.Comment, req.QuotedText, req.ConversationId, req.LocationContext);
    return Results.Accepted($"/api/sessions/{sessionId}/feedback/{item.Id}", new
    {
        item,
        isSessionActive = tracker.IsSessionActive(sessionId)
    });
});

api.MapGet("/repos/{repoName}/suggestions", (string repoName, HistoryRepository repo) =>
    Results.Ok(repo.GetSuggestionsByRepo(repoName)));

api.MapPost("/suggestions", (CreateSuggestionRequest req, HistoryRepository repo) =>
{
    if (string.IsNullOrWhiteSpace(req.Title) && string.IsNullOrWhiteSpace(req.HumanSummary))
    {
        return Results.BadRequest(new { error = "title or humanSummary is required" });
    }
    var created = repo.AddSuggestion(req);
    return Results.Created($"/api/suggestions/{created.Id}", created);
});

api.MapDelete("/suggestions/{id:long}", (long id, HistoryRepository repo) =>
    repo.DeleteSuggestion(id) ? Results.NoContent() : Results.NotFound());

api.MapPost("/suggestions/{id:long}/change", (
    long id,
    SendSuggestionChangeRequest? req,
    HistoryRepository repo,
    ActiveSessionTracker tracker) =>
{
    var suggestion = repo.GetSuggestion(id);
    if (suggestion is null)
    {
        return Results.NotFound(new { error = "suggestion not found" });
    }

    var targetSessionId = !string.IsNullOrWhiteSpace(req?.TargetSessionId)
        ? req.TargetSessionId.Trim()
        : suggestion.SessionId;

    if (string.IsNullOrWhiteSpace(targetSessionId))
    {
        var repoSessions = repo.GetSessionsByRepo(suggestion.Repo);
        targetSessionId = repoSessions.FirstOrDefault(s => tracker.IsSessionActive(s.SessionId))?.SessionId
            ?? repoSessions.FirstOrDefault()?.SessionId;
    }

    if (string.IsNullOrWhiteSpace(targetSessionId))
    {
        return Results.BadRequest(new { error = "No target session available for this repository" });
    }

    var item = tracker.EnqueueSuggestionChange(targetSessionId, suggestion);
    repo.UpdateSuggestionStatus(id, "sent");
    return Results.Accepted($"/api/sessions/{targetSessionId}/feedback/{item.Id}", new
    {
        item,
        targetSessionId,
        isSessionActive = tracker.IsSessionActive(targetSessionId)
    });
});

api.MapGet("/repos/{repoName}/git/overview", (string repoName, string? repoPath, GitCompareService gitService) =>
    Results.Ok(gitService.GetRepoOverview(repoName, repoPath)));

api.MapGet("/repos/{repoName}/git/diff", (
    string repoName,
    string? mode,
    string? baseRef,
    string? targetRef,
    string? fileFilter,
    string? repoPath,
    GitCompareService gitService) =>
    Results.Ok(gitService.GetDiff(repoName, mode ?? "working", baseRef, targetRef, fileFilter, repoPath)));

api.MapGet("/personal-docs", (bool? enabledOnly, string? repo, string? repoPath, HistoryRepository repoDb) =>
{
    var docs = repoDb.GetPersonalDocs(enabledOnly ?? false);
    var resolutions = repoDb.GetPersonalDocResolutions(repo);
    var resolvedRepoPath = repoPath;
    if (string.IsNullOrWhiteSpace(resolvedRepoPath) && !string.IsNullOrWhiteSpace(repo))
    {
        resolvedRepoPath = repoDb.GetRepoPath(repo);
    }
    var agentsFiles = ContradictionDetector.LoadAgentsMdFiles(resolvedRepoPath);
    var contradictions = ContradictionDetector.DetectContradictions(docs, agentsFiles, resolutions);
    return Results.Ok(new { docs, resolutions, contradictions });
});

api.MapPost("/personal-docs", (CreatePersonalDocRequest req, HistoryRepository repoDb) =>
{
    if (string.IsNullOrWhiteSpace(req.Name))
    {
        return Results.BadRequest(new { error = "name is required" });
    }
    try
    {
        var created = repoDb.CreatePersonalDoc(req);
        return Results.Created($"/api/personal-docs/{created.Id}", created);
    }
    catch (Exception ex)
    {
        return Results.BadRequest(new { error = ex.Message });
    }
});

api.MapPut("/personal-docs/{id:long}", (long id, UpdatePersonalDocRequest req, HistoryRepository repoDb) =>
{
    try
    {
        var updated = repoDb.UpdatePersonalDoc(id, req);
        return updated is not null ? Results.Ok(updated) : Results.NotFound(new { error = "doc not found" });
    }
    catch (Exception ex)
    {
        return Results.BadRequest(new { error = ex.Message });
    }
});

api.MapDelete("/personal-docs/{id:long}", (long id, HistoryRepository repoDb) =>
    repoDb.DeletePersonalDoc(id) ? Results.NoContent() : Results.NotFound());

api.MapPost("/personal-docs/resolutions", (SavePersonalDocResolutionRequest req, HistoryRepository repoDb) =>
{
    if (string.IsNullOrWhiteSpace(req.PersonalStatement))
    {
        return Results.BadRequest(new { error = "personalStatement is required" });
    }
    var saved = repoDb.SavePersonalDocResolution(req);
    return Results.Ok(saved);
});

api.MapDelete("/personal-docs/resolutions/{id:long}", (long id, HistoryRepository repoDb) =>
    repoDb.DeletePersonalDocResolution(id) ? Results.NoContent() : Results.NotFound());

app.MapStaticAssets();
app.MapRazorComponents<App>()
    .AddInteractiveServerRenderMode();

app.Run();
