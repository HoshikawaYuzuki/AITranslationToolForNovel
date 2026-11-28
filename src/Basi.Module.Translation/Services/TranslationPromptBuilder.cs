using System.Text;
using System.Text.RegularExpressions;
using Basi.Core.Models;

namespace Basi.Module.Translation.Services;

public record SegmentItem(int Order, string SourceText);
public record ContextSegmentItem(int Order, string SourceText, string TranslatedText, bool IsSourceOnlyContext = false);
public record TranslationPrompt(string SystemPrompt, string UserPrompt);

public interface ITranslationPromptBuilder
{
    TranslationPrompt BuildPrompt(
        string sourceLanguage,
        string targetLanguage,
        IReadOnlyList<SegmentItem> segmentsToTranslate,
        IReadOnlyList<ContextSegmentItem>? contextHistory = null,
        IReadOnlyList<GlossaryContextItem>? glossaryTerms = null,
        IReadOnlyList<SceneFactContextItem>? sceneFacts = null,
        IReadOnlyList<SpeechObservationContextItem>? speechObservations = null,
        IReadOnlyList<FollowingContextItem>? followingContext = null);

    IReadOnlyDictionary<int, string> ParseResponse(string content, IEnumerable<int> expectedOrders);
}

public sealed partial class TranslationPromptBuilder : ITranslationPromptBuilder
{
    public TranslationPrompt BuildPrompt(
        string sourceLanguage,
        string targetLanguage,
        IReadOnlyList<SegmentItem> segmentsToTranslate,
        IReadOnlyList<ContextSegmentItem>? contextHistory = null,
        IReadOnlyList<GlossaryContextItem>? glossaryTerms = null,
        IReadOnlyList<SceneFactContextItem>? sceneFacts = null,
        IReadOnlyList<SpeechObservationContextItem>? speechObservations = null,
        IReadOnlyList<FollowingContextItem>? followingContext = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceLanguage);
        ArgumentException.ThrowIfNullOrWhiteSpace(targetLanguage);
        ArgumentNullException.ThrowIfNull(segmentsToTranslate);

        var systemPrompt =
            $"You are an expert literary and novel translator specializing in fiction and creative writing. " +
            $"Translate the following novel text from {sourceLanguage} into {targetLanguage}.\n\n" +
            $"Translation Guidelines:\n" +
            $"- Provide natural, fluent, and evocative phrasing suitable for literature and web novels.\n" +
            $"- Preserve each character's unique voice, honorific nuances, and distinct speech mannerisms.\n" +
            $"- Maintain consistent terminology and character relationships throughout.\n" +
            $"- Retain exact segment boundaries without merging or omitting segments.\n" +
            $"- Any segments under RECENT CONTEXT or FOLLOWING CONTEXT are read-only reference; translate and output [SEG:X] tags ONLY for segments listed under SEGMENTS TO TRANSLATE.\n" +
            $"- Output format: strictly output each translated segment starting with its exact identifier tag, e.g. [SEG:0] Translated paragraph...\n" +
            $"- Do NOT include any conversational filler, notes, greetings, or explanations outside the [SEG:X] blocks.";

        var sb = new StringBuilder();

        // Include curated/extracted glossary terms before target segments so terminology stays consistent
        if (glossaryTerms != null && glossaryTerms.Count > 0)
        {
            var glossaryLines = new List<string>();
            foreach (var term in glossaryTerms)
            {
                var src = SanitizeGlossaryField(term.SourceTerm);
                var tgt = SanitizeGlossaryField(term.TranslatedTerm);
                if (string.IsNullOrWhiteSpace(src) || string.IsNullOrWhiteSpace(tgt)) continue;

                var line = new StringBuilder();
                line.Append($"- {src} -> {tgt}");
                var cat = SanitizeGlossaryField(term.Category);
                if (!string.IsNullOrWhiteSpace(cat)) line.Append($" [{cat}]");
                if (term.Aliases is { Count: > 0 })
                {
                    var cleanAliases = term.Aliases
                        .Select(SanitizeGlossaryField)
                        .Where(a => !string.IsNullOrWhiteSpace(a))
                        .ToList();
                    if (cleanAliases.Count > 0)
                    {
                        line.Append($" (Aliases: {string.Join(", ", cleanAliases)})");
                    }
                }
                if (!string.IsNullOrWhiteSpace(term.Description))
                {
                    line.Append($" | Note: {SanitizeGlossaryField(term.Description)}");
                }
                glossaryLines.Add(line.ToString());
            }

            if (glossaryLines.Count > 0)
            {
                sb.AppendLine("--- STORY MEMORY & GLOSSARY (USE THESE CANONICAL TRANSLATIONS CONSISTENTLY) ---");
                foreach (var gLine in glossaryLines)
                {
                    sb.AppendLine(gLine);
                }
                sb.AppendLine();
            }
        }

