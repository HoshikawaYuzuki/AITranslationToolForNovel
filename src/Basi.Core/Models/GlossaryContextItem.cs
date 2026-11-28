namespace Basi.Core.Models;

/// <summary>
/// Lightweight projections passed from StoryMemory/Api to Translation prompt builders without cross-module coupling.
/// </summary>
public sealed record GlossaryContextItem(
    string SourceTerm,
    string TranslatedTerm,
    string Category,
    IReadOnlyList<string> Aliases,
    string? Description);

public sealed record SceneFactContextItem(
    string FactKey,
    string FactType,
    string Summary,
    string Status);

public sealed record SpeechObservationContextItem(
    string SpeakerName,
    string? AddresseeName,
    string SpeechRegister,
    string? PronounStyle,
    string Observation,
    string Status);

public sealed record FollowingContextItem(
    int Order,
    string SourceText);

public sealed record ContextWindowSegment(
    int Order,
    string SourceText,
    string? TranslatedText,
    bool IsCompleted);

public sealed record ContextSegmentSnapshot(
    int Order,
    string SourceText,
    string? TranslatedText,
    bool HasTranslation);
