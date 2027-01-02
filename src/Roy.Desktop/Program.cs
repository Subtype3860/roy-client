using Avalonia;
using Roy.Desktop;

internal sealed class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        // Сквозной прогон звонка между двумя экземплярами приложения (PoC этапа 0, §5.10).
        // Запускается без окна: тот же бинарник приложения, только с параметрами сценария.
        if (args.Any(a => a.StartsWith("--call=", StringComparison.OrdinalIgnoreCase)))
        {
            var callOptions = CallOptions.TryParse(args);
            if (callOptions is null)
            {
                Console.Error.WriteLine("Неверный параметр --call: ожидается caller или callee.");
                return 2;
            }

            try
            {
                return CallHost.RunAsync(callOptions).GetAwaiter().GetResult();
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine("Прогон звонка не выполнен: " + ex.Message);
                return 2;
            }
        }

        // Сквозной прогон обмена между двумя экземплярами (AC-02, AC-03, AC-07, AC-09, AC-11):
        // лента, комментарии, личные сообщения и раздача медиа. Запускается без окна.
        if (args.Any(a => a.StartsWith("--exchange=", StringComparison.OrdinalIgnoreCase)))
        {
            var exchangeOptions = ExchangeOptions.TryParse(args);
            if (exchangeOptions is null)
            {
                Console.Error.WriteLine("Неверный параметр --exchange: ожидается author или reader.");
                return 2;
            }

            try
            {
                return ExchangeHost.RunAsync(exchangeOptions).GetAwaiter().GetResult();
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine("Прогон обмена не выполнен: " + ex.Message);
                return 2;
            }
        }

        // Живая проверка квоты хранилища и прекращения раздачи удалённого файла
        // (AC-05, MD-05): два узла libp2p, лимит кэша 1 ГБ. Запускается без окна.
        if (args.Any(a => a.StartsWith("--quota-check", StringComparison.OrdinalIgnoreCase)))
        {
            var quotaOptions = QuotaOptions.TryParse(args);
            if (quotaOptions is null)
            {
                Console.Error.WriteLine("Неверный параметр --quota-check.");
                return 2;
            }

            try
            {
                return QuotaCheckHost.RunAsync(quotaOptions).GetAwaiter().GetResult();
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine("Проверка квоты не выполнена: " + ex.Message);
                return 2;
            }
        }

        // Стенды замеров §10.1: бюджеты медиа (AC-22) и показатели интерфейса
        // (AC-15) — конвертация, публикация, лента, орфография, перемотка.
        // Стенд прокрутки рисует настоящее окно, остальные запускаются без окна.
        var benchOptions = BenchOptions.TryParse(args);
        if (benchOptions is not null)
        {
            try
            {
                return benchOptions.Kind switch
                {
                    BenchKind.Ui => UiBenchHost.RunAsync(benchOptions).GetAwaiter().GetResult(),
                    BenchKind.Scroll => ScrollBenchHost.RunAsync(benchOptions).GetAwaiter().GetResult(),
                    _ => MediaBenchHost.RunAsync(benchOptions).GetAwaiter().GetResult(),
                };
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine("Замер бюджетов не выполнен: " + ex.Message);
                return 2;
            }
        }

        // Адреса STUN/TURN для звонка (CA-05): без них соединение идёт напрямую.
        var ice = IceOptions.Parse(args, out var rejectedIce);
        foreach (var bad in rejectedIce)
        {
            Console.Error.WriteLine("Адрес ICE отброшен: " + bad);
        }

        // Платформенная голова — точка сборки зависимостей (§10.5).
        Roy.Ui.App.ViewModelFactory = CompositionRoot.CreateMainWindowViewModel;

        // Параметры запуска: --screen=<экран>, --width=<px>, --height=<px>.
        // Нужны для демонстрации и приёмки макетов этапа 1 (AC-24).
        foreach (var arg in args)
        {
            if (arg.StartsWith("--screen=", StringComparison.OrdinalIgnoreCase))
            {
                Roy.Ui.StartupOptions.Screen = arg["--screen=".Length..];
            }
            else if (arg.StartsWith("--width=", StringComparison.OrdinalIgnoreCase)
                     && double.TryParse(arg["--width=".Length..], System.Globalization.CultureInfo.InvariantCulture, out var width))
            {
                Roy.Ui.StartupOptions.WindowWidth = width;
            }
            else if (arg.StartsWith("--height=", StringComparison.OrdinalIgnoreCase)
                     && double.TryParse(arg["--height=".Length..], System.Globalization.CultureInfo.InvariantCulture, out var height))
            {
                Roy.Ui.StartupOptions.WindowHeight = height;
            }
            else if (arg.StartsWith("--call-peer=", StringComparison.OrdinalIgnoreCase))
            {
                // Адрес пира для демонстрации звонка между двумя экземплярами.
                Roy.Ui.StartupOptions.PeerAddress = arg["--call-peer=".Length..];
            }
            else if (arg.StartsWith("--call-auto=", StringComparison.OrdinalIgnoreCase))
            {
                // «call» — начать вызов, «accept» — принять входящий вызов.
                Roy.Ui.StartupOptions.AutoCall = arg["--call-auto=".Length..];
            }
            else if (arg.StartsWith("--listen-port=", StringComparison.OrdinalIgnoreCase)
                     && int.TryParse(arg["--listen-port=".Length..], out var port))
            {
                Roy.Ui.StartupOptions.ListenPort = port;
            }
            else if (arg.StartsWith("--call-host=", StringComparison.OrdinalIgnoreCase))
            {
                Roy.Ui.StartupOptions.AdvertisedHost = arg["--call-host=".Length..];
            }
            else if (arg.StartsWith("--call-export=", StringComparison.OrdinalIgnoreCase))
            {
                Roy.Ui.StartupOptions.ExportAddressPath = arg["--call-export=".Length..];
            }
            else if (arg.StartsWith("--call-trace=", StringComparison.OrdinalIgnoreCase))
            {
                Roy.Ui.StartupOptions.CallTracePath = arg["--call-trace=".Length..];
            }
            else if (arg.StartsWith("--screenshot=", StringComparison.OrdinalIgnoreCase))
            {
                Roy.Ui.StartupOptions.ScreenshotPath = arg["--screenshot=".Length..];
            }
            else if (arg.StartsWith("--screenshot-delay=", StringComparison.OrdinalIgnoreCase)
                     && int.TryParse(arg["--screenshot-delay=".Length..], out var delay))
            {
                Roy.Ui.StartupOptions.ScreenshotDelaySeconds = delay;
            }
        }

        Roy.Ui.StartupOptions.IceServers = ice.Servers.ToArray();

        return BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
    }

    public static AppBuilder BuildAvaloniaApp()
        => AppBuilder.Configure<Roy.Ui.App>()
            .UsePlatformDetect()
            .WithInterFont()
            .LogToTrace();
}