        if (sceneFacts != null && sceneFacts.Count > 0)
        {
            var factLines = new List<string>();
            foreach (var fact in sceneFacts)
            {
                var key = SanitizeGlossaryField(fact.FactKey);
                var summary = SanitizeGlossaryField(fact.Summary);
                if (string.IsNullOrWhiteSpace(key) || string.IsNullOrWhiteSpace(summary)) continue;
                var type = SanitizeGlossaryField(fact.FactType);
                factLines.Add($"- [{type}] {key}: {summary}");
            }

            if (factLines.Count > 0)
            {
                sb.AppendLine("--- SCENE FACTS (CONTINUITY REFERENCE) ---");
                foreach (var fLine in factLines)
                {
                    sb.AppendLine(fLine);
                }
                sb.AppendLine();
            }
        }

        if (speechObservations != null && speechObservations.Count > 0)
        {
            var speechLines = new List<string>();
            foreach (var obs in speechObservations)
            {
                var speaker = SanitizeGlossaryField(obs.SpeakerName);
                var register = SanitizeGlossaryField(obs.SpeechRegister);
                var note = SanitizeGlossaryField(obs.Observation);
                if (string.IsNullOrWhiteSpace(speaker) || string.IsNullOrWhiteSpace(register)) continue;

                var line = new StringBuilder();
                line.Append($"- {speaker}");
                if (!string.IsNullOrWhiteSpace(obs.AddresseeName))
                {
                    line.Append($" -> {SanitizeGlossaryField(obs.AddresseeName)}");
                }
                line.Append($" [{register}]");
                if (!string.IsNullOrWhiteSpace(obs.PronounStyle))
                {
                    line.Append($" (Pronouns: {SanitizeGlossaryField(obs.PronounStyle)})");
                }
                if (!string.IsNullOrWhiteSpace(note))
                {
                    line.Append($": {note}");
                }
                speechLines.Add(line.ToString());
            }

            if (speechLines.Count > 0)
            {
                sb.AppendLine("--- CHARACTER SPEECH & REGISTER OBSERVATIONS ---");
                foreach (var sLine in speechLines)
                {
                    sb.AppendLine(sLine);
                }
                sb.AppendLine();
            }
        }

        // Include preceding context window if available to maintain narrative continuity
        if (contextHistory != null && contextHistory.Count > 0)
        {
            var prevLines = new List<string>();
            foreach (var ctx in contextHistory)
            {
                if (!ctx.IsSourceOnlyContext && !string.IsNullOrWhiteSpace(ctx.TranslatedText))
                {
                    prevLines.Add($"[SEG:{ctx.Order}] {ctx.TranslatedText.Trim()}");
                }
                else if (ctx.IsSourceOnlyContext && !string.IsNullOrWhiteSpace(ctx.SourceText))
                {
                    prevLines.Add($"[CTX-PREV:{ctx.Order}] {ctx.SourceText.Trim()}");
                }
            }

            if (prevLines.Count > 0)
            {
                sb.AppendLine("--- RECENT CONTEXT (FOR CONTINUITY ONLY — DO NOT TRANSLATE AGAIN) ---");
                foreach (var pLine in prevLines)
                {
                    sb.AppendLine(pLine);
                }
                sb.AppendLine();
            }
        }

