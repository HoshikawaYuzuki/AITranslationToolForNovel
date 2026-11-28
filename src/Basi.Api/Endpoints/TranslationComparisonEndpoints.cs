using System.Security.Claims;
using System.Text;
using System.Text.RegularExpressions;
using Basi.Api.Data;
using Basi.Api.Workers;
using Basi.Core.Interfaces;
using Basi.Core.Models;
using Basi.Module.Identity.Models;
using Basi.Module.StoryMemory.Services;
using Basi.Module.Translation.Services;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;

namespace Basi.Api.Endpoints;

public static partial class TranslationComparisonEndpoints
{
    public static IEndpointRouteBuilder MapTranslationComparisonEndpoints(this IEndpointRouteBuilder app)
    {
        MapContextPreviewEndpoint(app);
        MapCompareEndpoints(app);
        MapExportEndpoint(app);
        return app;
    }

    private static void MapContextPreviewEndpoint(IEndpointRouteBuilder app)
    {
        // GET /api/novels/{novelId:guid}/context-preview
        app.MapGet("/api/novels/{novelId:guid}/context-preview", async (
            HttpContext ctx,
            Guid novelId,
            string? targetLanguage,
            int? startOrder,
            int? endOrder,
            string? mode,
            Guid? jobId,
            BasiDbContext db,
            UserManager<ApplicationUser> userManager,
            ITranslationContextBuilder contextBuilder,
            ITranslationPromptBuilder promptBuilder,
            CancellationToken ct) =>
        {
            var (user, authErr) = await ResolveUserAsync(ctx, userManager);
            if (authErr is not null) return authErr;

            if (novelId == Guid.Empty)
                return Results.BadRequest(new { error = "Valid novelId is required." });

            if (!TryNormalizeTargetLanguage(targetLanguage, out var normLang, out var langErr))
                return Results.BadRequest(new { error = langErr });

            TranslationMode parsedMode;
            if (string.IsNullOrWhiteSpace(mode))
            {
                parsedMode = TranslationMode.ContextAware;
            }
            else if (!StoryEntityNormalizer.TryParseTranslationMode(mode, out parsedMode))
            {
                return Results.BadRequest(new { error = "Invalid mode. Expected 'ContextAware' or 'Direct'." });
            }

            var effectiveStart = startOrder ?? 0;
            if (effectiveStart < 0 || endOrder < 0 || (endOrder.HasValue && endOrder.Value < effectiveStart))
                return Results.BadRequest(new { error = "Invalid segment order range." });

            var novel = await db.Novels
                .AsNoTracking()
                .Include(n => n.Segments)
                .FirstOrDefaultAsync(n => n.Id == novelId && n.OwnerId == user!.Id, ct);

            if (novel == null)
                return Results.NotFound(new { error = "Novel not found or access denied." });

            var orderedSegments = novel.Segments.OrderBy(s => s.Order).ToList();
            if (orderedSegments.Count == 0)
                return Results.BadRequest(new { error = "Novel has no segments to preview." });

            var targetSegments = endOrder.HasValue
                ? orderedSegments.Where(s => s.Order >= effectiveStart && s.Order <= endOrder.Value).ToList()
                : orderedSegments.Where(s => s.Order >= effectiveStart).Take(TranslationQueueWorker.MaxBatchSize).ToList();

            if (targetSegments.Count == 0)
                return Results.BadRequest(new { error = "No novel segments found in the specified order range." });

            if (targetSegments.Count > TranslationQueueWorker.MaxBatchSize)
                return Results.BadRequest(new { error = $"Context preview supports at most {TranslationQueueWorker.MaxBatchSize} target segments per request." });

            Dictionary<int, string>? completedByOrder = null;
            if (jobId.HasValue)
            {
                if (jobId.Value == Guid.Empty)
                    return Results.BadRequest(new { error = "Invalid jobId." });

                var job = await db.TranslationJobs
                    .AsNoTracking()
                    .Include(j => j.TranslatedSegments)
                    .FirstOrDefaultAsync(j => j.Id == jobId.Value && j.OwnerId == user!.Id && j.NovelId == novelId, ct);

                if (job == null)
                    return Results.NotFound(new { error = "Translation job not found for this novel." });

                if (!string.Equals(job.TargetLanguage, normLang, StringComparison.OrdinalIgnoreCase))
                {
                    return Results.BadRequest(new
                    {
                        error = $"Job targetLanguage '{job.TargetLanguage}' does not match requested targetLanguage '{normLang}'."
                    });
                }

                completedByOrder = job.TranslatedSegments
                    .Where(ts => ts.Status == SegmentStatus.Completed && !string.IsNullOrWhiteSpace(ts.TranslatedText))
                    .ToDictionary(ts => ts.Order, ts => ts.TranslatedText!);
            }

            var minTargetOrder = targetSegments[0].Order;
            var maxTargetOrder = targetSegments[^1].Order;

            var precedingWindow = orderedSegments
                .Where(s => s.Order < minTargetOrder)
                .TakeLast(TranslationContextBuilder.DefaultMaxPrecedingSegments)
                .Select(s =>
                {
                    string? translated = null;
                    var hasCompleted = completedByOrder != null && completedByOrder.TryGetValue(s.Order, out translated);
                    return new ContextWindowSegment(s.Order, s.Content, hasCompleted ? translated : null, hasCompleted);
                });

            var targetWindow = targetSegments
                .Select(s => new ContextWindowSegment(s.Order, s.Content, null, false));

            var followingWindow = orderedSegments
                .Where(s => s.Order > maxTargetOrder)
                .Take(TranslationContextBuilder.DefaultMaxFollowingSegments)
                .Select(s => new ContextWindowSegment(s.Order, s.Content, null, false));

            var windowSegments = precedingWindow.Concat(targetWindow).Concat(followingWindow).ToList();

            List<StoryEntity> storyEntities = [];
            List<SceneFact> sceneFacts = [];
            List<SpeechObservation> speechObservations = [];
            if (parsedMode == TranslationMode.ContextAware)
            {
                storyEntities = await db.StoryEntities
                    .AsNoTracking()
                    .Where(e => e.NovelId == novelId && e.OwnerId == user!.Id && e.TargetLanguage.ToLower() == normLang.ToLower())
                    .ToListAsync(ct);
                sceneFacts = await db.SceneFacts
                    .AsNoTracking()
                    .Where(f => f.NovelId == novelId && f.OwnerId == user!.Id && f.TargetLanguage.ToLower() == normLang.ToLower())
                    .ToListAsync(ct);
                speechObservations = await db.SpeechObservations
                    .AsNoTracking()
                    .Where(o => o.NovelId == novelId && o.OwnerId == user!.Id && o.TargetLanguage.ToLower() == normLang.ToLower())
                    .ToListAsync(ct);
            }

            var built = contextBuilder.Build(new ContextBuildRequest(
                parsedMode,
                windowSegments,
                targetSegments.Select(s => s.Order).ToList(),
                storyEntities,
                sceneFacts,
                speechObservations,
                MaxPrecedingSegments: TranslationContextBuilder.DefaultMaxPrecedingSegments,
                MaxPrecedingChars: TranslationQueueWorker.MaxContextChars,
                MaxFollowingSegments: TranslationContextBuilder.DefaultMaxFollowingSegments,
                MaxFollowingChars: TranslationContextBuilder.DefaultMaxFollowingChars));

            var contextHistory = built.PrecedingContext
                .Select(p => new ContextSegmentItem(p.Order, p.SourceText, p.TranslatedText ?? string.Empty, !p.HasTranslation))
                .ToList();
            var promptSegments = targetSegments.Select(s => new SegmentItem(s.Order, s.Content)).ToList();

            var prompt = promptBuilder.BuildPrompt(
                novel.SourceLanguage,
                normLang,
                promptSegments,
                contextHistory,
                built.GlossaryTerms,
                built.SceneFacts,
                built.SpeechObservations,
                built.FollowingContext);

            var batchChars = targetSegments.Sum(s => s.Content.Length);
            var estimatedInputTokens = TranslationQueueWorker.EstimatePreflightInputTokens(
                batchChars,
                targetSegments.Count,
                built.PrecedingChars,
                built.PrecedingContext.Count,
                built.StoryMemoryChars,
                built.StoryMemoryItemCount,
                built.FollowingChars,
                built.FollowingContext.Count);

            return Results.Ok(new
            {
                novelId,
                targetLanguage = normLang,
                mode = parsedMode.ToString(),
                promptVersion = built.PromptVersion,
                jobId,
                targetSegments = targetSegments.Select(s => new
                {
                    segmentId = s.Id,
                    order = s.Order,
                    sourceText = s.Content,
                    sourceLength = s.Content.Length
                }).ToList(),
                precedingContext = built.PrecedingContext.Select(p => new
                {
                    order = p.Order,
                    sourceText = p.SourceText,
                    translatedText = p.TranslatedText,
                    isTranslated = p.HasTranslation
                }).ToList(),
                followingContext = built.FollowingContext.Select(f => new
                {
                    order = f.Order,
                    sourceText = f.SourceText
                }).ToList(),
                glossaryTerms = built.GlossaryTerms,
                sceneFacts = built.SceneFacts,
                speechObservations = built.SpeechObservations,
                estimatedInputTokens,
                systemPrompt = prompt.SystemPrompt,
                userPrompt = prompt.UserPrompt
            });
        }).RequireAuthorization();
    }

