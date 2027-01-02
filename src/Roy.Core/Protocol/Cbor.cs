using System.Buffers.Binary;
using System.Text;

namespace Roy.Core.Protocol;

/// <summary>
/// Канонический CBOR (RFC 8949, §4.2.1): короткие формы целых, definite- длины,
/// ключи карты отсортированы по байтам своих кодировок. Один и тот же сегмент
/// журнала всегда даёт одинаковые байты, поэтому его хеш стабилен (§5.11).
/// </summary>
public static class Cbor
{
    /// <summary>Кодирует карту с ключами в каноническом порядке.</summary>
    public static byte[] EncodeMap(IReadOnlyList<KeyValuePair<string, Action<CborWriter>>> entries)
    {
        var writer = new CborWriter();
        writer.WriteMapHeader(entries.Count);

        // Ключи сортируются по правилам канонического CBOR (RFC 8949, §4.2.1):
        // сначала более короткий ключ, потом лексикографически по байтам UTF-8.
        var ordered = entries
            .OrderBy(entry => entry.Key, Utf8Order.Instance)
            .ToArray();

        foreach (var entry in ordered)
        {
            writer.WriteText(entry.Key);
            entry.Value(writer);
        }

        return writer.ToArray();
    }

    /// <summary>Порядок ключей карты: длина байтов UTF-8, потом сами байты.</summary>
    private sealed class Utf8Order : IComparer<string>
    {
        public static readonly Utf8Order Instance = new();

        public int Compare(string? x, string? y)
        {
            if (x is null || y is null)
            {
                return 0;
            }

            var left = Encoding.UTF8.GetBytes(x);
            var right = Encoding.UTF8.GetBytes(y);

            if (left.Length != right.Length)
            {
                return left.Length.CompareTo(right.Length);
            }

            for (var index = 0; index < left.Length; index++)
            {
                if (left[index] != right[index])
                {
                    return left[index] < right[index] ? -1 : 1;
                }
            }

            return 0;
        }
    }

    /// <summary>Разбирает байты CBOR в дерево значений.</summary>
    public static bool TryDecode(byte[] data, out CborValue? value, out string? error)
    {
        var reader = new CborReader(data);
        if (!reader.ReadValue(out value, out error))
        {
            return false;
        }

        if (!reader.AtEnd)
        {
            value = null;
            error = "после значения есть лишние байты";
            return false;
        }

        return true;
    }
}

/// <summary>Пишет канонический CBOR.</summary>
public sealed class CborWriter
{
    private readonly List<byte> _buffer = [];

    /// <summary>Байты, записанные с начала.</summary>
    public byte[] ToArray() => _buffer.ToArray();

    /// <summary>Добавляет готовые байты.</summary>
    public void WriteRaw(ReadOnlySpan<byte> bytes) => _buffer.AddRange(bytes.ToArray());

    /// <summary>Записывает беззнаковое целое в кратчайшей форме.</summary>
    public void WriteUint(ulong value)
    {
        if (value < 24)
        {
            _buffer.Add((byte)value);
        }
        else if (value <= byte.MaxValue)
        {
            _buffer.Add((byte)24);
            _buffer.Add((byte)value);
        }
        else if (value <= ushort.MaxValue)
        {
            _buffer.Add((byte)25);
            WriteBigEndian(value, 2);
        }
        else if (value <= uint.MaxValue)
        {
            _buffer.Add((byte)26);
            WriteBigEndian(value, 4);
        }
        else
        {
            _buffer.Add((byte)27);
            WriteBigEndian(value, 8);
        }
    }

