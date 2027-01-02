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
        private const int ErrorSharingViolation = 32;
        private const int ErrorLockViolation = 33;

        private const int UnixReadOnly = 0;
        private const int UnixWriteOnly = 1;
        private const int UnixReadWrite = 2;
        private const int UnixCreateMode = 0x180; // 0o600
        private const int UnixEperm = 1;
        private const int UnixEnoent = 2;
        private const int UnixEintr = 4;
        private const int UnixEacces = 13;
        private const int UnixEnotdir = 20;
        private const int UnixEmlink = 31;
        private const int UnixEftype = 79;
        private const int UnixFSetFd = 2;
        private const int UnixFdCloExec = 1;
        private const int UnixLockSh = 1;
        private const int UnixLockEx = 2;
        private const int UnixLockNb = 4;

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

        internal static bool IsLockContention(IOException exception)
        {
            if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            {
                return (exception.HResult & unchecked((int)0xFFFF0000)) == unchecked((int)0x80070000) &&
                       (exception.HResult & 0xFFFF) is ErrorSharingViolation or ErrorLockViolation;
            }

            if (RuntimeInformation.IsOSPlatform(OSPlatform.Linux))
                return exception.HResult is 11 or UnixEacces; // EAGAIN / EWOULDBLOCK = 11 on Linux

            return exception.HResult is 35 or UnixEacces; // EAGAIN / EWOULDBLOCK = 35 on macOS / BSD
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
                return OpenUnixLockStream(lockPath, mode, access, share, bufferSize);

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

        private static FileStream OpenUnixLockStream(
            string lockPath,
            FileMode mode,
            FileAccess access,
            FileShare share,
            int bufferSize)
        {
            Refuse(lockPath);

            var accessFlags = access switch
            {
                FileAccess.Read => UnixReadOnly,
                FileAccess.Write => UnixWriteOnly,
                FileAccess.ReadWrite => UnixReadWrite,
                _ => throw new ArgumentOutOfRangeException(nameof(access), access, null),
            };
            var create = mode switch
            {
                FileMode.Open => false,
                FileMode.OpenOrCreate => true,
                _ => throw new ArgumentOutOfRangeException(nameof(mode), mode, null),
            };

            GetUnixOpenFlags(out var oCreat, out var oNoFollow, out var oCloExec);
            var flags = accessFlags | oNoFollow | oCloExec | (create ? oCreat : 0);

            int fd;
            while (true)
            {
                fd = CallUnixOpen(lockPath, flags, create);
                if (fd >= 0)
                    break;

                var err = Marshal.GetLastWin32Error();
                if (err == UnixEintr)
                    continue;
                if (IsUnixLinkErrno(err))
                    throw new CultStoreLinkedException(lockPath);
                throw MapUnixOpenError(err, lockPath);
            }

            var safeHandle = new SafeFileHandle(new IntPtr(fd), ownsHandle: true);
            try
            {
                if (oCloExec == 0)
                    _ = UnixFcntl(fd, UnixFSetFd, UnixFdCloExec);

                var lockOp = (share == FileShare.None ? UnixLockEx : UnixLockSh) | UnixLockNb;
                while (UnixFlock(fd, lockOp) != 0)
                {
                    var err = Marshal.GetLastWin32Error();
                    if (err == UnixEintr)
                        continue;
                    throw new IOException(new Win32Exception(err).Message, err);
                }

                return new FileStream(safeHandle, access, bufferSize);
            }
            catch
            {
                safeHandle.Dispose();
                throw;
            }
        }

        private static int CallUnixOpen(string path, int flags, bool create)
        {
            if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX) &&
                RuntimeInformation.ProcessArchitecture == Architecture.Arm64)
            {
                return create
                    ? UnixOpenMacArm64(path, flags, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, UnixCreateMode)
                    : UnixOpen2(path, flags);
            }

            return create ? UnixOpen3(path, flags, UnixCreateMode) : UnixOpen2(path, flags);
        }

        private static readonly OSPlatform FreeBsdPlatform = OSPlatform.Create("FREEBSD");

        private static void GetUnixOpenFlags(out int oCreat, out int oNoFollow, out int oCloExec)
        {
            if (RuntimeInformation.IsOSPlatform(OSPlatform.Linux))
            {
                oCreat = 0x40; // 0100
                oCloExec = 0x80000; // 02000000
                oNoFollow = RuntimeInformation.ProcessArchitecture switch
                {
                    Architecture.Arm64 or Architecture.Arm or (Architecture)7 or (Architecture)8 => 0x8000, // 0100000 (arm64, arm, armv6, ppc64le)
                    _ => 0x20000, // 0400000 (x86_64, x86, riscv64, loongarch64, s390x)
                };
                return;
            }

            if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
            {
                oCreat = 0x0200;
                oNoFollow = 0x0100;
                oCloExec = 0x01000000;
                return;
            }

            if (RuntimeInformation.IsOSPlatform(FreeBsdPlatform))
            {
                oCreat = 0x0200;
                oNoFollow = 0x0100;
                oCloExec = 0x00100000;
                return;
            }

            // NetBSD / OpenBSD fallback
            oCreat = 0x0200;
            oNoFollow = 0x0100;
            oCloExec = 0;
        }

        private static bool IsUnixLinkErrno(int err)
        {
            if (RuntimeInformation.IsOSPlatform(OSPlatform.Linux))
                return err == 40; // ELOOP
            if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX) || RuntimeInformation.IsOSPlatform(FreeBsdPlatform))
                return err is 62 or UnixEmlink; // ELOOP | EMLINK
            return err is 62 or UnixEmlink or UnixEftype; // ELOOP | EMLINK | EFTYPE (NetBSD)
        }

        private static Exception MapUnixOpenError(int err, string path) => err switch
        {
            UnixEnoent => new FileNotFoundException(new Win32Exception(err).Message, path),
            UnixEnotdir => new DirectoryNotFoundException(new Win32Exception(err).Message),
            UnixEacces or UnixEperm => new UnauthorizedAccessException(new Win32Exception(err).Message),
            _ => new IOException(new Win32Exception(err).Message, err),
        };

        [DllImport("libc", EntryPoint = "open", CharSet = CharSet.Ansi, SetLastError = true)]
        private static extern int UnixOpen2(string path, int flags);

        [DllImport("libc", EntryPoint = "open", CharSet = CharSet.Ansi, SetLastError = true)]
        private static extern int UnixOpen3(string path, int flags, int mode);

        // On Apple Silicon (arm64 macOS), variadic arguments in open(path, flags, ...) are passed on the stack rather than x2.
        [DllImport("libc", EntryPoint = "open", CharSet = CharSet.Ansi, SetLastError = true)]
        private static extern int UnixOpenMacArm64(
            string path,
            int flags,
            IntPtr r2,
            IntPtr r3,
            IntPtr r4,
            IntPtr r5,
            IntPtr r6,
            IntPtr r7,
            int mode);

        [DllImport("libc", EntryPoint = "flock", SetLastError = true)]
        private static extern int UnixFlock(int fd, int operation);

        [DllImport("libc", EntryPoint = "fcntl", SetLastError = true)]
        private static extern int UnixFcntl(int fd, int cmd, int arg);
    }
}
