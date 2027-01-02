using Roy.Application.Abstractions;

namespace Roy.Application.UseCases;

/// <summary>
/// Пользовательский словарь (P1, §7.2): слова, которые не считаются опечатками.
/// Слова лежат локально и переживают перезапуск — имена, термины и редкие слова
/// больше не помечаются как опечатки (AC-12). В сеть ничего не отправляется:
/// словарь остаётся на устройстве.
/// </summary>
public sealed class UserSpellDictionary : IUserSpellDictionary
{
    private readonly IUserWordStore _store;
    private readonly HashSet<string> _words = new(StringComparer.OrdinalIgnoreCase);
    private bool _loaded;

    public UserSpellDictionary(IUserWordStore store) => _store = store;

    /// <summary>Слово в словаре: сравнение без учёта регистра.</summary>
    public bool Contains(string word) => Normalize(word) is { } value && _words.Contains(value);

    /// <summary>Добавляет слово в словарь и сохраняет его локально.</summary>
    public async Task<bool> AddAsync(string word, CancellationToken cancellationToken = default)
    {
        var value = Normalize(word);
        if (value is null)
        {
            return false;
        }

        await EnsureLoadedAsync(cancellationToken).ConfigureAwait(false);

        if (!_words.Add(value))
        {
            return false;
        }

        await _store.SaveUserWordAsync(value, cancellationToken).ConfigureAwait(false);
        return true;
    }

    /// <summary>Убирает слово из словаря: снова проверяется по общему словарю.</summary>
    public async Task<bool> RemoveAsync(string word, CancellationToken cancellationToken = default)
    {
        var value = Normalize(word);
        if (value is null)
        {
            return false;
        }

        await EnsureLoadedAsync(cancellationToken).ConfigureAwait(false);

        if (!_words.Remove(value))
        {
            return false;
        }

        await _store.RemoveUserWordAsync(value, cancellationToken).ConfigureAwait(false);
        return true;
    }

    /// <summary>Слова пользовательского словаря по алфавиту.</summary>
    public async Task<IReadOnlyList<string>> ListAsync(CancellationToken cancellationToken = default)
    {
        await EnsureLoadedAsync(cancellationToken).ConfigureAwait(false);

        return _words.OrderBy(word => word, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    /// <summary>Слова читаются из хранилища один раз за запуск.</summary>
    private async Task EnsureLoadedAsync(CancellationToken cancellationToken)
    {
        if (_loaded)
        {
            return;
        }

        foreach (var word in await _store.LoadUserWordsAsync(cancellationToken).ConfigureAwait(false))
        {
            if (Normalize(word) is { } value)
            {
                _words.Add(value);
            }
        }

        _loaded = true;
    }

    /// <summary>Нормализация слова: без пробелов, в нижнем регистре.</summary>
    private static string? Normalize(string? word)
    {
        if (string.IsNullOrWhiteSpace(word))
        {
            return null;
        }

        var trimmed = word.Trim();
        return trimmed.Length == 0 ? null : trimmed.ToLowerInvariant();
    }
}
