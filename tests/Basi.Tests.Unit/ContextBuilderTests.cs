using Basi.Core.Models;
using Basi.Module.StoryMemory.Services;
using Basi.Module.Translation.Providers;
using Basi.Module.Translation.Services;
using Xunit;

namespace Basi.Tests.Unit;

public class ContextBuilderTests
{
    [Theory]
    [InlineData(null, true, TranslationMode.ContextAware)]
    [InlineData("", true, TranslationMode.ContextAware)]
    [InlineData("   ", true, TranslationMode.ContextAware)]
    [InlineData("ContextAware", true, TranslationMode.ContextAware)]
    [InlineData("contextaware", true, TranslationMode.ContextAware)]
    [InlineData("Direct", true, TranslationMode.Direct)]
    [InlineData("direct", true, TranslationMode.Direct)]
    [InlineData("0", false, TranslationMode.ContextAware)]
    [InlineData("1", false, TranslationMode.ContextAware)]
    [InlineData("invalid", false, TranslationMode.ContextAware)]
    public void TryParseTranslationMode_ValidatesExplicitAndRejectsNumericOrUnknown(
        string? raw,
        bool expectedOk,
        TranslationMode expectedMode)
    {
        var ok = StoryEntityNormalizer.TryParseTranslationMode(raw, out var mode);
        Assert.Equal(expectedOk, ok);
        if (expectedOk)
        {
            Assert.Equal(expectedMode, mode);
        }
    }

    [Fact]
    public void Build_DirectMode_ExcludesAllNeighborAndStoryMemoryContext()
    {
        var builder = new TranslationContextBuilder(new StoryMemorySelector());
        var novelId = Guid.NewGuid();
        var window = new[]
        {
            new ContextWindowSegment(0, "アリアは学校へ行った。", "Aria went to school.", true),
            new ContextWindowSegment(1, "そこで黒剣を見つけた。", null, false),
            new ContextWindowSegment(2, "剣は青く光っていた。", null, false)
        };
        var entities = new[]
        {
            new StoryEntity
            {
                Id = Guid.NewGuid(),
                NovelId = novelId,
                TargetLanguage = "en",
                SourceTerm = "アリア",
                TranslatedTerm = "Aria",
                Category = StoryEntityCategory.Character,
                Origin = StoryEntityOrigin.Manual,
                Status = FactStatus.Confirmed
            }
        };

        var built = builder.Build(new ContextBuildRequest(
            TranslationMode.Direct,
            window,
            new[] { 1 },
            entities,
            Array.Empty<SceneFact>(),
            Array.Empty<SpeechObservation>()));

        Assert.Equal(TranslationMode.Direct, built.Mode);
        Assert.Equal(TranslationContextBuilder.DirectPromptVersion, built.PromptVersion);
        Assert.Empty(built.PrecedingContext);
        Assert.Empty(built.FollowingContext);
        Assert.Empty(built.GlossaryTerms);
        Assert.Empty(built.SceneFacts);
        Assert.Empty(built.SpeechObservations);
        Assert.Equal(0, built.PrecedingChars);
        Assert.Equal(0, built.FollowingChars);
        Assert.Equal(0, built.StoryMemoryChars);
        Assert.Equal(0, built.StoryMemoryItemCount);
    }

