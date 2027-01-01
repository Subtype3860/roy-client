namespace Roy.Core.Tests.Fuzzing;

/// <summary>
/// Мутатор фаззера (AC-13): правка битов и байтов, вставка и удаление кусков,
/// обрыв файла, порча полей длины. Генератор детерминированный: номер итерации
/// задаёт вход, поэтому любую находку можно воспроизвести.
/// </summary>
public sealed class FuzzMutator
{
    /// <summary>Предел размера мутированного входа: фазер не должен съедать память.</summary>
    public const int MaxInputBytes = 64 * 1024;

    private uint _state;

    public FuzzMutator(uint seed)
    {
        _state = seed == 0 ? 0x9E3779B9u : seed;
    }

    /// <summary>Мутирует образец: набор и вид правок зависят от номера итерации.</summary>
    public byte[] Apply(byte[] source, int iteration)
    {
        _state = Mix(_state ^ (uint)(iteration * 2654435761u));

        var data = new List<byte>(source);
        if (data.Count == 0)
        {
            return [];
        }

        var count = 1 + (int)(Next() % 3u);
        for (var index = 0; index < count && data.Count > 0; index++)
        {
            switch (Next() % 8u)
            {
                case 0:
                    FlipBit(data);
                    break;

                case 1:
                    SetByte(data);
                    break;

                case 2:
                    Truncate(data);
                    break;

                case 3:
                    DuplicateChunk(data);
                    break;

                case 4:
                    DeleteChunk(data);
                    break;

                case 5:
                    InsertBytes(data);
                    break;

                case 6:
                    BreakLength(data);
                    break;

                default:
                    SwapBytes(data);
                    break;
            }
        }

        return data.Count > MaxInputBytes ? data.GetRange(0, MaxInputBytes).ToArray() : data.ToArray();
    }

    /// <summary>Инвертирует один бит: порча заголовков и флагов.</summary>
    private void FlipBit(List<byte> data)
    {
        var offset = (int)(Next() % (uint)data.Count);
        data[offset] ^= (byte)(1u << (int)(Next() % 8u));
    }

    /// <summary>Заменяет байт на случайный: порча значений и длин.</summary>
    private void SetByte(List<byte> data)
    {
        var offset = (int)(Next() % (uint)data.Count);
        data[offset] = (byte)Next();
    }

    /// <summary>Обрезает файл: проверяется поведение на неполных данных.</summary>
    private void Truncate(List<byte> data)
    {
        var length = (int)(Next() % (uint)data.Count);
        data.RemoveRange(length, data.Count - length);
    }

    /// <summary>Повторяет кусок: проверяется работа с повторяющимися данными.</summary>
    private void DuplicateChunk(List<byte> data)
    {
        var size = 1 + (int)(Next() % 32u);
        var offset = (int)(Next() % (uint)data.Count);
        if (offset + size > data.Count)
        {
            size = data.Count - offset;
        }

        if (size <= 0)
        {
            return;
        }

        var chunk = data.GetRange(offset, size);
        var target = (int)(Next() % (uint)data.Count);
        data.InsertRange(target, chunk);
    }

    /// <summary>Удаляет кусок: проверяется разбор данных с пропусками.</summary>
    private void DeleteChunk(List<byte> data)
    {
        var size = 1 + (int)(Next() % 32u);
        var offset = (int)(Next() % (uint)data.Count);
        if (offset + size > data.Count)
        {
            size = data.Count - offset;
        }

        if (size <= 0)
        {
            return;
        }

        data.RemoveRange(offset, size);
    }

    /// <summary>Вставляет случайные байты: проверяется разбор с лишними данными.</summary>
    private void InsertBytes(List<byte> data)
    {
        var size = 1 + (int)(Next() % 16u);
        var chunk = new byte[size];
        for (var index = 0; index < size; index++)
        {
            chunk[index] = (byte)Next();
        }

        var target = (int)(Next() % (uint)data.Count);
        data.InsertRange(target, chunk);
    }

    /// <summary>
    /// Портит поле длины: в EBML и CBOR длина задаётся числом, и именно она
    /// чаще всего уводит разбор за пределы файла.
    /// </summary>
    private void BreakLength(List<byte> data)
    {
        var offset = (int)(Next() % (uint)data.Count);
        var value = Next() % 2u == 0 ? uint.MaxValue : 0x7FFFFFFFu;
        for (var index = 0; index < 4 && offset + index < data.Count; index++)
        {
            data[offset + index] = (byte)(value >> ((3 - index) * 8));
        }
    }

    /// <summary>Меняет местами два байта: порча порядка полей.</summary>
    private void SwapBytes(List<byte> data)
    {
        if (data.Count < 2)
        {
            return;
        }

        var first = (int)(Next() % (uint)data.Count);
        var second = (int)(Next() % (uint)data.Count);
        (data[first], data[second]) = (data[second], data[first]);
    }

    /// <summary>Следующее число генератора: xorshift, без внешних зависимостей.</summary>
    private uint Next()
    {
        _state ^= _state << 13;
        _state ^= _state >> 17;
        _state ^= _state << 5;
        return _state;
    }

    /// <summary>Перемешивание состояния: значения зависят от номера итерации.</summary>
    private static uint Mix(uint value)
    {
        value ^= value >> 16;
        value *= 0x7FEB352Du;
        value ^= value >> 15;
        value *= 0x846CA68Bu;
        value ^= value >> 16;
        return value;
    }
}