    private static void MapCompareEndpoints(IEndpointRouteBuilder app)
    {
        // POST /api/translations/compare — queues a paired Direct + ContextAware comparison run
        app.MapPost("/api/translations/compare", async (
            HttpContext ctx,
            CreateComparisonRequest req,
            BasiDbContext db,
            UserManager<ApplicationUser> userManager,
            IApiKeyVault keyVault,
            IAntiforgery antiforgery,
            CancellationToken ct) =>
        {
            try
            {
                await antiforgery.ValidateRequestAsync(ctx);
            }
            catch (AntiforgeryValidationException)
            {
                return Results.BadRequest(new { error = "Invalid antiforgery token." });
            }

            var (user, authErr) = await ResolveUserAsync(ctx, userManager);
            if (authErr is not null) return authErr;

            if (req.NovelId == Guid.Empty)
                return Results.BadRequest(new { error = "Valid NovelId is required." });

            if (!TryNormalizeTargetLanguage(req.TargetLanguage, out var targetLang, out var langErr))
                return Results.BadRequest(new { error = langErr });

            if (string.IsNullOrWhiteSpace(req.Provider))
                return Results.BadRequest(new { error = "Provider is required." });

            var normProvider = req.Provider.Trim().ToLowerInvariant();
            if (normProvider is not ("gemini" or "openai" or "mock"))
                return Results.BadRequest(new { error = "Provider must be 'gemini', 'openai', or 'mock'." });

            var model = string.IsNullOrWhiteSpace(req.Model)
                ? (normProvider == "gemini" ? "gemini-2.5-flash" : normProvider == "openai" ? "gpt-4o-mini" : "mock-v1")
                : req.Model.Trim();

            if (model.Length > 128 || !ModelNameRegex().IsMatch(model))
                return Results.BadRequest(new { error = "Model name must not exceed 128 characters and contain only alphanumeric characters and delimiters (-, _, ., /, :)." });

            var novel = await db.Novels
                .Include(n => n.Segments)
                .FirstOrDefaultAsync(n => n.Id == req.NovelId && n.OwnerId == user!.Id, ct);

            if (novel == null)
                return Results.NotFound(new { error = "Novel not found or access denied." });

            if (novel.Segments.Count == 0)
                return Results.BadRequest(new { error = "Novel has no segments to translate." });

            var orderedNovelSegments = novel.Segments.OrderBy(s => s.Order).ToList();
            var now = DateTime.UtcNow;

            var directJob = CreateQueuedJob(user!.Id, novel.Id, targetLang, normProvider, model, TranslationMode.Direct, orderedNovelSegments, now);
            var contextJob = CreateQueuedJob(user.Id, novel.Id, targetLang, normProvider, model, TranslationMode.ContextAware, orderedNovelSegments, now.AddMilliseconds(1));

            var hasJobKey = !string.IsNullOrWhiteSpace(req.ApiKey);
            if (hasJobKey)
            {
                var trimmedKey = req.ApiKey!.Trim();
                keyVault.SetJobKey(user.Id, directJob.Id, trimmedKey);
                keyVault.SetJobKey(user.Id, contextJob.Id, trimmedKey);
            }

            try
            {
                db.TranslationJobs.Add(directJob);
                db.TranslationJobs.Add(contextJob);
                db.TranslatedSegments.AddRange(directJob.TranslatedSegments);
                db.TranslatedSegments.AddRange(contextJob.TranslatedSegments);
                await db.SaveChangesAsync(ct);
            }
            catch
            {
                if (hasJobKey)
                {
                    keyVault.RemoveJobKey(directJob.Id);
                    keyVault.RemoveJobKey(contextJob.Id);
                }
                throw;
            }

            return Results.Created(
                $"/api/translations/compare?directJobId={directJob.Id}&contextJobId={contextJob.Id}",
                new
                {
                    directJob = ToJobSummaryDto(directJob, consistencyIssueCount: 0),
                    contextAwareJob = ToJobSummaryDto(contextJob, consistencyIssueCount: 0)
                });
        }).RequireAuthorization();

        // GET /api/translations/compare?directJobId=...&contextJobId=...
        app.MapGet("/api/translations/compare", async (
            HttpContext ctx,
            Guid directJobId,
            Guid contextJobId,
            BasiDbContext db,
            UserManager<ApplicationUser> userManager,
            IStoryMemorySelector storyMemorySelector,
            CancellationToken ct) =>
        {
            var (user, authErr) = await ResolveUserAsync(ctx, userManager);
            if (authErr is not null) return authErr;

            if (directJobId == Guid.Empty || contextJobId == Guid.Empty)
                return Results.BadRequest(new { error = "Both directJobId and contextJobId are required." });

            if (directJobId == contextJobId)
                return Results.BadRequest(new { error = "directJobId and contextJobId must reference two distinct jobs." });

            var directJob = await db.TranslationJobs
                .AsNoTracking()
                .Include(j => j.TranslatedSegments)
                .FirstOrDefaultAsync(j => j.Id == directJobId && j.OwnerId == user!.Id, ct);

            var contextJob = await db.TranslationJobs
                .AsNoTracking()
                .Include(j => j.TranslatedSegments)
                .FirstOrDefaultAsync(j => j.Id == contextJobId && j.OwnerId == user!.Id, ct);

            if (directJob == null || contextJob == null)
                return Results.NotFound(new { error = "One or both translation jobs were not found." });

            if (directJob.NovelId != contextJob.NovelId)
                return Results.BadRequest(new { error = "Compared jobs must belong to the same novel." });

            if (!string.Equals(directJob.TargetLanguage, contextJob.TargetLanguage, StringComparison.OrdinalIgnoreCase))
                return Results.BadRequest(new { error = "Compared jobs must share the same targetLanguage." });

            if (directJob.Mode != TranslationMode.Direct || contextJob.Mode != TranslationMode.ContextAware)
                return Results.BadRequest(new { error = "directJobId must have mode Direct and contextJobId must have mode ContextAware." });

            var entities = await db.StoryEntities
                .AsNoTracking()
                .Where(e => e.NovelId == directJob.NovelId
                    && e.OwnerId == user!.Id
                    && e.TargetLanguage.ToLower() == directJob.TargetLanguage.ToLower())
                .ToListAsync(ct);

            var directIssues = storyMemorySelector.CheckConsistency(
                entities,
                directJob.TranslatedSegments
                    .Where(s => s.Status == SegmentStatus.Completed)
                    .OrderBy(s => s.Order)
                    .Select(s => (s.Order, s.SourceText, s.TranslatedText)));

            var contextIssues = storyMemorySelector.CheckConsistency(
                entities,
                contextJob.TranslatedSegments
                    .Where(s => s.Status == SegmentStatus.Completed)
                    .OrderBy(s => s.Order)
                    .Select(s => (s.Order, s.SourceText, s.TranslatedText)));

            var directByOrder = directJob.TranslatedSegments.ToDictionary(s => s.Order);
            var contextByOrder = contextJob.TranslatedSegments.ToDictionary(s => s.Order);
            var directIssuesByOrder = directIssues.GroupBy(i => i.SegmentOrder).ToDictionary(g => g.Key, g => g.Count());
            var contextIssuesByOrder = contextIssues.GroupBy(i => i.SegmentOrder).ToDictionary(g => g.Key, g => g.Count());

            var allOrders = directByOrder.Keys
                .Union(contextByOrder.Keys)
                .OrderBy(o => o)
                .ToList();

            var differingCount = 0;
            var comparableCompletedCount = 0;
            var segmentRows = new List<object>(allOrders.Count);

            foreach (var order in allOrders)
            {
                directByOrder.TryGetValue(order, out var dSeg);
                contextByOrder.TryGetValue(order, out var cSeg);

                var sourceText = dSeg?.SourceText ?? cSeg?.SourceText ?? string.Empty;
                var dCompleted = dSeg?.Status == SegmentStatus.Completed && !string.IsNullOrWhiteSpace(dSeg.TranslatedText);
                var cCompleted = cSeg?.Status == SegmentStatus.Completed && !string.IsNullOrWhiteSpace(cSeg.TranslatedText);
                var isDifferent = dCompleted && cCompleted
                    && !string.Equals(dSeg!.TranslatedText!.Trim(), cSeg!.TranslatedText!.Trim(), StringComparison.Ordinal);

                if (dCompleted && cCompleted) comparableCompletedCount++;
                if (isDifferent) differingCount++;

                segmentRows.Add(new
                {
                    order,
                    sourceText,
                    directText = dSeg?.TranslatedText,
                    directStatus = (dSeg?.Status ?? SegmentStatus.Pending).ToString(),
                    contextAwareText = cSeg?.TranslatedText,
                    contextAwareStatus = (cSeg?.Status ?? SegmentStatus.Pending).ToString(),
                    isDifferent,
                    directIssueCount = directIssuesByOrder.GetValueOrDefault(order),
                    contextAwareIssueCount = contextIssuesByOrder.GetValueOrDefault(order)
                });
            }

            return Results.Ok(new
            {
                novelId = directJob.NovelId,
                targetLanguage = directJob.TargetLanguage,
                directJob = ToJobSummaryDto(directJob, directIssues.Count),
                contextAwareJob = ToJobSummaryDto(contextJob, contextIssues.Count),
                deltas = new
                {
                    promptTokensDelta = contextJob.PromptTokens - directJob.PromptTokens,
                    completionTokensDelta = contextJob.CompletionTokens - directJob.CompletionTokens,
                    totalTokensDelta = contextJob.TotalTokens - directJob.TotalTokens,
                    requestCountDelta = contextJob.RequestCount - directJob.RequestCount,
                    processingDurationMsDelta = directJob.ProcessingDurationMs.HasValue && contextJob.ProcessingDurationMs.HasValue
                        ? contextJob.ProcessingDurationMs.Value - directJob.ProcessingDurationMs.Value
                        : (long?)null,
                    consistencyIssueDelta = contextIssues.Count - directIssues.Count,
                    differingSegmentCount = differingCount,
                    comparableCompletedSegmentCount = comparableCompletedCount
                },
                directConsistencyIssues = directIssues,
                contextAwareConsistencyIssues = contextIssues,
                segments = segmentRows
            });
        }).RequireAuthorization();
    }