    /// <summary>Записывает целое со знаком в кратчайшей форме.</summary>
    public void WriteInt(long value)
    {
        if (value >= 0)
        {
            WriteUint((ulong)value);
            return;
        }

        // Отрицательное число кодируется как -1 - n, где n — неотрицательное.
        var encoded = -1 - value;
        if (encoded < 24)
        {
            _buffer.Add((byte)(0x20 | encoded));
        }
        else if (encoded <= byte.MaxValue)
        {
            _buffer.Add((byte)0x38);
            _buffer.Add((byte)encoded);
        }
        else if (encoded <= ushort.MaxValue)
        {
            _buffer.Add((byte)0x39);
            WriteBigEndian((ulong)encoded, 2);
        }
        else if (encoded <= uint.MaxValue)
        {
            _buffer.Add((byte)0x3A);
            WriteBigEndian((ulong)encoded, 4);
        }
        else
        {
            _buffer.Add((byte)0x3B);
            WriteBigEndian((ulong)encoded, 8);
        }
    }

    /// <summary>Записывает байтовую строку.</summary>
    public void WriteBytes(ReadOnlySpan<byte> value)
    {
        WriteHeader(2, value.Length);
        _buffer.AddRange(value.ToArray());
    }

    /// <summary>Записывает текстовую строку в UTF-8.</summary>
    public void WriteText(string value)
    {
        var bytes = Encoding.UTF8.GetBytes(value);
        WriteHeader(3, bytes.Length);
        _buffer.AddRange(bytes);
    }

    /// <summary>Записывает логическое значение.</summary>
    public void WriteBool(bool value) => _buffer.Add(value ? (byte)0xF5 : (byte)0xF4);

    /// <summary>Записывает null.</summary>
    public void WriteNull() => _buffer.Add((byte)0xF6);

    /// <summary>Записывает заголовок массива.</summary>
    public void WriteArrayHeader(int count)
    {
        WriteHeader(4, count);
    }

    /// <summary>Записывает заголовок карты.</summary>
    public void WriteMapHeader(int count)
    {
        WriteHeader(5, count);
    }

    /// <summary>Добавляет целое в big-endian: так кодируются числа CBOR.</summary>
    private void WriteBigEndian(ulong value, int byteCount)
    {
        Span<byte> buffer = stackalloc byte[8];

        for (var index = 0; index < byteCount; index++)
        {
            buffer[index] = (byte)(value >> ((byteCount - 1 - index) * 8));
        }

        _buffer.AddRange(buffer[..byteCount].ToArray());
    }

    private void WriteHeader(int majorType, int length)
    {
        var prefix = (byte)(majorType << 5);

        if (length < 24)
        {
            _buffer.Add((byte)(prefix | length));
        }
        else if (length <= byte.MaxValue)
        {
            _buffer.Add((byte)(prefix | 24));
            _buffer.Add((byte)length);
        }
        else if (length <= ushort.MaxValue)
        {
            _buffer.Add((byte)(prefix | 25));
            WriteBigEndian((ulong)length, 2);
        }
        else
        {
            _buffer.Add((byte)(prefix | 26));
            WriteBigEndian((ulong)length, 4);
        }
    }
}

/// <summary>Читает CBOR.</summary>
public sealed class CborReader
{
    private readonly byte[] _data;
    private int _offset;

    public CborReader(byte[] data)
    {
        _data = data;
    }

    /// <summary>Все байты прочитаны.</summary>
    public bool AtEnd => _offset >= _data.Length;

