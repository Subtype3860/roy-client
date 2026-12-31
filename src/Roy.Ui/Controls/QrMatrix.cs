namespace Roy.Ui.Controls;

/// <summary>
/// Модульная матрица QR-кода: строится независимо от Avalonia, поэтому содержимое
/// можно проверять тестами и переиспользовать в любой платформенной голове (§9.3).
/// Модуль <c>true</c> — тёмный.
/// </summary>
public sealed class QrMatrix
{
    /// <summary>Уровень коррекции ошибок, применённый при кодировании.</summary>
    public enum Ecc
    {
        /// <summary>Средний уровень коррекции (около 15% кода).</summary>
        Medium,

        /// <summary>Низкий уровень коррекции (около 7% кода) — больше полезной ёмкости.</summary>
        Low,
    }

    private QrMatrix(int size, bool[,] modules, Ecc ecc)
    {
        Size = size;
        Modules = modules;
        EccLevel = ecc;
    }

    /// <summary>Сторона матрицы в модулях.</summary>
    public int Size { get; }

    /// <summary>Модули матрицы: <c>Modules[x, y]</c> — тёмный ли модуль в колонке x, строке y.</summary>
    public bool[,] Modules { get; }

    /// <summary>Применённый уровень коррекции ошибок.</summary>
    public Ecc EccLevel { get; }

    /// <summary>Тёмный ли модуль в колонке x, строке y.</summary>
    public bool this[int x, int y] => Modules[x, y];

    /// <summary>
    /// Строит матрицу QR для строки. При нехватке ёмкости уровень коррекции понижается,
    /// иначе возвращается ошибка — содержимое не усекается молча.
    /// </summary>
    public static bool TryCreate(string? text, out QrMatrix? matrix, out string? error)
    {
        matrix = null;
        error = null;

        if (string.IsNullOrWhiteSpace(text))
        {
            error = "Пустая строка.";
            return false;
        }

        if (TryEncode(text, Net.Codecrete.QrCodeGenerator.QrCode.Ecc.Medium, out var modules, out var size))
        {
            matrix = new QrMatrix(size, modules, Ecc.Medium);
            return true;
        }

        if (TryEncode(text, Net.Codecrete.QrCodeGenerator.QrCode.Ecc.Low, out modules, out size))
        {
            matrix = new QrMatrix(size, modules, Ecc.Low);
            return true;
        }

        error = "Строка не помещается в QR-код даже с низким уровнем коррекции.";
        return false;
    }

    private static bool TryEncode(
        string text,
        Net.Codecrete.QrCodeGenerator.QrCode.Ecc ecc,
        out bool[,] modules,
        out int size)
    {
        modules = new bool[0, 0];
        size = 0;

        try
        {
            var qr = Net.Codecrete.QrCodeGenerator.QrCode.EncodeText(text, ecc);
            size = qr.Size;
            modules = new bool[size, size];

            for (var y = 0; y < size; y++)
            {
                for (var x = 0; x < size; x++)
                {
                    modules[x, y] = qr.GetModule(x, y);
                }
            }

            return true;
        }
        catch (Net.Codecrete.QrCodeGenerator.DataTooLongException)
        {
            return false;
        }
    }
}