    private static void MapExportEndpoint(IEndpointRouteBuilder app)
    {
        // GET /api/translations/{id:guid}/export — downloads translated text ordered by segment index
        app.MapGet("/api/translations/{id:guid}/export", async (
            HttpContext ctx,
            Guid id,
            BasiDbContext db,
            UserManager<ApplicationUser> userManager,
            CancellationToken ct) =>
        {
            var (user, authErr) = await ResolveUserAsync(ctx, userManager);
            if (authErr is not null) return authErr;

            if (id == Guid.Empty)
                return Results.BadRequest(new { error = "Invalid translation job ID." });

            var job = await db.TranslationJobs
                .AsNoTracking()
                .Include(j => j.Novel)
                .Include(j => j.TranslatedSegments)
                .FirstOrDefaultAsync(j => j.Id == id && j.OwnerId == user!.Id, ct);

            if (job == null)
                return Results.NotFound(new { error = "Translation job not found." });

            var paragraphs = job.TranslatedSegments
                .OrderBy(s => s.Order)
                .Select(s => s.Status switch
                {
                    SegmentStatus.Completed when !string.IsNullOrWhiteSpace(s.TranslatedText) => s.TranslatedText.Trim(),
                    SegmentStatus.Failed => $"[FAILED #{s.Order}]",
                    _ => $"[PENDING #{s.Order}]"
                });

            var content = string.Join("\n\n", paragraphs);
            var safeTitle = SanitizeFileName(job.Novel?.Title);
            var fileName = $"{safeTitle}-{job.TargetLanguage}-{job.Mode}.txt";
            return Results.File(Encoding.UTF8.GetBytes(content), "text/plain; charset=utf-8", fileName);
        }).RequireAuthorization();
    }

