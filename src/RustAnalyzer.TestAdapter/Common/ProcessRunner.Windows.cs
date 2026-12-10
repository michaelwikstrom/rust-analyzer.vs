using System;
using System.Collections;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace KS.RustAnalyzer.TestAdapter.Common;

public sealed partial class ProcessRunner
{
    private sealed class OwnedProcess : IDisposable
    {
        private readonly NativeHandle _process;
        private readonly NativeHandle _job;
        private readonly object _sync = new();
        private bool _disposed;

        private OwnedProcess(NativeHandle process, NativeHandle job, int id, Process managed, StreamReader output, StreamReader error, StreamWriter input)
        {
            _process = process;
            _job = job;
            Id = id;
            ManagedProcess = managed;
            Output = output;
            Error = error;
            Input = input;
        }

        public int Id { get; }

        public Process ManagedProcess { get; }

        public StreamReader Output { get; }

        public StreamReader Error { get; }

        public StreamWriter Input { get; }

        public static OwnedProcess Start(ProcessStartInfo info)
        {
            var job = CreateJobObject(IntPtr.Zero, null);
            NativeHandle process = null;
            NativeHandle thread = null;
            Process managed = null;
            SafeFileHandle outputRead = null, outputWrite = null, errorRead = null, errorWrite = null, inputRead = null, inputWrite = null;
            StreamReader output = null, error = null;
            StreamWriter input = null;
            var attributes = IntPtr.Zero;
            var attributesInitialized = false;
            var handleList = IntPtr.Zero;
            var environment = IntPtr.Zero;
            try
            {
                Check(!job.IsInvalid);
                var limits = new ExtendedLimitInformation { Basic = new BasicLimitInformation { LimitFlags = 0x2000 } };
                Check(SetInformationJobObject(job, 9, ref limits, (uint)Marshal.SizeOf<ExtendedLimitInformation>()));
                var startup = default(StartupInfoEx);
                startup.Startup.Size = Marshal.SizeOf<StartupInfoEx>();
                var flags = 0x00000004u | 0x00000400u; // Suspended and Unicode environment.
                if (info.CreateNoWindow)
                {
                    flags |= 0x08000000;
                }

                if (info.RedirectStandardOutput)
                {
                    var security = new SecurityAttributes { Length = Marshal.SizeOf<SecurityAttributes>(), Inherit = true };
                    Check(CreatePipe(out outputRead, out outputWrite, ref security, 0));
                    Check(CreatePipe(out errorRead, out errorWrite, ref security, 0));
                    Check(CreatePipe(out inputRead, out inputWrite, ref security, 0));
                    Check(SetHandleInformation(outputRead, 1, 0));
                    Check(SetHandleInformation(errorRead, 1, 0));
                    Check(SetHandleInformation(inputWrite, 1, 0));
                    startup.Startup.Flags = 0x100;
                    startup.Startup.Output = outputWrite.DangerousGetHandle();
                    startup.Startup.Error = errorWrite.DangerousGetHandle();
                    startup.Startup.Input = inputRead.DangerousGetHandle();
                    var size = IntPtr.Zero;
                    InitializeProcThreadAttributeList(IntPtr.Zero, 1, 0, ref size);
                    attributes = Marshal.AllocHGlobal(size);
                    Check(InitializeProcThreadAttributeList(attributes, 1, 0, ref size));
                    attributesInitialized = true;
                    handleList = Marshal.AllocHGlobal(IntPtr.Size * 3);
                    Marshal.WriteIntPtr(handleList, 0, startup.Startup.Output);
                    Marshal.WriteIntPtr(handleList, IntPtr.Size, startup.Startup.Error);
                    Marshal.WriteIntPtr(handleList, IntPtr.Size * 2, startup.Startup.Input);
                    Check(UpdateProcThreadAttribute(attributes, 0, (IntPtr)0x20002, handleList, (IntPtr)(IntPtr.Size * 3), IntPtr.Zero, IntPtr.Zero));
                    startup.Attributes = attributes;
                    flags |= 0x00080000;
                }
                else
                {
                    startup.Startup.Size = Marshal.SizeOf<StartupInfo>();
                }

                var entries = info.EnvironmentVariables.Cast<DictionaryEntry>()
                    .Where(entry => entry.Value != null).OrderBy(entry => (string)entry.Key, StringComparer.OrdinalIgnoreCase)
                    .Select(entry => entry.Key + "=" + entry.Value);
                environment = Marshal.StringToHGlobalUni(string.Join("\0", entries) + "\0\0");
                var command = new StringBuilder(QuoteSingleArgument(info.FileName) + " " + info.Arguments);
                Check(CreateProcess(null, command, IntPtr.Zero, IntPtr.Zero, info.RedirectStandardOutput, flags, environment, string.IsNullOrEmpty(info.WorkingDirectory) ? null : info.WorkingDirectory, ref startup, out var created));
                process = new NativeHandle(created.Process);
                thread = new NativeHandle(created.Thread);
                Check(AssignProcessToJobObject(job, process));

                // The native handle remains the owner. This view preserves the existing public API.
                managed = Process.GetProcessById(created.ProcessId);
                _ = managed.Handle;
                if (info.RedirectStandardOutput)
                {
                    outputWrite.Dispose();
                    outputWrite = null;
                    errorWrite.Dispose();
                    errorWrite = null;
                    inputRead.Dispose();
                    inputRead = null;
                    output = new StreamReader(new FileStream(outputRead, FileAccess.Read), info.StandardOutputEncoding, true);
                    outputRead = null;
                    error = new StreamReader(new FileStream(errorRead, FileAccess.Read), info.StandardErrorEncoding, true);
                    errorRead = null;
                    input = new StreamWriter(new FileStream(inputWrite, FileAccess.Write), new UTF8Encoding(false));
                    inputWrite = null;
                }

                Check(ResumeThread(thread) != uint.MaxValue);
                var result = new OwnedProcess(process, job, created.ProcessId, managed, output, error, input);
                process = null;
                job = null;
                managed = null;
                output = null;
                error = null;
                input = null;
                return result;
            }
            catch
            {
                if (process != null && !process.IsInvalid)
                {
                    TerminateProcess(process, 1);
                }

                throw;
            }
            finally
            {
                thread?.Dispose();
                process?.Dispose();
                job?.Dispose();
                managed?.Dispose();
                output?.Dispose();
                error?.Dispose();
                input?.Dispose();
                outputRead?.Dispose();
                outputWrite?.Dispose();
                errorRead?.Dispose();
                errorWrite?.Dispose();
                inputRead?.Dispose();
                inputWrite?.Dispose();
                if (attributes != IntPtr.Zero)
                {
                    if (attributesInitialized)
                    {
                        DeleteProcThreadAttributeList(attributes);
                    }

                    Marshal.FreeHGlobal(attributes);
                }

                if (handleList != IntPtr.Zero)
                {
                    Marshal.FreeHGlobal(handleList);
                }

                if (environment != IntPtr.Zero)
                {
                    Marshal.FreeHGlobal(environment);
                }
            }
        }