        // Include following lookahead context (source-only reference) when available
        if (followingContext != null && followingContext.Count > 0)
        {
            var nextLines = followingContext
                .Where(f => !string.IsNullOrWhiteSpace(f.SourceText))
                .Select(f => $"[CTX-NEXT:{f.Order}] {f.SourceText.Trim()}")
                .ToList();

            if (nextLines.Count > 0)
            {
                sb.AppendLine("--- FOLLOWING CONTEXT (LOOKAHEAD READ-ONLY REFERENCE — DO NOT TRANSLATE) ---");
                foreach (var nLine in nextLines)
                {
                    sb.AppendLine(nLine);
                }
                sb.AppendLine();
            }
        }

        sb.AppendLine("--- SEGMENTS TO TRANSLATE ---");
        foreach (var seg in segmentsToTranslate)
        {
            sb.AppendLine($"[SEG:{seg.Order}] {seg.SourceText.Trim()}");
        }

        return new TranslationPrompt(systemPrompt, sb.ToString().TrimEnd());
    }

    public IReadOnlyDictionary<int, string> ParseResponse(string content, IEnumerable<int> expectedOrders)
    {
        ArgumentNullException.ThrowIfNull(expectedOrders);

        var result = new Dictionary<int, string>();
        if (string.IsNullOrWhiteSpace(content)) return result;

        var expectedSet = expectedOrders.ToHashSet();
        var seenOrders = new HashSet<int>();
        var duplicateOrders = new List<int>();
        var unexpectedOrders = new List<int>();

        // N01 / M01: Unified strict tag validation pass for all [SEG:...] occurrences
        // Grammar strictly requires: [SEG:\d+] with non-negative integer, no whitespace, no sign
        var allTagsPattern = AllSegmentTagsRegex();
        foreach (Match tagMatch in allTagsPattern.Matches(content))
        {
            var rawTag = tagMatch.Groups[1].Value;
            if (!DigitsOnlyRegex().IsMatch(rawTag) || !int.TryParse(rawTag, out var order) || order < 0)
            {
                throw new InvalidOperationException(
                    $"Model response contained malformed segment tag: '{tagMatch.Value}'");
            }

            if (!seenOrders.Add(order))
            {
                duplicateOrders.Add(order);
            }
            else if (!expectedSet.Contains(order))
            {
                unexpectedOrders.Add(order);
            }
        }

        if (duplicateOrders.Count > 0)
        {
            throw new InvalidOperationException(
                $"Model response contained duplicate segment tags: {string.Join(", ", duplicateOrders.Distinct())}");
        }

        if (unexpectedOrders.Count > 0)
        {
            throw new InvalidOperationException(
                $"Model response contained unexpected segment tags: {string.Join(", ", unexpectedOrders.Distinct())}");
        }

        var pattern = SegmentTagRegex();
        var matches = pattern.Matches(content);

        foreach (Match match in matches)
        {
            var order = int.Parse(match.Groups[1].Value);
            var text = match.Groups[2].Value.Trim();
            if (!string.IsNullOrWhiteSpace(text))
            {
                result[order] = text;
            }
        }

        return result;
    }

    [GeneratedRegex(@"^\d+$")]
    private static partial Regex DigitsOnlyRegex();

    [GeneratedRegex(@"\[SEG:([^\]]*)\]")]
    private static partial Regex AllSegmentTagsRegex();

    [GeneratedRegex(@"\[SEG:(\d+)\]\s*([\s\S]*?)(?=(?:\[SEG:\d+\])|\z)")]
    private static partial Regex SegmentTagRegex();

    [GeneratedRegex(@"\[SEG:", RegexOptions.IgnoreCase)]
    private static partial Regex GlossarySegmentMarkerRegex();

    [GeneratedRegex(@"\s+")]
    private static partial Regex MultiWhitespaceRegex();

    private static string SanitizeGlossaryField(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return string.Empty;
        var flattened = MultiWhitespaceRegex().Replace(value.Trim(), " ");
        return GlossarySegmentMarkerRegex().Replace(flattened, "[SEG_");
    }
}
