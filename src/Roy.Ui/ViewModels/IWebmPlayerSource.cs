using Roy.Core.Media;

namespace Roy.Ui.ViewModels;

/// <summary>
/// Источник встроенного плеера для ленты (§5.8, PL-01): голова собирает плеер
/// для видеовложения, используя свои платформенные возможности.
/// </summary>
public interface IWebmPlayerSource
{
    /// <summary>Готовит плеер для видеовложения поста.</summary>
    /// <param name="attachment">Вложение поста: описание раздачи и подписанные хеши.</param>
    /// <param name="channelId">Канал поста: файл запрашивается у пиров этого канала.</param>
    WebmPlayerViewModel Create(MediaAttachment attachment, string channelId);
}
