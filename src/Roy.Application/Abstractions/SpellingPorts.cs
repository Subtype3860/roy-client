namespace Roy.Application.Abstractions;

/// <summary>
/// Пользовательский словарь: слова, которые не считаются опечатками (§7.2, spell_user_dict).
/// Имена, термины и редкие слова перестают помечаться как опечатки (AC-12).
/// </summary>
public interface IUserSpellDictionary
{
    /// <summary>Есть ли слово в пользовательском словаре.</summary>
    bool Contains(string word);

    /// <summary>Добавляет слово в словарь; возвращает false, если слово уже было.</summary>
    Task<bool> AddAsync(string word, CancellationToken cancellationToken = default);

    /// <summary>Убирает слово из словаря.</summary>
    Task<bool> RemoveAsync(string word, CancellationToken cancellationToken = default);

    /// <summary>Слова пользовательского словаря.</summary>
    Task<IReadOnlyList<string>> ListAsync(CancellationToken cancellationToken = default);
}

/// <summary>Хранилище слов пользовательского словаря (§7.2, spell_user_dict).</summary>
public interface IUserWordStore
{
    /// <summary>Сохраняет слово пользовательского словаря.</summary>
    Task SaveUserWordAsync(string word, CancellationToken cancellationToken = default);

    /// <summary>Убирает слово из пользовательского словаря.</summary>
    Task RemoveUserWordAsync(string word, CancellationToken cancellationToken = default);

    /// <summary>Слова пользовательского словаря из хранилища.</summary>
    Task<IReadOnlyList<string>> LoadUserWordsAsync(CancellationToken cancellationToken = default);
}
