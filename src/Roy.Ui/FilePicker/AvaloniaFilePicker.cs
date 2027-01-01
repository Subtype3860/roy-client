using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Platform.Storage;
using Roy.Application.Abstractions;

namespace Roy.Ui.FilePicker;

/// <summary>
/// Выбор файла для вложения через системный диалог ОС (§9.7).
/// Диалог открывает окно приложения: на настольной ОС — главное окно,
/// на телефоне — единственный экран.
/// </summary>
public sealed class AvaloniaFilePicker : IFilePicker
{
    /// <summary>Допустимые форматы фотографий.</summary>
    private static readonly string[] PhotoPatterns = ["*.jpg", "*.jpeg", "*.png", "*.heic", "*.webp"];

    /// <summary>Допустимые форматы видео.</summary>
    private static readonly string[] VideoPatterns = ["*.webm", "*.mp4", "*.mov", "*.mkv"];

    public async Task<IReadOnlyList<PickedFile>> PickAsync(bool video, CancellationToken cancellationToken = default)
    {
        var topLevel = FindTopLevel();
        if (topLevel is null)
        {
            return [];
        }

        var types = new List<FilePickerFileType>
        {
            new(video ? "Видео" : "Фотографии")
            {
                Patterns = video ? VideoPatterns : PhotoPatterns,
            },
        };

        var files = await topLevel.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = video ? "Выберите видео" : "Выберите фотографию",
            AllowMultiple = false,
            FileTypeFilter = types,
        });

        var result = new List<PickedFile>();

        foreach (var file in files)
        {
            await using var stream = await file.OpenReadAsync();
            using var buffer = new MemoryStream();
            await stream.CopyToAsync(buffer, cancellationToken).ConfigureAwait(false);
            result.Add(new PickedFile(file.Name, buffer.ToArray()));
        }

        return result;
    }

    /// <summary>Окно приложения: главное окно на ПК, единственный экран на телефоне.</summary>
    private static TopLevel? FindTopLevel()
    {
        var lifetime = Avalonia.Application.Current?.ApplicationLifetime;

        if (lifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            return desktop.MainWindow;
        }

        if (lifetime is ISingleViewApplicationLifetime single)
        {
            return TopLevel.GetTopLevel(single.MainView);
        }

        return null;
    }
}
