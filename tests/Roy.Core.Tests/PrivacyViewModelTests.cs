using Roy.Application.UseCases;
using Roy.Core.Calls;
using Roy.Infrastructure.Storage;
using Roy.Ui.ViewModels;

namespace Roy.Core.Tests;

/// <summary>
/// Сведения о приватности (ST-01, §10.4): список внешних сервисов совпадает
/// с настроенными адресами, а по умолчанию сервисов нет вовсе.
/// </summary>
public sealed class PrivacyViewModelTests
{
    [Fact]
    public void Без_настроек_внешних_сервисов_нет()
    {
        var view = new PrivacyViewModel("D:\\data");
        view.Refresh();

        Assert.Empty(view.ExternalServices);
        Assert.False(view.HasExternalServices);
        Assert.Equal("D:\\data", view.DataRootText);
    }

    [Fact]
    public async Task Внешние_сервисы_совпадают_с_настройками_звонков()
    {
        var ct = TestContext.Current.CancellationToken;
        var root = Path.Combine(
            AppContext.BaseDirectory,
            "test-data",
            "privacy-" + Guid.NewGuid().ToString("N"));

        Directory.CreateDirectory(root);

        var store = new LiteDbLocalStore(Path.Combine(root, "roy.db"));

        try
        {
            var settings = new CallSettingsService(store, CallIceSettings.Empty);
            await settings.SaveAsync("turn:turn.example.org:3478", false, ct);

            var view = new PrivacyViewModel("D:\\data", settings);
            view.Refresh();

            Assert.True(view.HasExternalServices);
            Assert.Single(view.ExternalServices);
            Assert.Equal("turn:turn.example.org:3478", view.ExternalServices[0]);
        }
        finally
        {
            store.Dispose();

            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }
}
