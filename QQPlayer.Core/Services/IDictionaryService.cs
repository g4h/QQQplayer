namespace QQPlayer.Core.Services;

/// <summary>Represents dictionary entry metadata for an English word.</summary>
public record WordDefinition(
    string Word,
    string? BaseWord = null,
    string? Phonetic = null,
    string? Translation = null,
    string? Pos = null,
    string? Detail = null,
    string? AudioUrl = null
);

/// <summary>Provides fast offline dictionary lookups and online fallback definition lookups.</summary>
public interface IDictionaryService
{
    /// <summary>Looks up definition, phonetics, and lemma for the given English word.</summary>
    Task<WordDefinition?> LookupAsync(string word, CancellationToken ct = default);
}