        public int WaitForExit()
        {
            Check(WaitForSingleObject(_process, uint.MaxValue) == 0);
            Check(GetExitCodeProcess(_process, out var exit));
            return unchecked((int)exit);
        }

        public void Terminate()
        {
            lock (_sync)
            {
                if (!_disposed && !_job.IsClosed)
                {
                    if (!TerminateJobObject(_job, 1))
                    {
                        _job.Dispose();
                    }
                }
            }
        }

        public void Dispose()
        {
            lock (_sync)
            {
                if (_disposed)
                {
                    return;
                }

                _disposed = true;
                _job.Dispose();
                _process.Dispose();
                ManagedProcess.Dispose();
                Output?.Dispose();
                Error?.Dispose();
                Input?.Dispose();
            }
        }

        private static void Check(bool success)
        {
            if (!success)
            {
                throw new Win32Exception(Marshal.GetLastWin32Error());
            }
        }

        private sealed class NativeHandle : SafeHandleZeroOrMinusOneIsInvalid
        {
            public NativeHandle()
                : base(true)
            {
            }

            public NativeHandle(IntPtr value)
                : base(true)
            {
                SetHandle(value);
            }

            protected override bool ReleaseHandle() => CloseHandle(handle);
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct SecurityAttributes
        {
            public int Length; public IntPtr Descriptor;
            [MarshalAs(UnmanagedType.Bool)]
            public bool Inherit;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct StartupInfo
        {
            public int Size;
            public string Reserved;
            public string Desktop;
            public string Title;
            public int X;
            public int Y;
            public int XSize;
            public int YSize;
            public int XCountChars;
            public int YCountChars;
            public int FillAttribute;
            public int Flags;
            public short ShowWindow;
            public short ReservedSize;
            public IntPtr ReservedPointer;
            public IntPtr Input;
            public IntPtr Output;
            public IntPtr Error;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct StartupInfoEx
        {
            public StartupInfo Startup; public IntPtr Attributes;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct ProcessInformation
        {
            public IntPtr Process;
            public IntPtr Thread; public int ProcessId;
            public int ThreadId;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct BasicLimitInformation
        {
            public long ProcessTime;
            public long JobTime;
            public uint LimitFlags;
            public UIntPtr MinimumWorkingSet;
            public UIntPtr MaximumWorkingSet;
            public uint ActiveProcessLimit;
            public UIntPtr Affinity;
            public uint PriorityClass;
            public uint SchedulingClass;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct IoCounters
        {
            public ulong ReadOperations;
            public ulong WriteOperations;
            public ulong OtherOperations;
            public ulong ReadBytes;
            public ulong WriteBytes;
            public ulong OtherBytes;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct ExtendedLimitInformation
        {
            public BasicLimitInformation Basic;
            public IoCounters Io;
            public UIntPtr ProcessMemoryLimit;
            public UIntPtr JobMemoryLimit;
            public UIntPtr PeakProcessMemory;
            public UIntPtr PeakJobMemory;
        }

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern NativeHandle CreateJobObject(IntPtr attributes, string name);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SetInformationJobObject(NativeHandle job, int informationClass, ref ExtendedLimitInformation info, uint size);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool AssignProcessToJobObject(NativeHandle job, NativeHandle process);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool TerminateJobObject(NativeHandle job, uint exitCode);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool TerminateProcess(NativeHandle process, uint exitCode);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern uint ResumeThread(NativeHandle thread);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern uint WaitForSingleObject(NativeHandle handle, uint milliseconds);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetExitCodeProcess(NativeHandle process, out uint exitCode);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool CloseHandle(IntPtr handle);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool CreatePipe(out SafeFileHandle read, out SafeFileHandle write, ref SecurityAttributes attributes, uint size);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SetHandleInformation(SafeFileHandle handle, uint mask, uint flags);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool InitializeProcThreadAttributeList(IntPtr list, int count, int flags, ref IntPtr size);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool UpdateProcThreadAttribute(IntPtr list, uint flags, IntPtr attribute, IntPtr value, IntPtr size, IntPtr previous, IntPtr returnedSize);

        [DllImport("kernel32.dll")]
        private static extern void DeleteProcThreadAttributeList(IntPtr list);

        [DllImport("kernel32.dll", EntryPoint = "CreateProcessW", SetLastError = true, CharSet = CharSet.Unicode)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool CreateProcess(string application, StringBuilder command, IntPtr processAttributes, IntPtr threadAttributes, [MarshalAs(UnmanagedType.Bool)] bool inheritHandles, uint flags, IntPtr environment, string directory, ref StartupInfoEx startup, out ProcessInformation process);
    }
}
