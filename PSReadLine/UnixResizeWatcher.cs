/********************************************************************++
Copyright (c) Microsoft Corporation.  All rights reserved.
--********************************************************************/

using System;
using System.Runtime.InteropServices;
using System.Threading;

namespace Microsoft.PowerShell.Internal
{
    internal enum UnixWaitResult
    {
        InputAvailable,
        Resize,
        Shutdown,
    }

    /// <summary>
    /// Watches for Unix SIGWINCH terminal resize signals while waiting for stdin input via poll(2).
    /// Blocking in poll(2) before calling Console.ReadKey() keeps .NET's internal StdInReader lock
    /// unheld while idle, so the main pipeline thread can safely query cursor coordinates and redraw
    /// the prompt immediately on resize without hitting dotnet/runtime#34239.
    /// </summary>
    internal sealed class UnixResizeWatcher : IDisposable
    {
        private const int StdinFd = 0;
        private const short POLLIN = 0x0001;
        private const int EINTR = 4;
        private const int ResizeDebounceMs = 25;

        [StructLayout(LayoutKind.Sequential)]
        private struct PollFd
        {
            public int fd;
            public short events;
            public short revents;
        }

        [UnmanagedFunctionPointer(CallingConvention.Cdecl, SetLastError = true)]
        private delegate int PipeDelegate([Out] int[] pipefd);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl, SetLastError = true)]
        private delegate int PollDelegate([In, Out] PollFd[] fds, uint nfds, int timeout);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl, SetLastError = true)]
        private delegate IntPtr ReadDelegate(int fd, [Out] byte[] buf, IntPtr count);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl, SetLastError = true)]
        private delegate IntPtr WriteDelegate(int fd, [In] byte[] buf, IntPtr count);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl, SetLastError = true)]
        private delegate int CloseDelegate(int fd);

        private readonly PollDelegate _poll;
        private readonly ReadDelegate _read;
        private readonly WriteDelegate _write;
        private readonly CloseDelegate _close;
        private readonly PosixSignalRegistration _sigWinchRegistration;
        private readonly Timer _debounceTimer;
        private readonly byte[] _wakeByte = new byte[] { 1 };
        private readonly byte[] _drainBuf = new byte[1];
        private readonly PollFd[] _waitFds = new PollFd[2];
        private readonly PollFd[] _pipeCheckFd = new PollFd[1];

        private int _pipeReadFd;
        private int _pipeWriteFd;
        private int _pipeSignaled;
        private int _resizePending;
        private int _shutdown;

        private UnixResizeWatcher(
            PollDelegate poll,
            ReadDelegate read,
            WriteDelegate write,
            CloseDelegate close,
            int readFd,
            int writeFd)
        {
            _poll = poll;
            _read = read;
            _write = write;
            _close = close;
            _pipeReadFd = readFd;
            _pipeWriteFd = writeFd;

            _debounceTimer = new Timer(_ =>
            {
                if (Volatile.Read(ref _shutdown) != 0)
                {
                    return;
                }

                Interlocked.Exchange(ref _resizePending, 1);
                SignalPipe();
            }, null, Timeout.Infinite, Timeout.Infinite);

            _sigWinchRegistration = PosixSignalRegistration.Create(PosixSignal.SIGWINCH, _ =>
            {
                if (Volatile.Read(ref _shutdown) != 0)
                {
                    return;
                }

                try
                {
                    _debounceTimer.Change(ResizeDebounceMs, Timeout.Infinite);
                }
                catch (ObjectDisposedException)
                {
                }
            });
        }

        internal static UnixResizeWatcher TryCreate()
        {
            if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            {
                return null;
            }

            try
            {
                if (!TryResolveLibc(out PipeDelegate pipe, out PollDelegate poll, out ReadDelegate read, out WriteDelegate write, out CloseDelegate close))
                {
                    return null;
                }

                var fds = new int[2];
                if (pipe(fds) != 0)
                {
                    return null;
                }

                try
                {
                    return new UnixResizeWatcher(poll, read, write, close, fds[0], fds[1]);
                }
                catch
                {
                    close(fds[0]);
                    close(fds[1]);
                    return null;
                }
            }
            catch
            {
                return null;
            }
        }

        private static bool TryResolveLibc(
            out PipeDelegate pipe,
            out PollDelegate poll,
            out ReadDelegate read,
            out WriteDelegate write,
            out CloseDelegate close)
        {
            pipe = null;
            poll = null;
            read = null;
            write = null;
            close = null;

            // First try the main program global symbol table (already links libc on Linux/NixOS/macOS).
            if (TryBindExports(NativeLibrary.GetMainProgramHandle(), out pipe, out poll, out read, out write, out close))
            {
                return true;
            }

            string[] candidates = RuntimeInformation.IsOSPlatform(OSPlatform.OSX)
                ? new[] { "/usr/lib/libSystem.B.dylib", "libSystem.dylib" }
                : new[] { "libc.so.6", "libc.musl-x86_64.so.1", "libc.musl-aarch64.so.1", "libc" };

            foreach (string name in candidates)
            {
                if (NativeLibrary.TryLoad(name, out IntPtr handle) &&
                    TryBindExports(handle, out pipe, out poll, out read, out write, out close))
                {
                    return true;
                }
            }

            return false;
        }

        private static bool TryBindExports(
            IntPtr handle,
            out PipeDelegate pipe,
            out PollDelegate poll,
            out ReadDelegate read,
            out WriteDelegate write,
            out CloseDelegate close)
        {
            pipe = null;
            poll = null;
            read = null;
            write = null;
            close = null;

            if (handle == IntPtr.Zero)
            {
                return false;
            }

            if (!NativeLibrary.TryGetExport(handle, "pipe", out IntPtr pipePtr) ||
                !NativeLibrary.TryGetExport(handle, "poll", out IntPtr pollPtr) ||
                !NativeLibrary.TryGetExport(handle, "read", out IntPtr readPtr) ||
                !NativeLibrary.TryGetExport(handle, "write", out IntPtr writePtr) ||
                !NativeLibrary.TryGetExport(handle, "close", out IntPtr closePtr))
            {
                return false;
            }

            pipe = Marshal.GetDelegateForFunctionPointer<PipeDelegate>(pipePtr);
            poll = Marshal.GetDelegateForFunctionPointer<PollDelegate>(pollPtr);
            read = Marshal.GetDelegateForFunctionPointer<ReadDelegate>(readPtr);
            write = Marshal.GetDelegateForFunctionPointer<WriteDelegate>(writePtr);
            close = Marshal.GetDelegateForFunctionPointer<CloseDelegate>(closePtr);
            return true;
        }

        private void SignalPipe()
        {
            if (Interlocked.Exchange(ref _pipeSignaled, 1) == 0)
            {
                int fd = Volatile.Read(ref _pipeWriteFd);
                if (fd >= 0)
                {
                    _write(fd, _wakeByte, (IntPtr)1);
                }
            }
        }

        private void DrainPipe()
        {
            int fd = Volatile.Read(ref _pipeReadFd);
            if (fd >= 0)
            {
                _read(fd, _drainBuf, (IntPtr)1);
            }
            Interlocked.Exchange(ref _pipeSignaled, 0);
        }

        private void DrainPipeIfReady()
        {
            int fd = Volatile.Read(ref _pipeReadFd);
            if (fd < 0)
            {
                return;
            }

            _pipeCheckFd[0].fd = fd;
            _pipeCheckFd[0].events = POLLIN;
            _pipeCheckFd[0].revents = 0;

            if (_poll(_pipeCheckFd, 1, 0) > 0 && (_pipeCheckFd[0].revents & POLLIN) != 0)
            {
                DrainPipe();
            }
        }

        internal void ResetPending()
        {
            Interlocked.Exchange(ref _resizePending, 0);
            DrainPipeIfReady();
        }

        internal void SignalShutdown()
        {
            Volatile.Write(ref _shutdown, 1);
            SignalPipe();
        }

        internal UnixWaitResult WaitForInputOrResize()
        {
            while (true)
            {
                if (Volatile.Read(ref _shutdown) != 0)
                {
                    return UnixWaitResult.Shutdown;
                }

                if (Interlocked.Exchange(ref _resizePending, 0) != 0)
                {
                    DrainPipeIfReady();
                    return UnixWaitResult.Resize;
                }

                _waitFds[0].fd = StdinFd;
                _waitFds[0].events = POLLIN;
                _waitFds[0].revents = 0;

                _waitFds[1].fd = _pipeReadFd;
                _waitFds[1].events = POLLIN;
                _waitFds[1].revents = 0;

                int rc = _poll(_waitFds, 2, -1);
                if (rc < 0)
                {
                    int err = Marshal.GetLastWin32Error();
                    if (err == EINTR)
                    {
                        continue;
                    }

                    // Unexpected poll failure: fall back to Console.ReadKey() so we never busy-spin.
                    return UnixWaitResult.InputAvailable;
                }

                if (Volatile.Read(ref _shutdown) != 0)
                {
                    return UnixWaitResult.Shutdown;
                }

                // Always prioritize stdin events (including POLLHUP/POLLERR so Console.ReadKey handles EOF).
                if (_waitFds[0].revents != 0)
                {
                    if ((_waitFds[1].revents & POLLIN) != 0)
                    {
                        DrainPipe();
                    }
                    return UnixWaitResult.InputAvailable;
                }

                if ((_waitFds[1].revents & POLLIN) != 0)
                {
                    DrainPipe();
                    if (Volatile.Read(ref _shutdown) != 0)
                    {
                        return UnixWaitResult.Shutdown;
                    }
                    if (Interlocked.Exchange(ref _resizePending, 0) != 0)
                    {
                        return UnixWaitResult.Resize;
                    }
                }
            }
        }

        public void Dispose()
        {
            SignalShutdown();
            _sigWinchRegistration?.Dispose();
            _debounceTimer?.Dispose();

            int r = Interlocked.Exchange(ref _pipeReadFd, -1);
            if (r >= 0) _close(r);

            int w = Interlocked.Exchange(ref _pipeWriteFd, -1);
            if (w >= 0) _close(w);
        }
    }
}
