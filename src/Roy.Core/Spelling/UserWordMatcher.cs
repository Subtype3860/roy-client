namespace Roy.Core.Spelling;

/// <summary>
/// Сопоставление пользовательского словаря с текстом (P1, §7.2, AC-12).
///
/// Словарь принимает составные записи: «из-за», «ТОО Ромашка», «Ростов-на-Дону».
/// Проверка орфографии идёт по словам, поэтому такая запись сама по себе ничего
/// не отменяет. Здесь слова текста, попавшие внутрь записи словаря, помечаются
/// как пропущенные — в том числе те, что токенизатор разрезал по дефису.
/// </summary>
public static class UserWordMatcher
{
    /// <summary>Номера слов текста, которые проверять не нужно.</summary>
    public static IReadOnlySet<int> Suppressed(
        string text,
        IReadOnlyList<SpellWord> words,
        IReadOnlyList<string> userWords)
    {
        var suppressed = new HashSet<int>();

        if (words.Count == 0 || userWords.Count == 0)
        {
            return suppressed;
        }

        var singles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var phrases = new List<string[]>();

        foreach (var entry in userWords)
        {
            var parts = entry
                .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
                .Select(part => part.Trim())
                .Where(part => part.Length > 0)
                .ToArray();

            if (parts.Length == 0)
            {
                continue;
            }

            if (parts.Length == 1)
            {
                singles.Add(parts[0]);
            }
            else
            {
                phrases.Add(parts);
            }
        }

        // Запись без пробелов: «из-за». Токенизатор разрезает её надвое, поэтому
        // сверяем целые фрагменты текста между пробелами.
        foreach (var segment in Segments(text))
        {
            var core = Core(segment.Text);

            if (core.Length == 0 || !singles.Contains(core))
            {
                continue;
            }

            for (var index = 0; index < words.Count; index++)
            {
                if (Overlaps(words[index], segment.Start, segment.End))
                {
                    suppressed.Add(index);
                }
            }
        }

        // Запись из нескольких слов: «ТОО Ромашка» — пропускаем все слова подряд.
        foreach (var phrase in phrases)
        {
            for (var start = 0; start + phrase.Length <= words.Count; start++)
            {
                var matched = true;

                for (var part = 0; part < phrase.Length; part++)
                {
                    if (!string.Equals(words[start + part].Word, phrase[part], StringComparison.OrdinalIgnoreCase))
                    {
                        matched = false;
                        break;
                    }
                }

                if (!matched)
                {
                    continue;
                }

                for (var part = 0; part < phrase.Length; part++)
                {
                    suppressed.Add(start + part);
                }
            }
        }

        return suppressed;
    }

    /// <summary>Фрагменты текста между пробелами: с их позициями в тексте.</summary>
    private static IEnumerable<(string Text, int Start, int End)> Segments(string text)
    {
        var index = 0;

        while (index < text.Length)
        {
            while (index < text.Length && char.IsWhiteSpace(text[index]))
            {
                index++;
            }

            var start = index;

            while (index < text.Length && !char.IsWhiteSpace(text[index]))
            {
                index++;
            }

            if (index > start)
            {
                yield return (text[start..index], start, index);
            }
        }
    }

    /// <summary>Слово внутри фрагмента: от первой буквы до последней.</summary>
    private static string Core(string segment)
    {
        var begin = 0;
        var end = segment.Length;

        while (begin < end && !char.IsLetter(segment[begin]))
        {
            begin++;
        }

        while (end > begin && !char.IsLetter(segment[end - 1]))
        {
            end--;
        }

        return begin >= end ? string.Empty : segment[begin..end];
    }

    /// <summary>Слово попадает внутрь фрагмента.</summary>
    private static bool Overlaps(SpellWord word, int start, int end)
        => word.Start < end && word.Start + word.Length > start;
}
