// Licensed under the MIT license. See LICENSE file in the project root for full license information.

namespace Pty.Net.Windows
{
    using System;
    using System.Collections.Generic;
    using System.IO;
    using System.Runtime.InteropServices;
    using static Pty.Net.Windows.NativeMethods;

    /// <summary>
    /// Pseudoconsole calls bound exclusively to the packaged conpty.dll.
    /// </summary>
    internal sealed class ConPtyApi
    {
        /// <summary>The executable a bundled conpty.dll starts. It looks beside itself first.</summary>
        internal const string HostExecutableName = "OpenConsole.exe";

        // A loaded library is kept for the life of the process: pseudoconsoles created through it
        // may be closed at any later time, including during shutdown.
        private static readonly Dictionary<string, ConPtyApi> Loaded = new(StringComparer.OrdinalIgnoreCase);

        [UnmanagedFunctionPointer(CallingConvention.Winapi)]
        private delegate int CreatePseudoConsoleDelegate(Coord size, IntPtr input, IntPtr output, uint flags, out IntPtr handle);

        [UnmanagedFunctionPointer(CallingConvention.Winapi)]
        private delegate int ResizePseudoConsoleDelegate(IntPtr handle, Coord size);

        [UnmanagedFunctionPointer(CallingConvention.Winapi)]
        private delegate void ClosePseudoConsoleDelegate(IntPtr handle);

        /// <summary>Require both files on every launch, even when the DLL is cached.</summary>
        /// <remarks>
        /// OpenConsole.exe is checked here, before the library is asked for anything: a conpty.dll
        /// that cannot find it starts conhost.exe and still reports success, which would leave
        /// the caller believing it has the pass-through host.
        /// </remarks>
        internal static ConPtyApi? TryLoadBundled(string libraryPath, out string? failure)
        {
            try
            {
                // Never a search: a relative path or bare name could resolve against the working
                // directory, which is usually the repository the terminal was opened for.
                if (string.IsNullOrWhiteSpace(libraryPath) || !Path.IsPathFullyQualified(libraryPath))
                {
                    failure = "the console host path is not an absolute path";
                    return null;
                }

                string fullPath = Path.GetFullPath(libraryPath);
                if (!File.Exists(fullPath))
                {
                    failure = $"{Path.GetFileName(fullPath)} was not found at {fullPath}";
                    return null;
                }

                string hostPath = Path.Combine(Path.GetDirectoryName(fullPath)!, HostExecutableName);
                if (!File.Exists(hostPath))
                {
                    failure = $"{HostExecutableName} is missing beside {Path.GetFileName(fullPath)} at {hostPath}";
                    return null;
                }

                lock (Loaded)
                {
                    if (Loaded.TryGetValue(fullPath, out ConPtyApi? known))
                    {
                        failure = null;
                        return known;
                    }

                    if (!NativeLibrary.TryLoad(fullPath, out IntPtr library))
                    {
                        failure = $"{fullPath} could not be loaded (wrong architecture or a damaged file)";
                        return null;
                    }

                    if (!NativeLibrary.TryGetExport(library, "ConptyCreatePseudoConsole", out IntPtr create)
                        || !NativeLibrary.TryGetExport(library, "ConptyResizePseudoConsole", out IntPtr resize)
                        || !NativeLibrary.TryGetExport(library, "ConptyClosePseudoConsole", out IntPtr close))
                    {
                        NativeLibrary.Free(library);
                        failure = $"{fullPath} does not export the Conpty pseudoconsole functions";
                        return null;
                    }

                    var api = new ConPtyApi(
                        hostPath,
                        Marshal.GetDelegateForFunctionPointer<CreatePseudoConsoleDelegate>(create),
                        Marshal.GetDelegateForFunctionPointer<ResizePseudoConsoleDelegate>(resize),
                        Marshal.GetDelegateForFunctionPointer<ClosePseudoConsoleDelegate>(close));
                    Loaded[fullPath] = api;
                    failure = null;
                    return api;
                }
            }
            catch (Exception ex)
            {
                failure = $"loading the console host failed: {ex.GetType().Name}: {ex.Message}";
                return null;
            }
        }

        private readonly string hostPath;
        private readonly CreatePseudoConsoleDelegate create;
        private readonly ResizePseudoConsoleDelegate resize;
        private readonly ClosePseudoConsoleDelegate close;

        private ConPtyApi(
            string hostPath,
            CreatePseudoConsoleDelegate create,
            ResizePseudoConsoleDelegate resize,
            ClosePseudoConsoleDelegate close)
        {
            this.hostPath = hostPath;
            this.create = create;
            this.resize = resize;
            this.close = close;
        }

        internal int Create(Coord size, IntPtr input, IntPtr output, out IntPtr handle)
        {
            // Keep OpenConsole.exe in place until the DLL has launched it. A check alone
            // leaves a window where an installer can remove it and the DLL can pick conhost.
            try
            {
                using var host = File.OpenHandle(this.hostPath, FileMode.Open, FileAccess.Read, FileShare.Read);
                return this.create(size, input, output, 0, out handle);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                throw new BundledConsoleHostException($"Cannot open {HostExecutableName}: {ex.Message}");
            }
        }

        internal int Resize(SafePseudoConsoleHandle handle, Coord size)
        {
            // The delegate takes the raw handle, so hold a reference across the call to keep it alive.
            bool referenced = false;
            try
            {
                handle.DangerousAddRef(ref referenced);
                return this.resize(handle.DangerousGetHandle(), size);
            }
            finally
            {
                if (referenced)
                {
                    handle.DangerousRelease();
                }
            }
        }

        internal void Close(IntPtr handle) => this.close(handle);
    }
}
