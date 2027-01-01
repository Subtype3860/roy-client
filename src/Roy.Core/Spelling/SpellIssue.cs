namespace Roy.Core.Spelling;

/// <summary>
/// Слово текста, выделенное для проверки орфографии: само слово и его позиция.
/// </summary>
public readonly record struct SpellWord(string Word, int Start, int Length);

/// <summary>
/// Опечатка в тексте: слово, его позиция и подсказки (SP-01, AC-12).
/// </summary>
public sealed record SpellIssue(string Word, int Start, int Length, IReadOnlyList<string> Suggestions)
{
    /// <summary>Позиция сразу за словом.</summary>
    public int End => Start + Length;

    /// <summary>Есть ли подсказки для замены.</summary>
    public bool HasSuggestions => Suggestions.Count > 0;
}
