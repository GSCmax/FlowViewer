using System.Runtime.InteropServices;

namespace FlowViewer.Core.Archive;

// The 7-Zip SDK uses IUnknown-based interfaces and PROPVARIANTs on Windows.
internal static class SevenZipNative
{
    private static readonly Lazy<CreateObject> Factory = new(() =>
    {
        string path = Path.Combine(AppContext.BaseDirectory, "7z.dll");
        var module = NativeLibrary.Load(path);
        return Marshal.GetDelegateForFunctionPointer<CreateObject>(NativeLibrary.GetExport(module, "CreateObject"));
    });

    public const int Abort = unchecked((int)0x80004004);
    public const int Fail = unchecked((int)0x80004005);

    public static INativeArchive Create(byte format)
    {
        Guid classId = new(0x23170F69, 0x40C1, 0x278A, 0x10, 0, 0, 1, 0x10, format, 0, 0);
        Guid interfaceId = typeof(INativeArchive).GUID;
        int result = Factory.Value(ref classId, ref interfaceId, out nint pointer);
        Marshal.ThrowExceptionForHR(result);
        try { return (INativeArchive)Marshal.GetObjectForIUnknown(pointer); }
        finally { Marshal.Release(pointer); }
    }

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int CreateObject(ref Guid classId, ref Guid interfaceId, out nint instance);

    [DllImport("ole32.dll")]
    public static extern int PropVariantClear(ref PropVariant value);
}

[StructLayout(LayoutKind.Explicit, Size = 24)]
internal struct PropVariant
{
    [FieldOffset(0)] public ushort Type;
    [FieldOffset(8)] public nint Pointer;
    [FieldOffset(8)] public ulong Unsigned;

    public readonly bool Boolean => Type == 11 && (ushort)Unsigned != 0;
    public readonly ulong Number => Type is 19 or 21 ? Unsigned : 0;
    public readonly string Text => Type == 8 ? Marshal.PtrToStringBSTR(Pointer) : "";
}

internal enum ArchiveProperty : uint
{
    Path = 3, IsDirectory = 6, Size = 7, Solid = 13, Encrypted = 15, ErrorFlags = 71
}

[ComImport, Guid("23170F69-40C1-278A-0000-000600600000"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface INativeArchive
{
    [PreserveSig] int Open(IArchiveStream stream, ref ulong maxCheckPosition, IOpenCallback callback);
    [PreserveSig] int Close();
    [PreserveSig] int GetNumberOfItems(out uint count);
    [PreserveSig] int GetProperty(uint index, ArchiveProperty property, ref PropVariant value);
    [PreserveSig] int Extract(ref uint index, uint count, int testMode, IExtractCallback callback);
    [PreserveSig] int GetArchiveProperty(ArchiveProperty property, ref PropVariant value);
}

[ComImport, Guid("23170F69-40C1-278A-0000-000600030000"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IArchiveProperties
{
    [PreserveSig] int SetProperties(ref nint name, ref PropVariant value, uint count);
}

[ComImport, Guid("23170F69-40C1-278A-0000-000300030000"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IArchiveStream
{
    [PreserveSig] int Read(nint buffer, uint size, nint processedSize);
    [PreserveSig] int Seek(long offset, uint origin, nint newPosition);
}

[ComImport, Guid("23170F69-40C1-278A-0000-000300020000"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IArchiveOutput
{
    [PreserveSig] int Write(nint buffer, uint size, nint processedSize);
}

[ComImport, Guid("23170F69-40C1-278A-0000-000600100000"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IOpenCallback
{
    [PreserveSig] int SetTotal(nint files, nint bytes);
    [PreserveSig] int SetCompleted(nint files, nint bytes);
}

[ComImport, Guid("23170F69-40C1-278A-0000-000600200000"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IExtractCallback
{
    [PreserveSig] int SetTotal(ulong total);
    [PreserveSig] int SetCompleted(nint completed);
    [PreserveSig] int GetStream(uint index, [MarshalAs(UnmanagedType.Interface)] out IArchiveOutput? stream, int mode);
    [PreserveSig] int PrepareOperation(int mode);
    [PreserveSig] int SetOperationResult(int result);
}

[ComImport, Guid("23170F69-40C1-278A-0000-000500100000"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IArchivePassword
{
    [PreserveSig] int CryptoGetTextPassword(out nint password);
}
