using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Basi.Api.Data;
using Basi.Api.Workers;
using Basi.Core.Interfaces;
using Basi.Core.Models;
using Basi.Module.Translation.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Basi.Tests.Integration;

[CollectionDefinition("WorkerStaticState", DisableParallelization = true)]
public sealed class WorkerStaticStateCollection : ICollectionFixture<object> { }

[Collection("WorkerStaticState")]
public sealed class TranslationComparisonIntegrationTests
{
    private static async Task<(Guid NovelId, List<Segment> Segments, Guid OwnerId, string GoogleId, string Email)> SeedNovelAsync(
        StoryMemoryTestFactory factory,
        string[] segmentContents)
    {
        var googleId = $"google-cmp-{Guid.NewGuid():N}";
        var email = $"cmp-{Guid.NewGuid():N}@example.com";
        var user = await factory.SeedUserAsync(googleId, email, "Comparison User");

        var novelId = Guid.NewGuid();
        var segments = new List<Segment>();
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<BasiDbContext>();

        var novel = new Novel
        {
            Id = novelId,
            OwnerId = user.Id,
            Title = "Comparison Test Novel",
            SourceLanguage = "ja",
            RawContent = string.Join("\n", segmentContents),
            UploadedAt = DateTime.UtcNow
        };

        for (var i = 0; i < segmentContents.Length; i++)
        {
            var seg = new Segment
            {
                Id = Guid.NewGuid(),
                NovelId = novelId,
                StableId = $"{novelId:N}:{i:D6}",
                Order = i,
                Content = segmentContents[i]
            };
            novel.Segments.Add(seg);
            segments.Add(seg);
        }

        db.Novels.Add(novel);
        await db.SaveChangesAsync();
        return (novelId, segments, user.Id, googleId, email);
    }

    private static HttpClient CreateAuthedClient(StoryMemoryTestFactory factory, string googleId, string email)
    {
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Test-UserId", googleId);
        client.DefaultRequestHeaders.Add("X-Test-Email", email);
        return client;
    }

    private static async Task<HttpResponseMessage> SendWithCsrfAsync(
        StoryMemoryTestFactory factory,
        HttpClient client,
        HttpMethod method,
        string url,
        object? body = null)
    {
        var token = await factory.FetchAntiforgeryTokenAsync(client);
        var req = new HttpRequestMessage(method, url);
        req.Headers.Add("X-XSRF-TOKEN", token);
        if (body != null) req.Content = JsonContent.Create(body);
        return await client.SendAsync(req);
    }

    [Fact]
    public async Task CreateTranslation_ModeDefaultsAndValidation_WorkCorrectly()
    {
        using var factory = new StoryMemoryTestFactory { EnableTestAuth = true };
        var (novelId, _, _, googleId, email) = await SeedNovelAsync(factory, new[] { "Seg zero", "Seg one" });
        var client = CreateAuthedClient(factory, googleId, email);

        // 1. Default omitted mode -> ContextAware / basi-ctx-v1
        var defaultRes = await SendWithCsrfAsync(factory, client, HttpMethod.Post, "/api/translations", new
        {
            novelId,
            targetLanguage = "en",
            provider = "mock"
        });
        Assert.Equal(HttpStatusCode.Created, defaultRes.StatusCode);
        using (var doc = JsonDocument.Parse(await defaultRes.Content.ReadAsStringAsync()))
        {
            Assert.Equal("ContextAware", doc.RootElement.GetProperty("mode").GetString());
            Assert.Equal("basi-ctx-v1", doc.RootElement.GetProperty("promptVersion").GetString());
        }

        // 2. Explicit Direct mode -> Direct / direct-v1
        var directRes = await SendWithCsrfAsync(factory, client, HttpMethod.Post, "/api/translations", new
        {
            novelId,
            targetLanguage = "en",
            provider = "mock",
            mode = "direct"
        });
        Assert.Equal(HttpStatusCode.Created, directRes.StatusCode);
        using (var doc = JsonDocument.Parse(await directRes.Content.ReadAsStringAsync()))
        {
            Assert.Equal("Direct", doc.RootElement.GetProperty("mode").GetString());
            Assert.Equal("direct-v1", doc.RootElement.GetProperty("promptVersion").GetString());
        }

        // 3. Rejects numeric and invalid modes
        var numericRes = await SendWithCsrfAsync(factory, client, HttpMethod.Post, "/api/translations", new
        {
            novelId,
            targetLanguage = "en",
            provider = "mock",
            mode = "1"
        });
        Assert.Equal(HttpStatusCode.BadRequest, numericRes.StatusCode);

        var unknownRes = await SendWithCsrfAsync(factory, client, HttpMethod.Post, "/api/translations", new
        {
            novelId,
            targetLanguage = "en",
            provider = "mock",
            mode = "turbo"
        });
        Assert.Equal(HttpStatusCode.BadRequest, unknownRes.StatusCode);
    }

