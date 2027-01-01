using Roy.Core.Media;

namespace Roy.Ui.ViewModels;

/// <summary>
/// Источник встроенного плеера для ленты (§5.8, PL-01): голова собирает плеер
/// для видеовложения, используя свои платформенные возможности.
/// </summary>
public interface IWebmPlayerSource
{
    /// <summary>Готовит плеер для видеовложения поста.</summary>
    WebmPlayerViewModel Create(MediaAttachment attachment);
}
