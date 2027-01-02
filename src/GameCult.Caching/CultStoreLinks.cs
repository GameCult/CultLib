using System;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace GameCult.Caching
{
    // The one decision on whether a store-owned file is a link, shared by every store kind that replaces files.
    internal static class CultStoreLinks
    {
        private const uint GenericRead = 0x80000000;
        private const uint GenericWrite = 0x40000000;
        private const uint OpenExisting = 3;
        private const uint OpenAlways = 4;
        private const uint FileAttributeNormal = 0x80;
        private const uint FileAttributeReparsePoint = 0x0400;
        private const uint FileFlagOpenReparsePoint = 0x00200000;
        private const uint FileFlagWriteThrough = 0x80000000;
        private const int ErrorFileNotFound = 2;
        private const int ErrorPathNotFound = 3;
        private const int ErrorAccessDenied = 5;

        // A path with nothing at it reports no attributes at all (-1). Any reparse point counts as a link, whether or not its
        // target is there.
        internal static bool IsLink(string path)
        {
            var probePath = RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ? WindowsExtendedPath(path) : path;
            var attributes = new FileInfo(probePath).Attributes;
            return (int)attributes != -1 && (attributes & FileAttributes.ReparsePoint) != 0;
        }

        internal static void Refuse(string path)
        {
            if (IsLink(path))
                throw new CultStoreLinkedException(path);
        }

        internal static void RefuseHandle(SafeFileHandle handle, string path)
        {
            if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            {
                Refuse(path);
                return;
            }

            if (!GetFileInformationByHandle(handle, out var info))
            {
                var err = Marshal.GetLastWin32Error();
                throw new IOException(new Win32Exception(err).Message, HResultFromWin32(err));
            }

            if ((info.FileAttributes & FileAttributeReparsePoint) != 0)
                throw new CultStoreLinkedException(path);
        }

        internal static FileStream OpenLockStream(
            string lockPath,
            FileMode mode,
            FileAccess access,
            FileShare share,
            int bufferSize,
            FileOptions options)
        {
            if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            {
                var stream = new FileStream(lockPath, mode, access, share, bufferSize, options);
                try
                {
                    Refuse(lockPath);
                    return stream;
                }
                catch
                {
                    stream.Dispose();
                    throw;
                }
            }

            var extPath = WindowsExtendedPath(lockPath);
            var desiredAccess = access switch
            {
                FileAccess.Read => GenericRead,
                FileAccess.Write => GenericWrite,
                FileAccess.ReadWrite => GenericRead | GenericWrite,
                _ => throw new ArgumentOutOfRangeException(nameof(access), access, null),
            };
            var creationDisposition = mode switch
            {
                FileMode.Open => OpenExisting,
                FileMode.OpenOrCreate => OpenAlways,
                _ => throw new ArgumentOutOfRangeException(nameof(mode), mode, null),
            };
            var shareMode = (uint)(share & (FileShare.Read | FileShare.Write | FileShare.Delete));
            var flags = FileAttributeNormal | FileFlagOpenReparsePoint | ((options & FileOptions.WriteThrough) != 0 ? FileFlagWriteThrough : 0u);

            var rawHandle = CreateFileW(extPath, desiredAccess, shareMode, IntPtr.Zero, creationDisposition, flags, IntPtr.Zero);
            if (rawHandle == new IntPtr(-1))
            {
                var err = Marshal.GetLastWin32Error();
                if (err == ErrorAccessDenied)
                    Refuse(lockPath);
                throw MapWin32OpenError(err, lockPath);
            }

            var safeHandle = new SafeFileHandle(rawHandle, ownsHandle: true);
            try
            {
                RefuseHandle(safeHandle, lockPath);
                return new FileStream(safeHandle, access, bufferSize);
            }
            catch
            {
                safeHandle.Dispose();
                throw;
            }
        }

        private static string WindowsExtendedPath(string path)
        {
            var full = Path.GetFullPath(path);
            if (full.StartsWith(@"\\?\", StringComparison.Ordinal) || full.StartsWith(@"\\.\", StringComparison.Ordinal))
                return full;
            if (full.StartsWith(@"\\", StringComparison.Ordinal))
                return string.Concat(@"\\?\UNC\", full.Substring(2));
            return string.Concat(@"\\?\", full);
        }

        private static Exception MapWin32OpenError(int err, string path) => err switch
        {
            ErrorFileNotFound => new FileNotFoundException(new Win32Exception(err).Message, path),
            ErrorPathNotFound => new DirectoryNotFoundException(new Win32Exception(err).Message),
            ErrorAccessDenied => new UnauthorizedAccessException(new Win32Exception(err).Message),
            _ => new IOException(new Win32Exception(err).Message, HResultFromWin32(err)),
        };

        private static int HResultFromWin32(int err) => unchecked((int)(0x80070000 | (uint)err));

        [StructLayout(LayoutKind.Sequential)]
        private struct ByHandleFileInformation
        {
            public uint FileAttributes;
            public uint CreationTimeLow;
            public uint CreationTimeHigh;
            public uint LastAccessTimeLow;
            public uint LastAccessTimeHigh;
            public uint LastWriteTimeLow;
            public uint LastWriteTimeHigh;
            public uint VolumeSerialNumber;
            public uint FileSizeHigh;
            public uint FileSizeLow;
            public uint NumberOfLinks;
            public uint FileIndexHigh;
            public uint FileIndexLow;
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr CreateFileW(
            string fileName,
            uint access,
            uint share,
            IntPtr security,
            uint disposition,
            uint flags,
            IntPtr template);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetFileInformationByHandle(
            SafeFileHandle hFile,
            out ByHandleFileInformation lpFileInformation);
    }
}