    private static TranslationJob CreateQueuedJob(
        Guid ownerId,
        Guid novelId,
        string targetLanguage,
        string provider,
        string model,
        TranslationMode mode,
        IReadOnlyList<Segment> orderedNovelSegments,
        DateTime timestamp)
    {
        var job = new TranslationJob
        {
            Id = Guid.NewGuid(),
            OwnerId = ownerId,
            NovelId = novelId,
            TargetLanguage = targetLanguage,
            Provider = provider,
            Model = model,
            Mode = mode,
            PromptVersion = TranslationContextBuilder.GetPromptVersion(mode),
            ProcessingDurationMs = null,
            Status = JobStatus.Queued,
            TotalSegments = orderedNovelSegments.Count,
            CompletedSegments = 0,
            CreatedAt = timestamp,
            UpdatedAt = timestamp
        };

        foreach (var seg in orderedNovelSegments)
        {
            job.TranslatedSegments.Add(new TranslatedSegment
            {
                Id = Guid.NewGuid(),
                JobId = job.Id,
                SegmentId = seg.Id,
                Order = seg.Order,
                SourceText = seg.Content,
                Status = SegmentStatus.Pending,
                UpdatedAt = timestamp
            });
        }

        return job;
    }

    private static object ToJobSummaryDto(TranslationJob j, int consistencyIssueCount) => new
    {
        id = j.Id,
        novelId = j.NovelId,
        targetLanguage = j.TargetLanguage,
        provider = j.Provider,
        model = j.Model,
        actualModel = j.ActualModel,
        mode = j.Mode.ToString(),
        promptVersion = j.PromptVersion,
        status = j.Status.ToString(),
        totalSegments = j.TotalSegments,
        completedSegments = j.CompletedSegments,
        promptTokens = j.PromptTokens,
        completionTokens = j.CompletionTokens,
        totalTokens = j.TotalTokens,
        requestCount = j.RequestCount,
        processingDurationMs = j.ProcessingDurationMs,
        consistencyIssueCount,
        errorMessage = j.ErrorMessage,
        createdAt = j.CreatedAt,
        updatedAt = j.UpdatedAt
    };

