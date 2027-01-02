namespace Roy.Core.Spelling;

/// <summary>
/// Выделение слов для проверки орфографии (§6.11, SP-01).
/// Ссылки, почта, код и числа не проверяются: это не слова русского языка.
/// </summary>
public static class SpellTokenizer
{
    /// <summary>Минимальная длина слова, с которой начинается проверка.</summary>
    public const int MinWordLength = 2;

    /// <summary>Возвращает слова текста с их позициями.</summary>
    public static IReadOnlyList<SpellWord> Extract(string text)
    {
        var result = new List<SpellWord>();
        if (string.IsNullOrEmpty(text))
        {
            return result;
        }

        var index = 0;
        while (index < text.Length)
        {
            if (char.IsWhiteSpace(text[index]))
            {
                index++;
                continue;
            }

            var start = index;
            while (index < text.Length && !char.IsWhiteSpace(text[index]))
            {
                index++;
            }

            AddWords(text[start..index], start, result);
        }

        return result;
    }

    /// <summary>Есть ли в слове русская буква: без неё слово не русское.</summary>
    public static bool HasRussianLetter(string word)
    {
        foreach (var ch in word)
        {
            if (ch is >= 'а' and <= 'я' or 'ё' or 'А' and <= 'Я' or 'Ё')
            {
                return true;
            }
        }

        return false;
    }

    private static void AddWords(string token, int offset, List<SpellWord> result)
    {
        // Знаки препинания по краям слова не входят в проверку.
        var begin = 0;
        var end = token.Length;
        while (begin < end && !char.IsLetter(token[begin]))
        {
            begin++;
        }

        while (end > begin && !char.IsLetter(token[end - 1]))
        {
            end--;
        }

        if (begin >= end)
        {
            return;
        }

        var core = token[begin..end];

        // Слово без русских букв — это термин, имя или аббревиатура (WebP, P2P),
        // а не русское слово: проверять его по русскому словарю нельзя (SP-01).
        if (!HasRussianLetter(core))
        {
            return;
        }

        // Почта, ссылки, пути и идентификаторы — это не слова: пропускаем целиком.
        foreach (var ch in core)
        {
            if (ch is '@' or '/' or ':' or '_' or '#')
            {
                return;
            }
        }

        // Доменное имя: «example.com» — одно слово, а не два.
        var domain = core.Contains('.');

        var partStart = 0;
        for (var i = 0; i <= core.Length; i++)
        {
            if (i != core.Length && char.IsLetter(core[i]))
            {
                continue;
            }

            var length = i - partStart;
            if (length >= MinWordLength)
            {
                var adjacentToDot = domain
                    && ((partStart > 0 && core[partStart - 1] == '.')
                        || (i < core.Length && core[i] == '.'));

                if (!adjacentToDot)
                {
                    result.Add(new SpellWord(core[partStart..i], offset + begin + partStart, length));
                }
            }

            partStart = i + 1;
        }
    }
}