    [Fact]
    public void Build_ContextAware_CollectsBoundedPrecedingFollowingAndEligibleMemory()
    {
        var builder = new TranslationContextBuilder(new StoryMemorySelector());
        var novelId = Guid.NewGuid();
        var seg0Id = Guid.NewGuid();

        var window = new[]
        {
            new ContextWindowSegment(0, "Zero source", "Zero translated", true),
            new ContextWindowSegment(1, "One source (untranslated)", null, false),
            new ContextWindowSegment(2, "アリアは王都へ向かう。", null, false),
            new ContextWindowSegment(3, "王都の門が閉まっていた。", null, false),
            new ContextWindowSegment(4, "夜は冷え込んでいた。", null, false),
            new ContextWindowSegment(5, "Extra lookahead outside bound", null, false)
        };

        var entities = new[]
        {
            new StoryEntity
            {
                Id = Guid.NewGuid(),
                NovelId = novelId,
                TargetLanguage = "en",
                SourceTerm = "アリア",
                NormalizedSourceTerm = StoryEntityNormalizer.NormalizeKey("アリア"),
                TranslatedTerm = "Aria",
                Category = StoryEntityCategory.Character,
                Origin = StoryEntityOrigin.Manual,
                Status = FactStatus.Confirmed
            },
            new StoryEntity
            {
                Id = Guid.NewGuid(),
                NovelId = novelId,
                TargetLanguage = "en",
                SourceTerm = "王都",
                NormalizedSourceTerm = StoryEntityNormalizer.NormalizeKey("王都"),
                TranslatedTerm = "WrongCapital",
                Category = StoryEntityCategory.Location,
                Origin = StoryEntityOrigin.AiExtracted,
                Status = FactStatus.Conflicted,
                EvidenceSegmentId = seg0Id
            }
        };

        var facts = new[]
        {
            new SceneFact
            {
                Id = Guid.NewGuid(),
                NovelId = novelId,
                TargetLanguage = "en",
                FactKey = "capital_gate",
                NormalizedFactKey = StoryEntityNormalizer.NormalizeKey("capital_gate"),
                FactType = SceneFactType.Setting,
                Summary = "Capital gate closes at dusk",
                Origin = StoryEntityOrigin.Manual,
                Status = FactStatus.Confirmed,
                EvidenceSegmentOrder = 2
            }
        };

        var speech = new[]
        {
            new SpeechObservation
            {
                Id = Guid.NewGuid(),
                NovelId = novelId,
                TargetLanguage = "en",
                SpeakerName = "アリア",
                NormalizedSpeakerName = StoryEntityNormalizer.NormalizeKey("アリア"),
                SpeechRegister = "Polite",
                PronounStyle = "she/her",
                Observation = "Speaks formally near the gate",
                Origin = StoryEntityOrigin.Manual,
                Status = FactStatus.Confirmed
            }
        };

        var built = builder.Build(new ContextBuildRequest(
            TranslationMode.ContextAware,
            window,
            new[] { 2 },
            entities,
            facts,
            speech,
            MaxPrecedingSegments: 2,
            MaxPrecedingChars: 500,
            MaxFollowingSegments: 2,
            MaxFollowingChars: 500));

        Assert.Equal(TranslationContextBuilder.ContextAwarePromptVersion, built.PromptVersion);
        Assert.Equal(2, built.PrecedingContext.Count);
        Assert.Equal(0, built.PrecedingContext[0].Order);
        Assert.True(built.PrecedingContext[0].HasTranslation);
        Assert.Equal("Zero translated", built.PrecedingContext[0].TranslatedText);

        Assert.Equal(1, built.PrecedingContext[1].Order);
        Assert.False(built.PrecedingContext[1].HasTranslation);
        Assert.Null(built.PrecedingContext[1].TranslatedText);

        Assert.Equal(2, built.FollowingContext.Count);
        Assert.Equal(new[] { 3, 4 }, built.FollowingContext.Select(f => f.Order).ToArray());

        // Only confirmed Manual "アリア" should be selected; Conflicted "王都" must stay excluded
        Assert.Single(built.GlossaryTerms);
        Assert.Equal("Aria", built.GlossaryTerms[0].TranslatedTerm);
        Assert.Single(built.SceneFacts);
        Assert.Single(built.SpeechObservations);
        Assert.True(built.PrecedingChars > 0);
        Assert.True(built.FollowingChars > 0);
        Assert.True(built.StoryMemoryChars > 0);
        Assert.Equal(3, built.StoryMemoryItemCount);
    }

    [Fact]
    public void BuildPrompt_SeparatesReadOnlyNeighborContextFromTargetSegments()
    {
        var promptBuilder = new TranslationPromptBuilder();
        var prompt = promptBuilder.BuildPrompt(
            "ja",
            "en",
            new[] { new SegmentItem(2, "Target line") },
            new[]
            {
                new ContextSegmentItem(0, "Prev 0 src", "Prev 0 trans", IsSourceOnlyContext: false),
                new ContextSegmentItem(1, "Prev 1 src", "", IsSourceOnlyContext: true)
            },
            followingContext: new[] { new FollowingContextItem(3, "Next 3 src") });

        Assert.Contains("read-only reference", prompt.SystemPrompt, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("--- RECENT CONTEXT (FOR CONTINUITY ONLY — DO NOT TRANSLATE AGAIN) ---", prompt.UserPrompt);
        Assert.Contains("[SEG:0] Prev 0 trans", prompt.UserPrompt);
        Assert.Contains("[CTX-PREV:1] Prev 1 src", prompt.UserPrompt);
        Assert.Contains("--- FOLLOWING CONTEXT (LOOKAHEAD READ-ONLY REFERENCE — DO NOT TRANSLATE) ---", prompt.UserPrompt);
        Assert.Contains("[CTX-NEXT:3] Next 3 src", prompt.UserPrompt);
        Assert.Contains("--- SEGMENTS TO TRANSLATE ---\n[SEG:2] Target line", prompt.UserPrompt.Replace("\r\n", "\n"));

        var targetIdx = prompt.UserPrompt.IndexOf("--- SEGMENTS TO TRANSLATE ---", StringComparison.Ordinal);
        var nextIdx = prompt.UserPrompt.IndexOf("--- FOLLOWING CONTEXT", StringComparison.Ordinal);
        var prevIdx = prompt.UserPrompt.IndexOf("--- RECENT CONTEXT", StringComparison.Ordinal);
        Assert.True(prevIdx < nextIdx && nextIdx < targetIdx);
    }

    [Fact]
    public async Task MockAiProvider_IgnoresReadOnlyContextAndTranslatesOnlyTargetSegments()
    {
        var promptBuilder = new TranslationPromptBuilder();
        var prompt = promptBuilder.BuildPrompt(
            "ja",
            "en",
            new[] { new SegmentItem(2, "Target line two") },
            new[] { new ContextSegmentItem(1, "Prior source", "", IsSourceOnlyContext: true) },
            followingContext: new[] { new FollowingContextItem(3, "Future source") });

        var mock = new MockAiProvider();
        var response = await mock.CompleteAsync(new AiRequest("mock-v1", prompt.SystemPrompt, prompt.UserPrompt));
        var parsed = promptBuilder.ParseResponse(response.Content, new[] { 2 });

        Assert.Single(parsed);
        Assert.DoesNotContain("[CTX-PREV:1]", response.Content);
        Assert.DoesNotContain("[CTX-NEXT:3]", response.Content);
        Assert.Contains("Target line two", parsed[2]);
    }
}