    private static async Task<(ApplicationUser? User, IResult? Error)> ResolveUserAsync(
        HttpContext ctx,
        UserManager<ApplicationUser> userManager)
    {
        if (ctx.User.Identity?.IsAuthenticated != true)
            return (null, Results.Unauthorized());

        var googleId = ctx.User.FindFirst(ClaimTypes.NameIdentifier)?.Value;
        if (googleId is null)
            return (null, Results.Unauthorized());

        var user = await userManager.FindByLoginAsync("Google", googleId);
        if (user is null)
            return (null, Results.Unauthorized());

        return (user, null);
    }

    private static bool TryNormalizeTargetLanguage(string? raw, out string normalized, out string? error)
    {
        normalized = string.Empty;
        error = null;
        if (string.IsNullOrWhiteSpace(raw))
        {
            error = "TargetLanguage is required.";
            return false;
        }

        var trimmed = raw.Trim();
        if (trimmed.Length > 32 || !LanguageTagRegex().IsMatch(trimmed))
        {
            error = "Invalid TargetLanguage format. Must be a valid BCP-47 tag (e.g. vi, en, ja).";
            return false;
        }

        normalized = trimmed;
        return true;
    }

    private static string SanitizeFileName(string? rawTitle)
    {
        if (string.IsNullOrWhiteSpace(rawTitle)) return "translation";
        var cleaned = FileNameInvalidRegex().Replace(rawTitle.Trim(), "-").Trim('-');
        if (string.IsNullOrWhiteSpace(cleaned)) return "translation";
        return cleaned.Length > 48 ? cleaned[..48] : cleaned;
    }

    [GeneratedRegex(@"^[a-zA-Z]{2,3}(-[a-zA-Z0-9]{2,8})*$")]
    private static partial Regex LanguageTagRegex();

    [GeneratedRegex(@"^[a-zA-Z0-9_\-\.\/:]+$")]
    private static partial Regex ModelNameRegex();

    [GeneratedRegex(@"[^a-zA-Z0-9_-]+")]
    private static partial Regex FileNameInvalidRegex();
}

public sealed record CreateComparisonRequest(
    Guid NovelId,
    string TargetLanguage,
    string Provider,
    string? Model = null,
    string? ApiKey = null);