    [Fact]
    public async Task ContextPreview_DirectVsContextAware_WithOptionalJobAndAuthIsolation()
    {
        using var factory = new StoryMemoryTestFactory { EnableTestAuth = true };
        var (novelId, segments, ownerId, googleId, email) = await SeedNovelAsync(factory, new[]
        {
            "前段の扉が開いた。",
            "アリアは図書室へ入った。",
            "アリアは静かに本を開いた。",
            "次段でカイが現れた。",
            "窓の外は夜だった。"
        });

        // Seed Story Memory items
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<BasiDbContext>();
            db.StoryEntities.Add(new StoryEntity
            {
                Id = Guid.NewGuid(),
                OwnerId = ownerId,
                NovelId = novelId,
                TargetLanguage = "en",
                SourceTerm = "アリア",
                NormalizedSourceTerm = "アリア",
                TranslatedTerm = "Aria",
                Category = StoryEntityCategory.Character,
                Origin = StoryEntityOrigin.Manual,
                Status = FactStatus.Confirmed,
                Version = 1,
                CreatedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow
            });
            db.SceneFacts.Add(new SceneFact
            {
                Id = Guid.NewGuid(),
                OwnerId = ownerId,
                NovelId = novelId,
                TargetLanguage = "en",
                FactKey = "library",
                NormalizedFactKey = "library",
                FactType = SceneFactType.Setting,
                Summary = "Quiet Royal Library",
                Origin = StoryEntityOrigin.Manual,
                Status = FactStatus.Confirmed,
                EvidenceSegmentId = segments[1].Id,
                EvidenceSegmentOrder = 1,
                Version = 1,
                CreatedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow
            });
            db.SpeechObservations.Add(new SpeechObservation
            {
                Id = Guid.NewGuid(),
                OwnerId = ownerId,
                NovelId = novelId,
                TargetLanguage = "en",
                SpeakerName = "アリア",
                NormalizedSpeakerName = "アリア",
                AddresseeName = "カイ",
                NormalizedAddresseeName = "カイ",
                SpeechRegister = "Formal",
                Observation = "Speaks formally in the library",
                Origin = StoryEntityOrigin.Manual,
                Status = FactStatus.Confirmed,
                Version = 1,
                CreatedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow
            });

            var completedJob = new TranslationJob
            {
                Id = Guid.NewGuid(),
                OwnerId = ownerId,
                NovelId = novelId,
                TargetLanguage = "en",
                Provider = "mock",
                Model = "mock-v1",
                Mode = TranslationMode.ContextAware,
                PromptVersion = "basi-ctx-v1",
                Status = JobStatus.Processing,
                TotalSegments = segments.Count,
                CompletedSegments = 1,
                CreatedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow
            };
            db.TranslationJobs.Add(completedJob);
            db.TranslatedSegments.Add(new TranslatedSegment
            {
                Id = Guid.NewGuid(),
                JobId = completedJob.Id,
                SegmentId = segments[0].Id,
                Order = 0,
                SourceText = segments[0].Content,
                TranslatedText = "The front door opened.",
                Status = SegmentStatus.Completed,
                UpdatedAt = DateTime.UtcNow
            });
            await db.SaveChangesAsync();

            var anonClient = factory.CreateClient();
            anonClient.DefaultRequestHeaders.Add("X-Test-Anonymous", "true");
            var anonRes = await anonClient.GetAsync($"/api/novels/{novelId}/context-preview?targetLanguage=en");
            Assert.Equal(HttpStatusCode.Unauthorized, anonRes.StatusCode);

            var otherGoogleId = $"other-{Guid.NewGuid():N}";
            await factory.SeedUserAsync(otherGoogleId, $"{otherGoogleId}@example.com", "Other");
            var otherClient = CreateAuthedClient(factory, otherGoogleId, $"{otherGoogleId}@example.com");
            var otherRes = await otherClient.GetAsync($"/api/novels/{novelId}/context-preview?targetLanguage=en");
            Assert.Equal(HttpStatusCode.NotFound, otherRes.StatusCode);

            var ownerClient = CreateAuthedClient(factory, googleId, email);

            // Direct mode preview omits context and memory
            var directPreview = await ownerClient.GetAsync($"/api/novels/{novelId}/context-preview?targetLanguage=en&startOrder=1&endOrder=2&mode=Direct");
            Assert.Equal(HttpStatusCode.OK, directPreview.StatusCode);
            using (var doc = JsonDocument.Parse(await directPreview.Content.ReadAsStringAsync()))
            {
                var root = doc.RootElement;
                Assert.Equal("Direct", root.GetProperty("mode").GetString());
                Assert.Equal("direct-v1", root.GetProperty("promptVersion").GetString());
                Assert.Equal(0, root.GetProperty("precedingContext").GetArrayLength());
                Assert.Equal(0, root.GetProperty("followingContext").GetArrayLength());
                Assert.Equal(0, root.GetProperty("glossaryTerms").GetArrayLength());
                var userPrompt = root.GetProperty("userPrompt").GetString()!;
                Assert.DoesNotContain("RECENT CONTEXT", userPrompt);
                Assert.DoesNotContain("FOLLOWING CONTEXT", userPrompt);
                Assert.DoesNotContain("STORY MEMORY", userPrompt);
                Assert.Contains("[SEG:1]", userPrompt);
                Assert.Contains("[SEG:2]", userPrompt);
            }

            // ContextAware without jobId falls back to source-only [CTX-PREV:0]
            var ctxNoJob = await ownerClient.GetAsync($"/api/novels/{novelId}/context-preview?targetLanguage=en&startOrder=1&endOrder=2");
            Assert.Equal(HttpStatusCode.OK, ctxNoJob.StatusCode);
            using (var doc = JsonDocument.Parse(await ctxNoJob.Content.ReadAsStringAsync()))
            {
                var root = doc.RootElement;
                Assert.Equal("ContextAware", root.GetProperty("mode").GetString());
                Assert.False(root.GetProperty("precedingContext")[0].GetProperty("isTranslated").GetBoolean());
                Assert.Equal(2, root.GetProperty("followingContext").GetArrayLength());
                Assert.Equal(1, root.GetProperty("glossaryTerms").GetArrayLength());
                Assert.Equal(1, root.GetProperty("sceneFacts").GetArrayLength());
                Assert.Equal(1, root.GetProperty("speechObservations").GetArrayLength());
                var userPrompt = root.GetProperty("userPrompt").GetString()!;
                Assert.Contains("[CTX-PREV:0]", userPrompt);
                Assert.Contains("[CTX-NEXT:3]", userPrompt);
                Assert.Contains("[CTX-NEXT:4]", userPrompt);
                Assert.Contains("アリア -> Aria", userPrompt);
            }

            // ContextAware with jobId uses completed [SEG:0] translated text
            var ctxWithJob = await ownerClient.GetAsync($"/api/novels/{novelId}/context-preview?targetLanguage=en&startOrder=1&endOrder=2&jobId={completedJob.Id}");
            Assert.Equal(HttpStatusCode.OK, ctxWithJob.StatusCode);
            using (var doc = JsonDocument.Parse(await ctxWithJob.Content.ReadAsStringAsync()))
            {
                var root = doc.RootElement;
                Assert.True(root.GetProperty("precedingContext")[0].GetProperty("isTranslated").GetBoolean());
                var userPrompt = root.GetProperty("userPrompt").GetString()!;
                Assert.Contains("[SEG:0] The front door opened.", userPrompt);
            }
        }
    }

    [Fact]
    public async Task PairedComparison_EndToEndWorkerExecution_ComparesPromptsConsistencyAndVaultCleanup()
    {
        var capturedPrompts = new ConcurrentBag<string>();
        using var factory = new StoryMemoryTestFactory
        {
            EnableTestAuth = true,
            ProviderSelector = (_, _) => new StoryMemoryDelegateProvider((req, _) =>
            {
                capturedPrompts.Add(req.UserPrompt);
                var isContext = req.UserPrompt.Contains("アリア -> Aria", StringComparison.Ordinal);
                var sb = new StringBuilder();
                var marker = "--- SEGMENTS TO TRANSLATE ---";
                var idx = req.UserPrompt.IndexOf(marker, StringComparison.Ordinal);
                var targetPart = idx >= 0 ? req.UserPrompt[(idx + marker.Length)..] : req.UserPrompt;
                foreach (var line in targetPart.Split('\n', StringSplitOptions.RemoveEmptyEntries))
                {
                    var trimmed = line.Trim();
                    if (!trimmed.StartsWith("[SEG:", StringComparison.Ordinal)) continue;
                    var endBracket = trimmed.IndexOf(']');
                    var orderStr = trimmed[5..endBracket];
                    if (isContext)
                    {
                        sb.AppendLine($"[SEG:{orderStr}] Aria greeted Kai in line {orderStr}.");
                    }
                    else
                    {
                        sb.AppendLine($"[SEG:{orderStr}] Alia greeted Kai in line {orderStr}.");
                    }
                }

                return Task.FromResult(new AiResponse(sb.ToString().Trim(), 60, 40, 100, "test-model", FinishReason.Stop));
            })
        };

        var (novelId, _, ownerId, googleId, email) = await SeedNovelAsync(factory, new[]
        {
            "アリアが部屋に入った。",
            "アリアは深く息を吸った。",
            "カイは静かに頷いた。"
        });

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<BasiDbContext>();
            db.StoryEntities.Add(new StoryEntity
            {
                Id = Guid.NewGuid(),
                OwnerId = ownerId,
                NovelId = novelId,
                TargetLanguage = "en",
                SourceTerm = "アリア",
                NormalizedSourceTerm = "アリア",
                TranslatedTerm = "Aria",
                Category = StoryEntityCategory.Character,
                Origin = StoryEntityOrigin.Manual,
                Status = FactStatus.Confirmed,
                Version = 1,
                CreatedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow
            });
            await db.SaveChangesAsync();
        }

        var client = CreateAuthedClient(factory, googleId, email);
        var createRes = await SendWithCsrfAsync(factory, client, HttpMethod.Post, "/api/translations/compare", new
        {
            novelId,
            targetLanguage = "en",
            provider = "openai",
            model = "gpt-4o-mini",
            apiKey = "sk-pair-ephemeral-secret"
        });
        Assert.Equal(HttpStatusCode.Created, createRes.StatusCode);

        Guid directJobId;
        Guid contextJobId;
        using (var doc = JsonDocument.Parse(await createRes.Content.ReadAsStringAsync()))
        {
            var root = doc.RootElement;
            directJobId = root.GetProperty("directJob").GetProperty("id").GetGuid();
            contextJobId = root.GetProperty("contextAwareJob").GetProperty("id").GetGuid();
            Assert.Equal("Direct", root.GetProperty("directJob").GetProperty("mode").GetString());
            Assert.Equal("ContextAware", root.GetProperty("contextAwareJob").GetProperty("mode").GetString());
        }

        var vault = factory.Services.GetRequiredService<IApiKeyVault>();
        Assert.True(vault.HasJobKey(directJobId));
        Assert.True(vault.HasJobKey(contextJobId));

        // Execute both queued jobs through TranslationQueueWorker directly
        var worker = new TranslationQueueWorker(
            factory.Services.GetRequiredService<IServiceScopeFactory>(),
            factory.Services.GetRequiredService<ILogger<TranslationQueueWorker>>(),
            factory.Services.GetRequiredService<IJobCancellationRegistry>());

        Assert.True(await worker.ProcessNextJobAsync(CancellationToken.None));
        Assert.True(await worker.ProcessNextJobAsync(CancellationToken.None));

        Assert.False(vault.HasJobKey(directJobId));
        Assert.False(vault.HasJobKey(contextJobId));

        Assert.Equal(2, capturedPrompts.Count);
        Assert.Contains(capturedPrompts, p => !p.Contains("STORY MEMORY", StringComparison.Ordinal) && !p.Contains("RECENT CONTEXT", StringComparison.Ordinal));
        Assert.Contains(capturedPrompts, p => p.Contains("アリア -> Aria", StringComparison.Ordinal));

        // Fetch objective comparison
        var cmpRes = await client.GetAsync($"/api/translations/compare?directJobId={directJobId}&contextJobId={contextJobId}");
        Assert.Equal(HttpStatusCode.OK, cmpRes.StatusCode);

        using (var doc = JsonDocument.Parse(await cmpRes.Content.ReadAsStringAsync()))
        {
            var root = doc.RootElement;
            Assert.Equal(2, root.GetProperty("directJob").GetProperty("consistencyIssueCount").GetInt32());
            Assert.Equal(0, root.GetProperty("contextAwareJob").GetProperty("consistencyIssueCount").GetInt32());
            Assert.Equal(-2, root.GetProperty("deltas").GetProperty("consistencyIssueDelta").GetInt32());
            Assert.Equal(3, root.GetProperty("deltas").GetProperty("differingSegmentCount").GetInt32());
            Assert.Equal(3, root.GetProperty("deltas").GetProperty("comparableCompletedSegmentCount").GetInt32());
            Assert.Equal(3, root.GetProperty("segments").GetArrayLength());
            Assert.True(root.GetProperty("directJob").GetProperty("processingDurationMs").GetInt64() >= 0);
            Assert.True(root.GetProperty("contextAwareJob").GetProperty("processingDurationMs").GetInt64() >= 0);
        }

        // Validation: wrong parameter order (ContextAware passed as directJobId) -> 400
        var swappedRes = await client.GetAsync($"/api/translations/compare?directJobId={contextJobId}&contextJobId={directJobId}");
        Assert.Equal(HttpStatusCode.BadRequest, swappedRes.StatusCode);

        // User isolation -> 404
        var otherGoogleId = $"other-{Guid.NewGuid():N}";
        await factory.SeedUserAsync(otherGoogleId, $"{otherGoogleId}@example.com", "Other");
        var otherClient = CreateAuthedClient(factory, otherGoogleId, $"{otherGoogleId}@example.com");
        var isoRes = await otherClient.GetAsync($"/api/translations/compare?directJobId={directJobId}&contextJobId={contextJobId}");
        Assert.Equal(HttpStatusCode.NotFound, isoRes.StatusCode);
    }

    [Fact]
    public async Task ExportTranslation_OrdersSegmentsMarksUncompletedAndEnforcesIsolation()
    {
        using var factory = new StoryMemoryTestFactory { EnableTestAuth = true };
        var (novelId, segments, ownerId, googleId, email) = await SeedNovelAsync(factory, new[]
        {
            "First source",
            "Second source",
            "Third source"
        });

        var jobId = Guid.NewGuid();
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<BasiDbContext>();
            db.TranslationJobs.Add(new TranslationJob
            {
                Id = jobId,
                OwnerId = ownerId,
                NovelId = novelId,
                TargetLanguage = "vi",
                Provider = "mock",
                Model = "mock-v1",
                Mode = TranslationMode.ContextAware,
                PromptVersion = "basi-ctx-v1",
                Status = JobStatus.Failed,
                TotalSegments = 3,
                CompletedSegments = 1,
                CreatedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow
            });
            db.TranslatedSegments.AddRange(
                new TranslatedSegment
                {
                    Id = Guid.NewGuid(),
                    JobId = jobId,
                    SegmentId = segments[2].Id,
                    Order = 2,
                    SourceText = segments[2].Content,
                    Status = SegmentStatus.Failed,
                    UpdatedAt = DateTime.UtcNow
                },
                new TranslatedSegment
                {
                    Id = Guid.NewGuid(),
                    JobId = jobId,
                    SegmentId = segments[0].Id,
                    Order = 0,
                    SourceText = segments[0].Content,
                    TranslatedText = "Doan thu nhat.",
                    Status = SegmentStatus.Completed,
                    UpdatedAt = DateTime.UtcNow
                },
                new TranslatedSegment
                {
                    Id = Guid.NewGuid(),
                    JobId = jobId,
                    SegmentId = segments[1].Id,
                    Order = 1,
                    SourceText = segments[1].Content,
                    Status = SegmentStatus.Pending,
                    UpdatedAt = DateTime.UtcNow
                });
            await db.SaveChangesAsync();
        }

        var anonClient = factory.CreateClient();
        anonClient.DefaultRequestHeaders.Add("X-Test-Anonymous", "true");
        var anonRes = await anonClient.GetAsync($"/api/translations/{jobId}/export");
        Assert.Equal(HttpStatusCode.Unauthorized, anonRes.StatusCode);

        var otherGoogleId = $"other-{Guid.NewGuid():N}";
        await factory.SeedUserAsync(otherGoogleId, $"{otherGoogleId}@example.com", "Other");
        var otherClient = CreateAuthedClient(factory, otherGoogleId, $"{otherGoogleId}@example.com");
        var otherRes = await otherClient.GetAsync($"/api/translations/{jobId}/export");
        Assert.Equal(HttpStatusCode.NotFound, otherRes.StatusCode);

        var ownerClient = CreateAuthedClient(factory, googleId, email);
        var exportRes = await ownerClient.GetAsync($"/api/translations/{jobId}/export");
        Assert.Equal(HttpStatusCode.OK, exportRes.StatusCode);
        Assert.Equal("text/plain", exportRes.Content.Headers.ContentType?.MediaType);
        Assert.Equal("attachment", exportRes.Content.Headers.ContentDisposition?.DispositionType);

        var body = await exportRes.Content.ReadAsStringAsync();
        Assert.Equal("Doan thu nhat.\n\n[PENDING #1]\n\n[FAILED #2]", body.Replace("\r\n", "\n"));
    }

    [Fact]
    public async Task ContextPreview_MismatchedJobTargetLanguage_Returns400AndMatchesCaseInsensitively()
    {
        using var factory = new StoryMemoryTestFactory { EnableTestAuth = true };
        var (novelId, segments, ownerId, googleId, email) = await SeedNovelAsync(factory, new[]
        {
            "前段の扉が開いた。",
            "アリアは中へ入った。"
        });

        var enJobId = Guid.NewGuid();
        var viJobId = Guid.NewGuid();
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<BasiDbContext>();
            db.TranslationJobs.AddRange(
                new TranslationJob
                {
                    Id = enJobId,
                    OwnerId = ownerId,
                    NovelId = novelId,
                    TargetLanguage = "en",
                    Provider = "mock",
                    Model = "mock-v1",
                    Mode = TranslationMode.ContextAware,
                    PromptVersion = "basi-ctx-v1",
                    ProcessingDurationMs = 12,
                    Status = JobStatus.Completed,
                    TotalSegments = 2,
                    CompletedSegments = 2,
                    CreatedAt = DateTime.UtcNow,
                    UpdatedAt = DateTime.UtcNow
                },
                new TranslationJob
                {
                    Id = viJobId,
                    OwnerId = ownerId,
                    NovelId = novelId,
                    TargetLanguage = "vi",
                    Provider = "mock",
                    Model = "mock-v1",
                    Mode = TranslationMode.ContextAware,
                    PromptVersion = "basi-ctx-v1",
                    ProcessingDurationMs = 15,
                    Status = JobStatus.Completed,
                    TotalSegments = 2,
                    CompletedSegments = 2,
                    CreatedAt = DateTime.UtcNow,
                    UpdatedAt = DateTime.UtcNow
                });
            db.TranslatedSegments.AddRange(
                new TranslatedSegment
                {
                    Id = Guid.NewGuid(),
                    JobId = enJobId,
                    SegmentId = segments[0].Id,
                    Order = 0,
                    SourceText = segments[0].Content,
                    TranslatedText = "English front door",
                    Status = SegmentStatus.Completed,
                    UpdatedAt = DateTime.UtcNow
                },
                new TranslatedSegment
                {
                    Id = Guid.NewGuid(),
                    JobId = viJobId,
                    SegmentId = segments[0].Id,
                    Order = 0,
                    SourceText = segments[0].Content,
                    TranslatedText = "Cánh cửa phía trước",
                    Status = SegmentStatus.Completed,
                    UpdatedAt = DateTime.UtcNow
                });
            await db.SaveChangesAsync();
        }

        var client = CreateAuthedClient(factory, googleId, email);

        // Mismatched language (vi preview with en jobId) -> 400 BadRequest
        var mismatchRes = await client.GetAsync($"/api/novels/{novelId}/context-preview?targetLanguage=vi&startOrder=1&endOrder=1&jobId={enJobId}");
        Assert.Equal(HttpStatusCode.BadRequest, mismatchRes.StatusCode);

        // Matching language case-insensitive (VI preview with vi jobId) -> 200 OK with vi translation
        var matchRes = await client.GetAsync($"/api/novels/{novelId}/context-preview?targetLanguage=VI&startOrder=1&endOrder=1&jobId={viJobId}");
        Assert.Equal(HttpStatusCode.OK, matchRes.StatusCode);
        using (var doc = JsonDocument.Parse(await matchRes.Content.ReadAsStringAsync()))
        {
            var root = doc.RootElement;
            Assert.True(root.GetProperty("precedingContext")[0].GetProperty("isTranslated").GetBoolean());
            Assert.Contains("[SEG:0] Cánh cửa phía trước", root.GetProperty("userPrompt").GetString()!);
        }

        // Without jobId -> source fallback
        var noJobRes = await client.GetAsync($"/api/novels/{novelId}/context-preview?targetLanguage=vi&startOrder=1&endOrder=1");
        Assert.Equal(HttpStatusCode.OK, noJobRes.StatusCode);
        using (var doc = JsonDocument.Parse(await noJobRes.Content.ReadAsStringAsync()))
        {
            Assert.False(doc.RootElement.GetProperty("precedingContext")[0].GetProperty("isTranslated").GetBoolean());
            Assert.Contains("[CTX-PREV:0]", doc.RootElement.GetProperty("userPrompt").GetString()!);
        }
    }

    [Fact]
    public async Task WorkerDuration_DeadlineTimeoutOnFirstBatch_RecordsPositiveDurationAndRevertsSegments()
    {
        using var factory = new StoryMemoryTestFactory
        {
            EnableTestAuth = true,
            ProviderSelector = (_, _) => new StoryMemoryDelegateProvider(async (req, ct) =>
            {
                await Task.Delay(250, ct);
                return new AiResponse("[SEG:0] Delayed response", 10, 10, 20, req.Model, FinishReason.Stop);
            })
        };

        var (novelId, segments, ownerId, _, _) = await SeedNovelAsync(factory, new[] { "Slow source segment" });
        var jobId = Guid.NewGuid();
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<BasiDbContext>();
            db.TranslationJobs.Add(new TranslationJob
            {
                Id = jobId,
                OwnerId = ownerId,
                NovelId = novelId,
                TargetLanguage = "vi",
                Provider = "mock",
                Model = "mock-v1",
                Mode = TranslationMode.Direct,
                PromptVersion = "direct-v1",
                ProcessingDurationMs = null,
                Status = JobStatus.Queued,
                TotalSegments = 1,
                CompletedSegments = 0,
                CreatedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow
            });
            db.TranslatedSegments.Add(new TranslatedSegment
            {
                Id = Guid.NewGuid(),
                JobId = jobId,
                SegmentId = segments[0].Id,
                Order = 0,
                SourceText = segments[0].Content,
                Status = SegmentStatus.Pending,
                UpdatedAt = DateTime.UtcNow
            });
            await db.SaveChangesAsync();
        }

        var worker = new TranslationQueueWorker(
            factory.Services.GetRequiredService<IServiceScopeFactory>(),
            factory.Services.GetRequiredService<ILogger<TranslationQueueWorker>>(),
            factory.Services.GetRequiredService<IJobCancellationRegistry>());

        TranslationQueueWorker.RunDurationOverrideForTesting = TimeSpan.FromMilliseconds(45);
        try
        {
            Assert.True(await worker.ProcessNextJobAsync(CancellationToken.None));
        }
        finally
        {
            TranslationQueueWorker.RunDurationOverrideForTesting = null;
        }

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<BasiDbContext>();
            var job = await db.TranslationJobs.Include(j => j.TranslatedSegments).AsNoTracking().FirstAsync(j => j.Id == jobId);
            Assert.Equal(JobStatus.Failed, job.Status);
            Assert.NotNull(job.ProcessingDurationMs);
            Assert.True(job.ProcessingDurationMs > 0, $"Expected duration > 0 after deadline timeout, got {job.ProcessingDurationMs}");
            Assert.Equal(SegmentStatus.Pending, job.TranslatedSegments.Single().Status);
        }
    }

    [Fact]
    public async Task WorkerDuration_InvalidApiKeyPauseAndResume_ExcludesWaitTimeAndDoesNotDoubleCount()
    {
        var callCount = 0;
        using var factory = new StoryMemoryTestFactory
        {
            EnableTestAuth = true,
            ProviderSelector = (_, _) => new StoryMemoryDelegateProvider(async (req, ct) =>
            {
                var attempt = Interlocked.Increment(ref callCount);
                await Task.Delay(35, ct);
                if (attempt == 2)
                {
                    throw new AiProviderError(
                        AiErrorCode.InvalidApiKey,
                        "Key revoked before batch 2");
                }

                var segOrder = req.UserPrompt.Contains("[SEG:1]", StringComparison.Ordinal) ? 1 : 0;
                return new AiResponse($"[SEG:{segOrder}] Done {attempt}.", 20, 10, 30, req.Model, FinishReason.Stop);
            })
        };

        // Two 2000-char segments ensure batch size limit (MaxBatchChars = 3000) splits them into 2 separate batches
        var (novelId, segments, ownerId, googleId, email) = await SeedNovelAsync(factory, new[]
        {
            new string('あ', 2000),
            new string('い', 2000)
        });

        var client = CreateAuthedClient(factory, googleId, email);
        var createRes = await SendWithCsrfAsync(factory, client, HttpMethod.Post, "/api/translations", new
        {
            novelId,
            targetLanguage = "vi",
            provider = "openai",
            model = "gpt-4o-mini",
            apiKey = "sk-pause-first",
            mode = "Direct"
        });
        Assert.Equal(HttpStatusCode.Created, createRes.StatusCode);

        Guid jobId;
        using (var doc = JsonDocument.Parse(await createRes.Content.ReadAsStringAsync()))
        {
            jobId = doc.RootElement.GetProperty("id").GetGuid();
        }

        var worker = new TranslationQueueWorker(
            factory.Services.GetRequiredService<IServiceScopeFactory>(),
            factory.Services.GetRequiredService<ILogger<TranslationQueueWorker>>(),
            factory.Services.GetRequiredService<IJobCancellationRegistry>());

        Assert.True(await worker.ProcessNextJobAsync(CancellationToken.None));

        long pausedDurationMs;
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<BasiDbContext>();
            var job = await db.TranslationJobs.Include(j => j.TranslatedSegments).AsNoTracking().FirstAsync(j => j.Id == jobId);
            Assert.Equal(JobStatus.WaitingForApiKey, job.Status);
            Assert.Equal(1, job.CompletedSegments);
            Assert.Equal(SegmentStatus.Pending, job.TranslatedSegments.Single(s => s.Order == 1).Status);
            Assert.NotNull(job.ProcessingDurationMs);
            Assert.True(job.ProcessingDurationMs >= 50, $"Expected >50ms across 2x35ms calls, got {job.ProcessingDurationMs}");
            pausedDurationMs = job.ProcessingDurationMs!.Value;
        }

        // Wait 140ms while paused in WaitingForApiKey; this idle wait MUST NOT be counted
        await Task.Delay(140);
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<BasiDbContext>();
            var idleJob = await db.TranslationJobs.AsNoTracking().FirstAsync(j => j.Id == jobId);
            Assert.Equal(pausedDurationMs, idleJob.ProcessingDurationMs);
        }

        // Re-enter API key and resume job
        var keyRes = await SendWithCsrfAsync(factory, client, HttpMethod.Post, $"/api/translations/{jobId}/api-key", new
        {
            apiKey = "sk-pause-resumed"
        });
        Assert.Equal(HttpStatusCode.OK, keyRes.StatusCode);

        Assert.True(await worker.ProcessNextJobAsync(CancellationToken.None));

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<BasiDbContext>();
            var finalJob = await db.TranslationJobs.AsNoTracking().FirstAsync(j => j.Id == jobId);
            Assert.Equal(JobStatus.Completed, finalJob.Status);
            Assert.NotNull(finalJob.ProcessingDurationMs);
            var addedDelta = finalJob.ProcessingDurationMs!.Value - pausedDurationMs;
            Assert.InRange(addedDelta, 20, 125);
        }
    }

    [Fact]
    public async Task WorkerDuration_InFlightCancel_RecordsDurationOnceAndBlocksLostLeaseWorker()
    {
        // Part A: In-flight cancellation records elapsed active duration cleanly
        var enteredCancelProvider = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using (var factory = new StoryMemoryTestFactory
        {
            EnableTestAuth = true,
            ProviderSelector = (_, _) => new StoryMemoryDelegateProvider(async (req, ct) =>
            {
                enteredCancelProvider.TrySetResult();
                await Task.Delay(5000, ct);
                return new AiResponse("[SEG:0] Never", 1, 1, 2, req.Model, FinishReason.Stop);
            })
        })
        {
            var (novelId, segments, ownerId, googleId, email) = await SeedNovelAsync(factory, new[] { "Cancel target" });
            var jobId = Guid.NewGuid();
            using (var scope = factory.Services.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<BasiDbContext>();
                db.TranslationJobs.Add(new TranslationJob
                {
                    Id = jobId,
                    OwnerId = ownerId,
                    NovelId = novelId,
                    TargetLanguage = "vi",
                    Provider = "mock",
                    Model = "mock-v1",
                    Mode = TranslationMode.Direct,
                    PromptVersion = "direct-v1",
                    ProcessingDurationMs = null,
                    Status = JobStatus.Queued,
                    TotalSegments = 1,
                    CompletedSegments = 0,
                    CreatedAt = DateTime.UtcNow,
                    UpdatedAt = DateTime.UtcNow
                });
                db.TranslatedSegments.Add(new TranslatedSegment
                {
                    Id = Guid.NewGuid(),
                    JobId = jobId,
                    SegmentId = segments[0].Id,
                    Order = 0,
                    SourceText = segments[0].Content,
                    Status = SegmentStatus.Pending,
                    UpdatedAt = DateTime.UtcNow
                });
                await db.SaveChangesAsync();
            }

            var worker = new TranslationQueueWorker(
                factory.Services.GetRequiredService<IServiceScopeFactory>(),
                factory.Services.GetRequiredService<ILogger<TranslationQueueWorker>>(),
                factory.Services.GetRequiredService<IJobCancellationRegistry>());

            var workerTask = worker.ProcessNextJobAsync(CancellationToken.None);
            await enteredCancelProvider.Task;
            await Task.Delay(35);

            var client = CreateAuthedClient(factory, googleId, email);
            var cancelRes = await SendWithCsrfAsync(factory, client, HttpMethod.Post, $"/api/translations/{jobId}/cancel");
            Assert.Equal(HttpStatusCode.OK, cancelRes.StatusCode);
            Assert.True(await workerTask);

            using (var scope = factory.Services.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<BasiDbContext>();
                var job = await db.TranslationJobs.Include(j => j.TranslatedSegments).AsNoTracking().FirstAsync(j => j.Id == jobId);
                Assert.Equal(JobStatus.Cancelled, job.Status);
                Assert.NotNull(job.ProcessingDurationMs);
                Assert.True(job.ProcessingDurationMs > 0, $"Expected positive duration on in-flight cancel, got {job.ProcessingDurationMs}");
                Assert.Equal(SegmentStatus.Pending, job.TranslatedSegments.Single().Status);
            }
        }

        // Part B: Stale/lost-lease worker MUST NOT overwrite status or add ProcessingDurationMs
        var enteredStaleProvider = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseStaleProvider = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using (var factory = new StoryMemoryTestFactory
        {
            EnableTestAuth = true,
            ProviderSelector = (_, _) => new StoryMemoryDelegateProvider(async (req, ct) =>
            {
                enteredStaleProvider.TrySetResult();
                await releaseStaleProvider.Task.WaitAsync(ct);
                throw new AiProviderError(
                    AiErrorCode.InvalidApiKey,
                    "Stale worker key failure");
            })
        })
        {
            var (novelId, segments, ownerId, _, _) = await SeedNovelAsync(factory, new[] { "Lost lease target" });
            var jobId = Guid.NewGuid();
            using (var scope = factory.Services.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<BasiDbContext>();
                db.TranslationJobs.Add(new TranslationJob
                {
                    Id = jobId,
                    OwnerId = ownerId,
                    NovelId = novelId,
                    TargetLanguage = "vi",
                    Provider = "mock",
                    Model = "mock-v1",
                    Mode = TranslationMode.Direct,
                    PromptVersion = "direct-v1",
                    ProcessingDurationMs = 10,
                    Status = JobStatus.Queued,
                    TotalSegments = 1,
                    CompletedSegments = 0,
                    CreatedAt = DateTime.UtcNow,
                    UpdatedAt = DateTime.UtcNow
                });
                db.TranslatedSegments.Add(new TranslatedSegment
                {
                    Id = Guid.NewGuid(),
                    JobId = jobId,
                    SegmentId = segments[0].Id,
                    Order = 0,
                    SourceText = segments[0].Content,
                    Status = SegmentStatus.Pending,
                    UpdatedAt = DateTime.UtcNow
                });
                await db.SaveChangesAsync();
            }

            var worker = new TranslationQueueWorker(
                factory.Services.GetRequiredService<IServiceScopeFactory>(),
                factory.Services.GetRequiredService<ILogger<TranslationQueueWorker>>(),
                factory.Services.GetRequiredService<IJobCancellationRegistry>());

            var staleTask = worker.ProcessNextJobAsync(CancellationToken.None);
            await enteredStaleProvider.Task;

            var stolenLeaseTs = DateTime.UtcNow.AddMinutes(15);
            using (var scope = factory.Services.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<BasiDbContext>();
                var job = await db.TranslationJobs.FirstAsync(j => j.Id == jobId);
                job.UpdatedAt = stolenLeaseTs;
                job.ProcessingDurationMs = 999;
                await db.SaveChangesAsync();
            }

            releaseStaleProvider.TrySetResult();
            await staleTask;

            using (var scope = factory.Services.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<BasiDbContext>();
                var job = await db.TranslationJobs.AsNoTracking().FirstAsync(j => j.Id == jobId);
                Assert.Equal(JobStatus.Processing, job.Status);
                Assert.Equal(999, job.ProcessingDurationMs);
                Assert.Equal(stolenLeaseTs, job.UpdatedAt);
            }
        }
    }

    [Fact]
    public async Task ResumeLegacyPartialJob_PreservesCompletedSegmentsSetsMixedPromptAndKeepsDurationNull()
    {
        var dispatchedPrompts = new List<string>();
        using var factory = new StoryMemoryTestFactory
        {
            EnableTestAuth = true,
            ProviderSelector = (_, _) => new StoryMemoryDelegateProvider((req, _) =>
            {
                dispatchedPrompts.Add(req.UserPrompt);
                return Task.FromResult(new AiResponse("[SEG:1] Seg 1 by BASI-005.", 30, 20, 50, req.Model, FinishReason.Stop));
            })
        };

        var (novelId, segments, ownerId, googleId, email) = await SeedNovelAsync(factory, new[]
        {
            "Legacy seg 0 ja",
            "Pending seg 1 ja"
        });

        var legacyPartialJobId = Guid.NewGuid();
        var directJobId = Guid.NewGuid();
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<BasiDbContext>();
            db.TranslationJobs.AddRange(
                new TranslationJob
                {
                    Id = legacyPartialJobId,
                    OwnerId = ownerId,
                    NovelId = novelId,
                    TargetLanguage = "en",
                    Provider = "mock",
                    Model = "mock-v1",
                    Mode = TranslationMode.ContextAware,
                    PromptVersion = "legacy",
                    ProcessingDurationMs = null,
                    Status = JobStatus.Queued,
                    TotalSegments = 2,
                    CompletedSegments = 1,
                    CreatedAt = DateTime.UtcNow,
                    UpdatedAt = DateTime.UtcNow
                },
                new TranslationJob
                {
                    Id = directJobId,
                    OwnerId = ownerId,
                    NovelId = novelId,
                    TargetLanguage = "en",
                    Provider = "mock",
                    Model = "mock-v1",
                    Mode = TranslationMode.Direct,
                    PromptVersion = "direct-v1",
                    ProcessingDurationMs = 50,
                    Status = JobStatus.Completed,
                    TotalSegments = 2,
                    CompletedSegments = 2,
                    CreatedAt = DateTime.UtcNow.AddMinutes(1),
                    UpdatedAt = DateTime.UtcNow.AddMinutes(1)
                });
            db.TranslatedSegments.AddRange(
                new TranslatedSegment
                {
                    Id = Guid.NewGuid(),
                    JobId = legacyPartialJobId,
                    SegmentId = segments[0].Id,
                    Order = 0,
                    SourceText = segments[0].Content,
                    TranslatedText = "Legacy seg 0 untouched.",
                    Status = SegmentStatus.Completed,
                    UpdatedAt = DateTime.UtcNow
                },
                new TranslatedSegment
                {
                    Id = Guid.NewGuid(),
                    JobId = legacyPartialJobId,
                    SegmentId = segments[1].Id,
                    Order = 1,
                    SourceText = segments[1].Content,
                    Status = SegmentStatus.Pending,
                    UpdatedAt = DateTime.UtcNow
                },
                new TranslatedSegment
                {
                    Id = Guid.NewGuid(),
                    JobId = directJobId,
                    SegmentId = segments[0].Id,
                    Order = 0,
                    SourceText = segments[0].Content,
                    TranslatedText = "Direct seg 0.",
                    Status = SegmentStatus.Completed,
                    UpdatedAt = DateTime.UtcNow
                },
                new TranslatedSegment
                {
                    Id = Guid.NewGuid(),
                    JobId = directJobId,
                    SegmentId = segments[1].Id,
                    Order = 1,
                    SourceText = segments[1].Content,
                    TranslatedText = "Direct seg 1.",
                    Status = SegmentStatus.Completed,
                    UpdatedAt = DateTime.UtcNow
                });
            await db.SaveChangesAsync();
        }

        var worker = new TranslationQueueWorker(
            factory.Services.GetRequiredService<IServiceScopeFactory>(),
            factory.Services.GetRequiredService<ILogger<TranslationQueueWorker>>(),
            factory.Services.GetRequiredService<IJobCancellationRegistry>());

        Assert.True(await worker.ProcessNextJobAsync(CancellationToken.None));

        Assert.Single(dispatchedPrompts);
        Assert.Contains("[SEG:0] Legacy seg 0 untouched.", dispatchedPrompts[0]);
        Assert.Contains("--- SEGMENTS TO TRANSLATE ---", dispatchedPrompts[0]);

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<BasiDbContext>();
            var mixedJob = await db.TranslationJobs.Include(j => j.TranslatedSegments).AsNoTracking().FirstAsync(j => j.Id == legacyPartialJobId);
            Assert.Equal(JobStatus.Completed, mixedJob.Status);
            Assert.Equal("mixed", mixedJob.PromptVersion);
            Assert.Null(mixedJob.ProcessingDurationMs);
            Assert.Equal("Legacy seg 0 untouched.", mixedJob.TranslatedSegments.Single(s => s.Order == 0).TranslatedText);
            Assert.Equal("Seg 1 by BASI-005.", mixedJob.TranslatedSegments.Single(s => s.Order == 1).TranslatedText);
        }

        // Comparison API MUST return null duration & null delta when one job has unmeasured/mixed duration
        var client = CreateAuthedClient(factory, googleId, email);
        var cmpRes = await client.GetAsync($"/api/translations/compare?directJobId={directJobId}&contextJobId={legacyPartialJobId}");
        Assert.Equal(HttpStatusCode.OK, cmpRes.StatusCode);
        using (var doc = JsonDocument.Parse(await cmpRes.Content.ReadAsStringAsync()))
        {
            var root = doc.RootElement;
            Assert.Equal("mixed", root.GetProperty("contextAwareJob").GetProperty("promptVersion").GetString());
            Assert.Equal(JsonValueKind.Null, root.GetProperty("contextAwareJob").GetProperty("processingDurationMs").ValueKind);
            Assert.Equal(JsonValueKind.Null, root.GetProperty("deltas").GetProperty("processingDurationMsDelta").ValueKind);
        }
    }

    [Fact]
    public async Task ResumeLegacyUnstartedJob_UpgradesPromptAndMeasuresDuration()
    {
        using var factory = new StoryMemoryTestFactory
        {
            EnableTestAuth = true,
            ProviderSelector = (_, _) => new StoryMemoryDelegateProvider(async (req, ct) =>
            {
                await Task.Delay(15, ct);
                return new AiResponse("[SEG:0] Translated cleanly.", 20, 10, 30, req.Model, FinishReason.Stop);
            })
        };

        var (novelId, segments, ownerId, _, _) = await SeedNovelAsync(factory, new[] { "Unstarted legacy seg" });
        var jobId = Guid.NewGuid();
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<BasiDbContext>();
            db.TranslationJobs.Add(new TranslationJob
            {
                Id = jobId,
                OwnerId = ownerId,
                NovelId = novelId,
                TargetLanguage = "en",
                Provider = "mock",
                Model = "mock-v1",
                Mode = TranslationMode.ContextAware,
                PromptVersion = "legacy",
                ProcessingDurationMs = null,
                Status = JobStatus.Queued,
                TotalSegments = 1,
                CompletedSegments = 0,
                CreatedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow
            });
            db.TranslatedSegments.Add(new TranslatedSegment
            {
                Id = Guid.NewGuid(),
                JobId = jobId,
                SegmentId = segments[0].Id,
                Order = 0,
                SourceText = segments[0].Content,
                Status = SegmentStatus.Pending,
                UpdatedAt = DateTime.UtcNow
            });
            await db.SaveChangesAsync();
        }

        var worker = new TranslationQueueWorker(
            factory.Services.GetRequiredService<IServiceScopeFactory>(),
            factory.Services.GetRequiredService<ILogger<TranslationQueueWorker>>(),
            factory.Services.GetRequiredService<IJobCancellationRegistry>());

        Assert.True(await worker.ProcessNextJobAsync(CancellationToken.None));

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<BasiDbContext>();
            var job = await db.TranslationJobs.AsNoTracking().FirstAsync(j => j.Id == jobId);
            Assert.Equal(JobStatus.Completed, job.Status);
            Assert.Equal("basi-ctx-v1", job.PromptVersion);
            Assert.NotNull(job.ProcessingDurationMs);
            Assert.True(job.ProcessingDurationMs >= 10);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task WorkerDuration_LostLeaseReclaimThenCancel_FencesStaleCleanupAndRecordsCurrentOnce(bool staleReturnsFirst)
    {
        var callSeq = 0;
        var enteredA = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var enteredB = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gateA = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gateB = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        using var factory = new StoryMemoryTestFactory
        {
            EnableTestAuth = true,
            ProviderSelector = (_, _) => new StoryMemoryDelegateProvider(async (req, ct) =>
            {
                var seq = Interlocked.Increment(ref callSeq);
                if (seq == 1)
                {
                    enteredA.TrySetResult();
                    await gateA.Task.WaitAsync(TimeSpan.FromSeconds(10));
                    ct.ThrowIfCancellationRequested();
                    return new AiResponse("[SEG:0] Stale A", 10, 10, 20, req.Model, FinishReason.Stop);
                }

                enteredB.TrySetResult();
                await gateB.Task.WaitAsync(TimeSpan.FromSeconds(10));
                ct.ThrowIfCancellationRequested();
                return new AiResponse("[SEG:0] Current B", 10, 10, 20, req.Model, FinishReason.Stop);
            })
        };

        var (novelId, segments, ownerId, googleId, email) = await SeedNovelAsync(factory, new[] { "Lost lease cancel race target" });
        var jobId = Guid.NewGuid();
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<BasiDbContext>();
            db.TranslationJobs.Add(new TranslationJob
            {
                Id = jobId,
                OwnerId = ownerId,
                NovelId = novelId,
                TargetLanguage = "vi",
                Provider = "mock",
                Model = "mock-v1",
                Mode = TranslationMode.Direct,
                PromptVersion = "direct-v1",
                ProcessingDurationMs = 100,
                Status = JobStatus.Queued,
                TotalSegments = 1,
                CompletedSegments = 0,
                CreatedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow
            });
            db.TranslatedSegments.Add(new TranslatedSegment
            {
                Id = Guid.NewGuid(),
                JobId = jobId,
                SegmentId = segments[0].Id,
                Order = 0,
                SourceText = segments[0].Content,
                Status = SegmentStatus.Pending,
                UpdatedAt = DateTime.UtcNow
            });
            await db.SaveChangesAsync();
        }

        // Separate cancellation registries simulate independent worker nodes / reclaim race (B005-02)
        var regA = new Basi.Api.Services.JobCancellationRegistry();
        var regB = factory.Services.GetRequiredService<IJobCancellationRegistry>();
        var workerA = new TranslationQueueWorker(
            factory.Services.GetRequiredService<IServiceScopeFactory>(),
            factory.Services.GetRequiredService<ILogger<TranslationQueueWorker>>(),
            regA,
            "worker-A");
        var workerB = new TranslationQueueWorker(
            factory.Services.GetRequiredService<IServiceScopeFactory>(),
            factory.Services.GetRequiredService<ILogger<TranslationQueueWorker>>(),
            regB,
            "worker-B");

        var taskA = workerA.ProcessNextJobAsync(CancellationToken.None);
        await enteredA.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Guid claimA;
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<BasiDbContext>();
            var job = await db.TranslationJobs.FirstAsync(j => j.Id == jobId);
            Assert.NotNull(job.ActiveClaimId);
            claimA = job.ActiveClaimId!.Value;
            job.UpdatedAt = DateTime.UtcNow.AddMinutes(-6);
            await db.SaveChangesAsync();
        }

        var taskB = workerB.ProcessNextJobAsync(CancellationToken.None);
        await enteredB.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Guid claimB;
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<BasiDbContext>();
            var job = await db.TranslationJobs.AsNoTracking().FirstAsync(j => j.Id == jobId);
            Assert.NotNull(job.ActiveClaimId);
            Assert.NotEqual(claimA, job.ActiveClaimId);
            claimB = job.ActiveClaimId!.Value;
        }

        // Ensure current worker B accumulates measurable elapsed duration prior to cancellation
        await Task.Delay(35);

        var client = CreateAuthedClient(factory, googleId, email);
        var cancelRes = await SendWithCsrfAsync(factory, client, HttpMethod.Post, $"/api/translations/{jobId}/cancel");
        Assert.Equal(HttpStatusCode.OK, cancelRes.StatusCode);
        regA.TryCancelJob(jobId);

        if (staleReturnsFirst)
        {
            gateA.TrySetResult();
            Assert.True(await taskA);

            using (var scope = factory.Services.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<BasiDbContext>();
                var midJob = await db.TranslationJobs.Include(j => j.TranslatedSegments).AsNoTracking().FirstAsync(j => j.Id == jobId);
                Assert.Equal(JobStatus.Cancelled, midJob.Status);
                Assert.Equal(100, midJob.ProcessingDurationMs);
                Assert.Equal(claimB, midJob.ActiveClaimId);
                Assert.Equal(SegmentStatus.Translating, midJob.TranslatedSegments.Single().Status);
            }

            gateB.TrySetResult();
            Assert.True(await taskB);

            using (var scope = factory.Services.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<BasiDbContext>();
                var finalJob = await db.TranslationJobs.Include(j => j.TranslatedSegments).AsNoTracking().FirstAsync(j => j.Id == jobId);
                Assert.Equal(JobStatus.Cancelled, finalJob.Status);
                Assert.True(finalJob.ProcessingDurationMs > 100, $"Expected current worker duration to be recorded after stale exit, got {finalJob.ProcessingDurationMs}");
                Assert.Null(finalJob.ActiveClaimId);
                Assert.Equal(SegmentStatus.Pending, finalJob.TranslatedSegments.Single().Status);
            }
        }
        else
        {
            gateB.TrySetResult();
            Assert.True(await taskB);

            long durationAfterB;
            using (var scope = factory.Services.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<BasiDbContext>();
                var midJob = await db.TranslationJobs.Include(j => j.TranslatedSegments).AsNoTracking().FirstAsync(j => j.Id == jobId);
                Assert.Equal(JobStatus.Cancelled, midJob.Status);
                Assert.True(midJob.ProcessingDurationMs > 100, $"Expected current worker duration to be recorded, got {midJob.ProcessingDurationMs}");
                Assert.Null(midJob.ActiveClaimId);
                Assert.Equal(SegmentStatus.Pending, midJob.TranslatedSegments.Single().Status);
                durationAfterB = midJob.ProcessingDurationMs!.Value;
            }

            gateA.TrySetResult();
            Assert.True(await taskA);

            using (var scope = factory.Services.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<BasiDbContext>();
                var finalJob = await db.TranslationJobs.Include(j => j.TranslatedSegments).AsNoTracking().FirstAsync(j => j.Id == jobId);
                Assert.Equal(JobStatus.Cancelled, finalJob.Status);
                Assert.Equal(durationAfterB, finalJob.ProcessingDurationMs);
                Assert.Null(finalJob.ActiveClaimId);
                Assert.Equal(SegmentStatus.Pending, finalJob.TranslatedSegments.Single().Status);
            }
        }
    }
}
