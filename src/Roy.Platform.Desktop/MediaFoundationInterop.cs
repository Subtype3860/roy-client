using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Roy.Platform.Desktop;

/// <summary>
/// Interop Media Foundation для захвата камеры на Windows (§4.2: для Windows
/// рекомендован Media Foundation). Порядок методов и идентификаторы интерфейсов
/// взяты из заголовков Windows SDK (mfobjects.h, mfidl.h, mfreadwrite.h),
/// а адреса функций — из дампа экспортов системных DLL.
/// </summary>
[SupportedOSPlatform("windows")]
internal static class MediaFoundation
{
    /// <summary>Версия Media Foundation, требуемая MFStartup (mfapi.h).</summary>
    public const uint Version = 0x00020070;

    /// <summary>Режим инициализации COM: многопоточный apartment (MTA).</summary>
    public const uint CoInitMultithreaded = 0x2;

    /// <summary>COM уже инициализирован в другом apartment — это не ошибка.</summary>
    public const int RpcChangedMode = unchecked((int)0x80010106);

    /// <summary>Атрибут источника: понятное имя устройства.</summary>
    public static readonly Guid AttributeFriendlyName = new("60d0e559-52f8-4fa2-bbce-acdb34a8ec01");

    /// <summary>Атрибут источника: тип источника (значение — GUID типа).</summary>
    public static readonly Guid AttributeSourceType = new("c60ac5fe-252a-478f-a0ef-bc8fa5f7cad3");

    /// <summary>GUID типа источника «видеозахват» (mfidl.h).</summary>
    public static readonly Guid SourceTypeVideoCapture = new("8ac3587a-4ae7-42d8-99e0-0a6013eef90f");

    /// <summary>GUID типа источника «аудиозахват» (mfidl.h).</summary>
    public static readonly Guid SourceTypeAudioCapture = new("14dd9a1c-7cff-41be-b1b9-ba1ac6ecb571");

    /// <summary>Атрибут источника: символическая ссылка устройства.</summary>
    public static readonly Guid AttributeSymbolicLink = new("58f0aad8-22bf-4f8a-bb3d-d2c4978c6e2f");

    /// <summary>Атрибут типа носителя: основной тип.</summary>
    public static readonly Guid AttributeMajorType = new("48eba18e-f8c9-4687-bf11-0a74c9f96a8f");

    /// <summary>Атрибут типа носителя: подтип.</summary>
    public static readonly Guid AttributeSubtype = new("f7e34c9a-42e8-4714-b74b-cb29d72c35e5");

    /// <summary>Атрибут типа носителя: размер кадра (ширина и высота).</summary>
    public static readonly Guid AttributeFrameSize = new("1652c33d-d6b2-4012-b834-72030849a37d");

    /// <summary>Атрибут типа носителя: частота кадров (числитель и знаменатель).</summary>
    public static readonly Guid AttributeFrameRate = new("c459a2e8-3d2c-4e44-b132-fee5156c7bb0");

    /// <summary>Основной тип «видео».</summary>
    public static readonly Guid MediaTypeVideo = new("73646976-0000-0010-8000-00aa00389b71");

    /// <summary>Формат кадра RGB32 (совпадает с MFVideoFormat_RGB32).</summary>
    public static readonly Guid VideoFormatRgb32 = new("00000016-0000-0010-8000-00aa00389b71");

    /// <summary>
    /// Формат кадра NV12 (совпадает с MFVideoFormat_NV12). Его камера отдаёт
    /// без преобразования драйвером: RGB32 источник читателя не поддерживает.
    /// </summary>
    public static readonly Guid VideoFormatNv12 = new("3231564e-0000-0010-8000-00aa00389b71");

    [DllImport("ole32.dll", ExactSpelling = true)]
    public static extern int CoInitializeEx(IntPtr reserved, uint coInit);

    [DllImport("ole32.dll", ExactSpelling = true)]
    public static extern void CoUninitialize();

    [DllImport("mfplat.dll", ExactSpelling = true)]
    public static extern int MFStartup(uint version, uint flags);

    [DllImport("mfplat.dll", ExactSpelling = true)]
    public static extern int MFShutdown();

    // MFEnumDeviceSources экспортируется из mf.dll (проверено дампом экспортов
    // mfplat.dll, mf.dll, mfcore.dll, mfreadwrite.dll). Набор атрибутов обязателен:
    // с пустым набором Media Foundation отвечает MF_E_ATTRIBUTENOTFOUND,
    // а с NULL — E_INVALIDARG.
    [DllImport("mf.dll", ExactSpelling = true)]
    public static extern int MFEnumDeviceSources(IMFAttributes attributes, out IntPtr sources, out uint count);

