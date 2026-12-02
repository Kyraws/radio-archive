using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace RadioArchive;

[SupportedOSPlatform("windows")]
internal static class RecordingFiles
{
    private const FileAttributes UnsafeAttributes =
        FileAttributes.ReparsePoint | FileAttributes.Offline | FileAttributes.Device;

    internal static string OpenRoot(string directory)
    {
        for (var entry = new DirectoryInfo(directory); entry is not null; entry = entry.Parent)
            if ((entry.Attributes & UnsafeAttributes) != 0)
                throw new IOException("The recording directory crosses a reparse point or an offline folder.");

        using var root = CreateFile(directory, 0x80, FileShare.ReadWrite | FileShare.Delete,
            IntPtr.Zero, 3, 0x02000000, IntPtr.Zero);
        if (root.IsInvalid)
            throw WindowsError();
        var finalPath = FinalPath(root);
        if (!string.Equals(finalPath, @"\\?\" + directory, StringComparison.OrdinalIgnoreCase))
            throw new IOException("The recording directory resolved to a different location.");
        return finalPath;
    }

    internal static FileStream Open(ArchiveOptions options, string root, string relative, out FileVersion version)
    {
        if (Path.IsPathRooted(relative) || relative.Contains(':') ||
            relative.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                .Any(part => part is "." or ".." or ""))
            throw new IOException("Invalid recording path.");

        var path = Path.Combine(options.RecordingDirectory, relative);
        var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete,
            bufferSize: 64 * 1024, FileOptions.Asynchronous);
        try
        {
            if (!string.Equals(FinalPath(stream.SafeFileHandle), root + "\\" + relative, StringComparison.Ordinal))
                throw new IOException("The recording resolved to a different location.");
            if (!GetFileInformationByHandle(stream.SafeFileHandle, out var info) ||
                !GetFileInformationByHandleEx(stream.SafeFileHandle, 0, out var basic, Marshal.SizeOf<BasicInfo>()))
                throw WindowsError();
            if (info.Links != 1 || (info.Attributes & (UnsafeAttributes | FileAttributes.Directory)) != 0)
                throw new IOException("The recording is a link or is unavailable.");
            var identity = FormattableString.Invariant($"{info.Volume:X8}{info.IndexHigh:X8}{info.IndexLow:X8}{basic.Created:X16}");
            var id = Digest(identity);
            var length = ((long)info.SizeHigh << 32) | info.SizeLow;
            version = new FileVersion(id, Digest(FormattableString.Invariant($"{identity}:{length}:{basic.Written}:{basic.Changed}")),
                length, DateTimeOffset.FromFileTime(basic.Written).ToUniversalTime());
            return stream;
        }
        catch
        {
            stream.Dispose();
            throw;
        }
    }

    private static string Digest(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();

    private static string FinalPath(SafeFileHandle handle)
    {
        var buffer = new StringBuilder(512);
        var length = GetFinalPathNameByHandle(handle, buffer, (uint)buffer.Capacity, 0);
        if (length >= buffer.Capacity)
        {
            buffer.EnsureCapacity(checked((int)length + 1));
            length = GetFinalPathNameByHandle(handle, buffer, (uint)buffer.Capacity, 0);
        }
        if (length == 0 || length >= buffer.Capacity)
            throw WindowsError();
        return buffer.ToString();
    }

    private static IOException WindowsError() => new(new Win32Exception(Marshal.GetLastWin32Error()).Message);

    [StructLayout(LayoutKind.Sequential)]
    private struct FileInfo
    {
        public FileAttributes Attributes;
        public System.Runtime.InteropServices.ComTypes.FILETIME Created, Accessed, Written;
        public uint Volume, SizeHigh, SizeLow, Links, IndexHigh, IndexLow;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BasicInfo
    {
        public long Created, Accessed, Written, Changed;
        public uint Attributes;
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFile(string path, uint access, FileShare share,
        IntPtr security, uint disposition, uint flags, IntPtr template);

    [DllImport("kernel32.dll", EntryPoint = "GetFinalPathNameByHandleW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetFinalPathNameByHandle(SafeFileHandle handle, StringBuilder path, uint capacity, uint flags);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle handle, out FileInfo info);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle handle, int informationClass, out BasicInfo info, int size);
}

internal sealed record FileVersion(string Id, string Token, long Bytes, DateTimeOffset Modified);
