using Basi.Core.Models;

namespace Basi.Module.StoryMemory.Services;

public sealed record ContextBuildRequest(
    TranslationMode Mode,
    IReadOnlyList<ContextWindowSegment> WindowSegments,
    IReadOnlyList<int> TargetOrders,
    IReadOnlyList<StoryEntity> Entities,
    IReadOnlyList<SceneFact> SceneFacts,
    IReadOnlyList<SpeechObservation> SpeechObservations,
    int MaxPrecedingSegments = TranslationContextBuilder.DefaultMaxPrecedingSegments,
    int MaxPrecedingChars = TranslationContextBuilder.DefaultMaxPrecedingChars,
    int MaxFollowingSegments = TranslationContextBuilder.DefaultMaxFollowingSegments,
    int MaxFollowingChars = TranslationContextBuilder.DefaultMaxFollowingChars);

public sealed record BuiltTranslationContext(
    TranslationMode Mode,
    string PromptVersion,
    IReadOnlyList<ContextSegmentSnapshot> PrecedingContext,
    IReadOnlyList<FollowingContextItem> FollowingContext,
    IReadOnlyList<GlossaryContextItem> GlossaryTerms,
    IReadOnlyList<SceneFactContextItem> SceneFacts,
    IReadOnlyList<SpeechObservationContextItem> SpeechObservations,
    int PrecedingChars,
    int FollowingChars,
    int StoryMemoryChars,
    int StoryMemoryItemCount);

public interface ITranslationContextBuilder
{
    BuiltTranslationContext Build(ContextBuildRequest request);
}

/// <summary>
/// Builds bounded, context-aware translation payloads combining neighboring segments (preceding + lookahead)
/// and relevant Story Memory Lite entries, or produces an empty baseline context for Direct mode.
/// </summary>
public sealed class TranslationContextBuilder : ITranslationContextBuilder
{
    public const string ContextAwarePromptVersion = "basi-ctx-v1";
    public const string DirectPromptVersion = "direct-v1";
    public const int DefaultMaxPrecedingSegments = 3;
    public const int DefaultMaxPrecedingChars = 1500;
    public const int DefaultMaxFollowingSegments = 2;
    public const int DefaultMaxFollowingChars = 800;

    private readonly IStoryMemorySelector _selector;

    public TranslationContextBuilder(IStoryMemorySelector selector)
    {
        _selector = selector ?? throw new ArgumentNullException(nameof(selector));
    }

    public static string GetPromptVersion(TranslationMode mode) =>
        mode == TranslationMode.Direct ? DirectPromptVersion : ContextAwarePromptVersion;

    public BuiltTranslationContext Build(ContextBuildRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);

        var promptVersion = GetPromptVersion(request.Mode);
        if (request.Mode == TranslationMode.Direct || request.TargetOrders.Count == 0)
        {
            return new BuiltTranslationContext(
                request.Mode,
                promptVersion,
                Array.Empty<ContextSegmentSnapshot>(),
                Array.Empty<FollowingContextItem>(),
                Array.Empty<GlossaryContextItem>(),
                Array.Empty<SceneFactContextItem>(),
                Array.Empty<SpeechObservationContextItem>(),
                0,
                0,
                0,
                0);
        }

        var minTargetOrder = request.TargetOrders.Min();
        var maxTargetOrder = request.TargetOrders.Max();
        var targetOrderSet = request.TargetOrders.ToHashSet();

        var ordered = (request.WindowSegments ?? Array.Empty<ContextWindowSegment>())
            .OrderBy(s => s.Order)
            .ToList();

        var targetSourceTexts = ordered
            .Where(s => targetOrderSet.Contains(s.Order))
            .Select(s => s.SourceText)
            .ToList();

        // Preceding context: closest segments before minTargetOrder (translated text preferred, source fallback)
        var preceding = new List<ContextSegmentSnapshot>();
        var precedingChars = 0;
        if (request.MaxPrecedingSegments > 0 && request.MaxPrecedingChars > 0)
        {
            foreach (var seg in ordered.Where(s => s.Order < minTargetOrder).OrderByDescending(s => s.Order))
            {
                if (preceding.Count >= request.MaxPrecedingSegments) break;

                var hasTranslation = seg.IsCompleted && !string.IsNullOrWhiteSpace(seg.TranslatedText);
                var len = hasTranslation ? seg.TranslatedText!.Length : seg.SourceText.Length;
                if (len == 0) continue;
                if (precedingChars > 0 && precedingChars + len > request.MaxPrecedingChars) break;
                if (precedingChars == 0 && len > request.MaxPrecedingChars) continue;

                preceding.Add(new ContextSegmentSnapshot(
                    seg.Order,
                    seg.SourceText,
                    hasTranslation ? seg.TranslatedText : null,
                    hasTranslation));
                precedingChars += len;
            }
            preceding.Reverse();
        }

        // Following context: closest source segments after maxTargetOrder (lookahead reference only)
        var following = new List<FollowingContextItem>();
        var followingChars = 0;
        if (request.MaxFollowingSegments > 0 && request.MaxFollowingChars > 0)
        {
            foreach (var seg in ordered.Where(s => s.Order > maxTargetOrder))
            {
                if (following.Count >= request.MaxFollowingSegments) break;

                var len = seg.SourceText.Length;
                if (len == 0) continue;
                if (followingChars > 0 && followingChars + len > request.MaxFollowingChars) break;
                if (followingChars == 0 && len > request.MaxFollowingChars) continue;

                following.Add(new FollowingContextItem(seg.Order, seg.SourceText));
                followingChars += len;
            }
        }

        var neighborSourceTexts = preceding.Select(p => p.SourceText)
            .Concat(following.Select(f => f.SourceText))
            .ToList();
        var combinedSceneCorpus = targetSourceTexts.Concat(neighborSourceTexts).ToList();

        var glossaryTerms = _selector.SelectForBatch(
            request.Entities,
            targetSourceTexts,
            neighborSourceTexts);
        var sceneFacts = _selector.SelectSceneFactsForBatch(
            request.SceneFacts,
            request.TargetOrders,
            combinedSceneCorpus);
        var speechObservations = _selector.SelectSpeechObservationsForBatch(
            request.SpeechObservations,
            targetSourceTexts,
            glossaryTerms);

        var storyChars = glossaryTerms.Sum(StoryMemorySelector.EstimatePromptLineLength)
            + sceneFacts.Sum(StoryMemorySelector.EstimateSceneFactLineLength)
            + speechObservations.Sum(StoryMemorySelector.EstimateSpeechObservationLineLength);
        var storyCount = glossaryTerms.Count + sceneFacts.Count + speechObservations.Count;

        return new BuiltTranslationContext(
            request.Mode,
            promptVersion,
            preceding,
            following,
            glossaryTerms,
            sceneFacts,
            speechObservations,
            precedingChars,
            followingChars,
            storyChars,
            storyCount);
    }
}
