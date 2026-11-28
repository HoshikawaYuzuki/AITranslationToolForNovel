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
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Basi.Tests.Integration;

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
}