    [DllImport("mfplat.dll", ExactSpelling = true)]
    public static extern int MFCreateAttributes(out IMFAttributes attributes, out uint count);

    [DllImport("mfplat.dll", ExactSpelling = true)]
    public static extern int MFCreateMediaType(out IMFMediaType mediaType);

    // Три параметра (mfreadwrite.h): pMediaSource, pAttributes, ppSourceReader.
    [DllImport("mfreadwrite.dll", ExactSpelling = true)]
    public static extern int MFCreateSourceReaderFromMediaSource(IMFMediaSource source, IntPtr attributes, out IMFSourceReader reader);

    [DllImport("ole32.dll", ExactSpelling = true)]
    public static extern void CoTaskMemFree(IntPtr memory);
}

/// <summary>Атрибуты интерфейса IMFAttributes (порядок методов — mfobjects.h).</summary>
[ComImport]
[Guid("2cd2d921-c447-44a7-a13c-4adabfc247e3")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IMFAttributes
{
    [PreserveSig] int GetItem(ref Guid guidKey, out IntPtr value);

    [PreserveSig] int GetItemType(ref Guid guidKey, out int type);

    [PreserveSig] int CompareItem(ref Guid guidKey, IntPtr value, [MarshalAs(UnmanagedType.Bool)] out bool result);

    [PreserveSig] int Compare(IMFAttributes other, int matchType, [MarshalAs(UnmanagedType.Bool)] out bool result);

    [PreserveSig] int GetUINT32(ref Guid guidKey, out uint value);

    [PreserveSig] int GetUINT64(ref Guid guidKey, out ulong value);

    [PreserveSig] int GetDouble(ref Guid guidKey, out double value);

    [PreserveSig] int GetGUID(ref Guid guidKey, out Guid value);

    [PreserveSig] int GetStringLength(ref Guid guidKey, out uint length);

    [PreserveSig] int GetString(ref Guid guidKey, [MarshalAs(UnmanagedType.LPWStr)] string value, uint size, out uint length);

    [PreserveSig] int GetAllocatedString(ref Guid guidKey, out IntPtr value, out uint length);

    [PreserveSig] int GetBlobSize(ref Guid guidKey, out uint size);

    [PreserveSig] int GetBlob(ref Guid guidKey, [Out] byte[] buffer, uint size, out uint actual);

    [PreserveSig] int GetAllocatedBlob(ref Guid guidKey, out IntPtr buffer, out uint size);

    [PreserveSig] int GetUnknown(ref Guid guidKey, ref Guid iid, out IntPtr value);

    [PreserveSig] int SetItem(ref Guid guidKey, IntPtr value);

    [PreserveSig] int DeleteItem(ref Guid guidKey);

    [PreserveSig] int DeleteAllItems();

    [PreserveSig] int SetUINT32(ref Guid guidKey, uint value);

    [PreserveSig] int SetUINT64(ref Guid guidKey, ulong value);

    [PreserveSig] int SetDouble(ref Guid guidKey, double value);

    [PreserveSig] int SetGUID(ref Guid guidKey, ref Guid value);

    [PreserveSig] int SetString(ref Guid guidKey, [MarshalAs(UnmanagedType.LPWStr)] string value);

    [PreserveSig] int SetBlob(ref Guid guidKey, [In] byte[] value, uint size);

    [PreserveSig] int SetUnknown(ref Guid guidKey, IntPtr value);

    [PreserveSig] int LockStore();

    [PreserveSig] int UnlockStore();

    [PreserveSig] int GetCount(out uint count);

    [PreserveSig] int GetItemByIndex(uint index, out Guid guidKey, out IntPtr value);

    [PreserveSig] int CopyAllItems(IMFAttributes destination);
}

/// <summary>Тип носителя IMFMediaType: методы IMFAttributes и свои (mfobjects.h).</summary>
[ComImport]
[Guid("44ae0fa8-ea31-4109-8d2e-4cae4997c555")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IMFMediaType
{
    [PreserveSig] int GetItem(ref Guid guidKey, out IntPtr value);

    [PreserveSig] int GetItemType(ref Guid guidKey, out int type);

    [PreserveSig] int CompareItem(ref Guid guidKey, IntPtr value, [MarshalAs(UnmanagedType.Bool)] out bool result);

    [PreserveSig] int Compare(IMFAttributes other, int matchType, [MarshalAs(UnmanagedType.Bool)] out bool result);

    [PreserveSig] int GetUINT32(ref Guid guidKey, out uint value);

    [PreserveSig] int GetUINT64(ref Guid guidKey, out ulong value);

    [PreserveSig] int GetDouble(ref Guid guidKey, out double value);

    [PreserveSig] int GetGUID(ref Guid guidKey, out Guid value);

    [PreserveSig] int GetStringLength(ref Guid guidKey, out uint length);

    [PreserveSig] int GetString(ref Guid guidKey, [MarshalAs(UnmanagedType.LPWStr)] string value, uint size, out uint length);

    [PreserveSig] int GetAllocatedString(ref Guid guidKey, out IntPtr value, out uint length);

    [PreserveSig] int GetBlobSize(ref Guid guidKey, out uint size);

    [PreserveSig] int GetBlob(ref Guid guidKey, [Out] byte[] buffer, uint size, out uint actual);

    [PreserveSig] int GetAllocatedBlob(ref Guid guidKey, out IntPtr buffer, out uint size);

    [PreserveSig] int GetUnknown(ref Guid guidKey, ref Guid iid, out IntPtr value);

    [PreserveSig] int SetItem(ref Guid guidKey, IntPtr value);

    [PreserveSig] int DeleteItem(ref Guid guidKey);

    [PreserveSig] int DeleteAllItems();

    [PreserveSig] int SetUINT32(ref Guid guidKey, uint value);

    [PreserveSig] int SetUINT64(ref Guid guidKey, ulong value);

    [PreserveSig] int SetDouble(ref Guid guidKey, double value);

    [PreserveSig] int SetGUID(ref Guid guidKey, ref Guid value);

    [PreserveSig] int SetString(ref Guid guidKey, [MarshalAs(UnmanagedType.LPWStr)] string value);

    [PreserveSig] int SetBlob(ref Guid guidKey, [In] byte[] value, uint size);

    [PreserveSig] int SetUnknown(ref Guid guidKey, IntPtr value);

    [PreserveSig] int LockStore();

    [PreserveSig] int UnlockStore();

    [PreserveSig] int GetCount(out uint count);

    [PreserveSig] int GetItemByIndex(uint index, out Guid guidKey, out IntPtr value);

    [PreserveSig] int CopyAllItems(IMFAttributes destination);

    [PreserveSig] int GetMajorType(out Guid majorType);

    [PreserveSig] int IsCompressedFormat([MarshalAs(UnmanagedType.Bool)] out bool compressed);

    [PreserveSig] int IsEqual(IMFMediaType other, out uint flags);

    [PreserveSig] int GetRepresentation(Guid guidRepresentation, out IntPtr representation);

    [PreserveSig] int FreeRepresentation(Guid guidRepresentation, IntPtr representation);
}

/// <summary>Буфер носителя IMFMediaBuffer (mfobjects.h).</summary>
[ComImport]
[Guid("045fa593-8799-42b8-bc8d-8968c6453507")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IMFMediaBuffer
{
    [PreserveSig] int Lock(out IntPtr buffer, out int maxLength, out int currentLength);

    [PreserveSig] int Unlock();

    [PreserveSig] int GetCurrentLength(out int length);

    [PreserveSig] int SetCurrentLength(int length);

    [PreserveSig] int GetMaxLength(out int length);
}

/// <summary>Образец IMFSample: методы IMFAttributes и свои (mfobjects.h).</summary>
[ComImport]
[Guid("c40a00f2-b93a-4d80-ae8c-5a1c634f58e4")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IMFSample
{
    [PreserveSig] int GetItem(ref Guid guidKey, out IntPtr value);

    [PreserveSig] int GetItemType(ref Guid guidKey, out int type);

    [PreserveSig] int CompareItem(ref Guid guidKey, IntPtr value, [MarshalAs(UnmanagedType.Bool)] out bool result);

    [PreserveSig] int Compare(IMFAttributes other, int matchType, [MarshalAs(UnmanagedType.Bool)] out bool result);

    [PreserveSig] int GetUINT32(ref Guid guidKey, out uint value);

    [PreserveSig] int GetUINT64(ref Guid guidKey, out ulong value);

    [PreserveSig] int GetDouble(ref Guid guidKey, out double value);

    [PreserveSig] int GetGUID(ref Guid guidKey, out Guid value);

    [PreserveSig] int GetStringLength(ref Guid guidKey, out uint length);

    [PreserveSig] int GetString(ref Guid guidKey, [MarshalAs(UnmanagedType.LPWStr)] string value, uint size, out uint length);

    [PreserveSig] int GetAllocatedString(ref Guid guidKey, out IntPtr value, out uint length);

    [PreserveSig] int GetBlobSize(ref Guid guidKey, out uint size);

    [PreserveSig] int GetBlob(ref Guid guidKey, [Out] byte[] buffer, uint size, out uint actual);

    [PreserveSig] int GetAllocatedBlob(ref Guid guidKey, out IntPtr buffer, out uint size);

    [PreserveSig] int GetUnknown(ref Guid guidKey, ref Guid iid, out IntPtr value);

    [PreserveSig] int SetItem(ref Guid guidKey, IntPtr value);

    [PreserveSig] int DeleteItem(ref Guid guidKey);

    [PreserveSig] int DeleteAllItems();

    [PreserveSig] int SetUINT32(ref Guid guidKey, uint value);

    [PreserveSig] int SetUINT64(ref Guid guidKey, ulong value);

    [PreserveSig] int SetDouble(ref Guid guidKey, double value);

    [PreserveSig] int SetGUID(ref Guid guidKey, ref Guid value);

    [PreserveSig] int SetString(ref Guid guidKey, [MarshalAs(UnmanagedType.LPWStr)] string value);

    [PreserveSig] int SetBlob(ref Guid guidKey, [In] byte[] value, uint size);

    [PreserveSig] int SetUnknown(ref Guid guidKey, IntPtr value);

    [PreserveSig] int LockStore();

    [PreserveSig] int UnlockStore();

    [PreserveSig] int GetCount(out uint count);

    [PreserveSig] int GetItemByIndex(uint index, out Guid guidKey, out IntPtr value);

    [PreserveSig] int CopyAllItems(IMFAttributes destination);

    [PreserveSig] int GetSampleFlags(out uint flags);

    [PreserveSig] int SetSampleFlags(uint flags);

    [PreserveSig] int GetSampleTime(out long time);

    [PreserveSig] int SetSampleTime(long time);

    [PreserveSig] int GetSampleDuration(out long duration);

    [PreserveSig] int SetSampleDuration(long duration);

    [PreserveSig] int GetBufferCount(out uint count);

    [PreserveSig] int GetBufferByIndex(uint index, out IMFMediaBuffer buffer);

    [PreserveSig] int ConvertToContiguousBuffer(out IMFMediaBuffer buffer);

    [PreserveSig] int AddBuffer(IMFMediaBuffer buffer);

    [PreserveSig] int RemoveBufferByIndex(uint index);

    [PreserveSig] int RemoveAllBuffers();

    [PreserveSig] int GetTotalLength(out uint length);

    [PreserveSig] int CopyToBuffer(IMFMediaBuffer buffer);
}

/// <summary>Источник IMFActivate: методы IMFAttributes и свои (mfobjects.h).</summary>
[ComImport]
[Guid("7fee9e9a-4a89-47a6-899c-b6a53a70fb67")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IMFActivate
{
    [PreserveSig] int GetItem(ref Guid guidKey, out IntPtr value);

    [PreserveSig] int GetItemType(ref Guid guidKey, out int type);

    [PreserveSig] int CompareItem(ref Guid guidKey, IntPtr value, [MarshalAs(UnmanagedType.Bool)] out bool result);

    [PreserveSig] int Compare(IMFAttributes other, int matchType, [MarshalAs(UnmanagedType.Bool)] out bool result);

    [PreserveSig] int GetUINT32(ref Guid guidKey, out uint value);

    [PreserveSig] int GetUINT64(ref Guid guidKey, out ulong value);

    [PreserveSig] int GetDouble(ref Guid guidKey, out double value);

    [PreserveSig] int GetGUID(ref Guid guidKey, out Guid value);

    [PreserveSig] int GetStringLength(ref Guid guidKey, out uint length);

    [PreserveSig] int GetString(ref Guid guidKey, [MarshalAs(UnmanagedType.LPWStr)] string value, uint size, out uint length);

    [PreserveSig] int GetAllocatedString(ref Guid guidKey, out IntPtr value, out uint length);

    [PreserveSig] int GetBlobSize(ref Guid guidKey, out uint size);

    [PreserveSig] int GetBlob(ref Guid guidKey, [Out] byte[] buffer, uint size, out uint actual);

    [PreserveSig] int GetAllocatedBlob(ref Guid guidKey, out IntPtr buffer, out uint size);

    [PreserveSig] int GetUnknown(ref Guid guidKey, ref Guid iid, out IntPtr value);

    [PreserveSig] int SetItem(ref Guid guidKey, IntPtr value);

    [PreserveSig] int DeleteItem(ref Guid guidKey);

    [PreserveSig] int DeleteAllItems();

    [PreserveSig] int SetUINT32(ref Guid guidKey, uint value);

    [PreserveSig] int SetUINT64(ref Guid guidKey, ulong value);

    [PreserveSig] int SetDouble(ref Guid guidKey, double value);

    [PreserveSig] int SetGUID(ref Guid guidKey, ref Guid value);

    [PreserveSig] int SetString(ref Guid guidKey, [MarshalAs(UnmanagedType.LPWStr)] string value);

    [PreserveSig] int SetBlob(ref Guid guidKey, [In] byte[] value, uint size);

    [PreserveSig] int SetUnknown(ref Guid guidKey, IntPtr value);

    [PreserveSig] int LockStore();

    [PreserveSig] int UnlockStore();

    [PreserveSig] int GetCount(out uint count);

    [PreserveSig] int GetItemByIndex(uint index, out Guid guidKey, out IntPtr value);

    [PreserveSig] int CopyAllItems(IMFAttributes destination);

    [PreserveSig] int ActivateObject(ref Guid iid, out IntPtr instance);

    [PreserveSig] int ShutdownObject();

    [PreserveSig] int DetachObject();
}

/// <summary>
/// Источник мультимедиа IMFMediaSource (mfidl.h). Порядок слотов взят из
/// IMFMediaSourceVtbl: GetEvent, BeginGetEvent, EndGetEvent, QueueEvent,
/// GetCharacteristics, CreatePresentationDescriptor, Start, Stop, Pause, Shutdown.
/// Методы IMFMediaEvent (GetType, GetExtendedType, GetStatus, GetValue) в этот
/// интерфейс не входят: IMFMediaEventGenerator наследует IUnknown, а не
/// IMFAttributes, поэтому таблица vtable содержит только эти десять методов.
/// </summary>
[ComImport]
[Guid("279a808d-aec7-40c8-9c6b-a6b492c78a66")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IMFMediaSource
{
    [PreserveSig] int GetEvent(uint flags, out IntPtr mediaEvent);

    [PreserveSig] int BeginGetEvent(IntPtr callback, IntPtr state);

    [PreserveSig] int EndGetEvent(IntPtr result, out IntPtr mediaEvent);

    [PreserveSig] int QueueEvent(int eventType, ref Guid extendedType, int status, IntPtr value);

    [PreserveSig] int GetCharacteristics(out uint characteristics);

    [PreserveSig] int CreatePresentationDescriptor(out IntPtr descriptor);

    [PreserveSig] int Start(IntPtr descriptor, IntPtr timeFormat, IntPtr startPosition);

    [PreserveSig] int Stop();

    [PreserveSig] int Pause();

    [PreserveSig] int Shutdown();
}

/// <summary>Читатель источника IMFSourceReader (mfreadwrite.h).</summary>
[ComImport]
[Guid("70ae66f2-c809-4e4f-8915-bdcb406b7993")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IMFSourceReader
{
    [PreserveSig] int GetStreamSelection(uint streamIndex, [MarshalAs(UnmanagedType.Bool)] out bool selected);

    [PreserveSig] int SetStreamSelection(uint streamIndex, [MarshalAs(UnmanagedType.Bool)] bool selected);

    [PreserveSig] int GetNativeMediaType(uint streamIndex, uint mediaTypeIndex, out IMFMediaType mediaType);

    [PreserveSig] int GetCurrentMediaType(uint streamIndex, out IMFMediaType mediaType);

    [PreserveSig] int SetCurrentMediaType(uint streamIndex, IntPtr reserved, IMFMediaType mediaType);

    [PreserveSig] int SetCurrentPosition(ref Guid timeFormat, IntPtr position);

    [PreserveSig] int ReadSample(
        uint streamIndex,
        uint controlFlags,
        out uint actualStreamIndex,
        out uint streamFlags,
        out long timestamp,
        out IMFSample sample);

    [PreserveSig] int Flush(uint streamIndex);

    [PreserveSig] int GetServiceForStream(uint streamIndex, ref Guid service, ref Guid iid, out IntPtr instance);

    [PreserveSig] int GetPresentationAttribute(uint streamIndex, ref Guid attribute, out IntPtr value);
}