    /// <summary>Читает одно значение.</summary>
    public bool ReadValue(out CborValue? value, out string? error)
    {
        value = null;
        error = null;

        if (_offset >= _data.Length)
        {
            error = "данные закончились";
            return false;
        }

        var initial = _data[_offset++];
        var majorType = initial >> 5;
        var additional = (byte)(initial & 0x1F);

        if (!TryReadLength(additional, out var length, out error))
        {
            return false;
        }

        switch (majorType)
        {
            case 0:
                value = new CborValue.Unsigned(length);
                return true;

            case 1:
                value = new CborValue.Negative(-1 - (long)length);
                return true;

            case 2:
                if (!TryReadBytes(length, out var bytes, out error))
                {
                    return false;
                }

                value = new CborValue.Bytes(bytes);
                return true;

            case 3:
                if (!TryReadBytes(length, out var text, out error))
                {
                    return false;
                }

                value = new CborValue.Text(Encoding.UTF8.GetString(text));
                return true;

            case 4:
                var items = new List<CborValue>();

                for (ulong index = 0; index < length; index++)
                {
                    if (!ReadValue(out var item, out error))
                    {
                        return false;
                    }

                    items.Add(item!);
                }

                value = new CborValue.Array(items);
                return true;

            case 5:
                var pairs = new List<KeyValuePair<CborValue, CborValue>>();

                for (ulong index = 0; index < length; index++)
                {
                    if (!ReadValue(out var key, out error) || !ReadValue(out var item, out error))
                    {
                        return false;
                    }

                    pairs.Add(new KeyValuePair<CborValue, CborValue>(key!, item!));
                }

                value = new CborValue.Map(pairs);
                return true;

            case 7:
                if (additional == 20)
                {
                    value = new CborValue.Bool(false);
                    return true;
                }

                if (additional == 21)
                {
                    value = new CborValue.Bool(true);
                    return true;
                }

                if (additional == 22)
                {
                    value = new CborValue.Null();
                    return true;
                }

                error = "неподдерживаемый простой тип " + additional;
                return false;

            default:
                error = "неподдерживаемый тип " + majorType;
                return false;
        }
    }

    private bool TryReadLength(byte additional, out ulong length, out string? error)
    {
        error = null;
        length = 0;

        switch (additional)
        {
            case <= 23:
                length = additional;
                return true;

            case 24:
                if (_offset + 1 > _data.Length)
                {
                    error = "данные закончились";
                    return false;
                }

                length = _data[_offset++];
                return true;

            case 25:
                if (_offset + 2 > _data.Length)
                {
                    error = "данные закончились";
                    return false;
                }

                length = BinaryPrimitives.ReadUInt16BigEndian(_data.AsSpan(_offset, 2));
                _offset += 2;
                return true;

            case 26:
                if (_offset + 4 > _data.Length)
                {
                    error = "данные закончились";
                    return false;
                }

                length = BinaryPrimitives.ReadUInt32BigEndian(_data.AsSpan(_offset, 4));
                _offset += 4;
                return true;

            case 27:
                if (_offset + 8 > _data.Length)
                {
                    error = "данные закончились";
                    return false;
                }

                length = BinaryPrimitives.ReadUInt64BigEndian(_data.AsSpan(_offset, 8));
                _offset += 8;
                return true;

            default:
                error = "неподдерживаемая длина " + additional;
                return false;
        }
    }

    private bool TryReadBytes(ulong length, out byte[] bytes, out string? error)
    {
        error = null;

        // Длина задаётся файлом: сумма со смещением может переполниться, поэтому
        // сравнение идёт через остаток данных, а не через сложение (AC-13).
        if (length > int.MaxValue
            || _offset > _data.Length
            || length > (ulong)(_data.Length - _offset))
        {
            error = "строка выходит за границы данных";
            bytes = [];
            return false;
        }

        var count = (int)length;
        bytes = _data[_offset..(_offset + count)];
        _offset += count;
        return true;
    }
}

/// <summary>Значение CBOR.</summary>
public abstract record CborValue
{
    /// <summary>Беззнаковое целое.</summary>
    public sealed record Unsigned(ulong Value) : CborValue;

    /// <summary>Отрицательное целое.</summary>
    public sealed record Negative(long Value) : CborValue;

    /// <summary>Байтовая строка.</summary>
    public sealed record Bytes(byte[] Value) : CborValue;

    /// <summary>Текстовая строка.</summary>
    public sealed record Text(string Value) : CborValue;

    /// <summary>Логическое значение.</summary>
    public sealed record Bool(bool Value) : CborValue;

    /// <summary>Null.</summary>
    public sealed record Null() : CborValue;

    /// <summary>Массив.</summary>
    public sealed record Array(IReadOnlyList<CborValue> Items) : CborValue;

    /// <summary>Карта.</summary>
    public sealed record Map(IReadOnlyList<KeyValuePair<CborValue, CborValue>> Items) : CborValue;
}
