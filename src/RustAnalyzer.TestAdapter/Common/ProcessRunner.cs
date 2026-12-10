using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using EnsureThat;
using Microsoft.Extensions.Logging;
using MelLogger = Microsoft.Extensions.Logging.ILogger;

namespace KS.RustAnalyzer.TestAdapter.Common;

public sealed partial class ProcessRunner : IDisposable
{
    private static readonly char[] NeedToBeQuoted = new[] { ' ', '"' };
    private readonly ProcessOutputRedirector _redirector;
    private readonly OwnedProcess _owned;
    private readonly CancellationTokenRegistration _cancellation;
    private readonly Task<int> _completion;
    private readonly List<string> _output = new();
    private readonly List<string> _error = new();
    private readonly ManualResetEvent _exited = new(false);
    private readonly object _sync = new();
    private bool _disposed;
    private int? _exitCode;

    private ProcessRunner(ProcessStartInfo startInfo, ProcessOutputRedirector redirector, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        _redirector = redirector;
        Arguments = QuoteSingleArgument(startInfo.FileName) + " " + startInfo.Arguments;
        var closeInput = redirector == null || redirector.CloseStandardInput();
        _owned = OwnedProcess.Start(startInfo);
        Process = _owned.ManagedProcess;
        try
        {
            if (closeInput)
            {
                _owned.Input?.Dispose();
            }

            _cancellation = ct.Register(() => { _ = Task.Run(Kill); });
            _completion = CompleteAsync(ct);
        }
        catch
        {
            _cancellation.Dispose();
            _owned.Terminate();
            _owned.Dispose();
            _exited.Dispose();
            throw;
        }
    }

    public event EventHandler Exited;

    public int? ProcessId => _owned.Id;

    public Process Process { get; }

    public string Arguments { get; }

    public bool IsStarted => true;

    public int? ExitCode => _exitCode;

    public ProcessPriorityClass PriorityClass
    {
        get => Process.HasExited ? ProcessPriorityClass.Normal : Process.PriorityClass;
        set
        {
            if (!Process.HasExited)
            {
                Process.PriorityClass = value;
            }
        }
    }

    public ProcessOutputRedirector Redirector => _redirector;

    public IEnumerable<string> StandardOutputLines
    {
        get
        {
            lock (_output)
            {
                return _output.ToArray();
            }
        }
    }

    public IEnumerable<string> StandardErrorLines
    {
        get
        {
            lock (_error)
            {
                return _error.ToArray();
            }
        }
    }

    public WaitHandle WaitHandle => _exited;

    public bool IsDisposed { get => _disposed; set => _disposed = value; }

    public void Wait() => _completion.GetAwaiter().GetResult();

    public bool Wait(TimeSpan timeout) => _exited.WaitOne(timeout);

    public TaskAwaiter<int> GetAwaiter() => _completion.GetAwaiter();

    public void Kill() => _owned.Terminate();

    public static ProcessRunner RunVisible(string filename, string[] arguments, CancellationToken cancellationToken)
        => Run(filename, arguments, null, null, true, null, cancellationToken: cancellationToken);

    public static ProcessRunner Run(string filename, string[] arguments, string workingDirectory, IDictionary<string, string> env, CancellationToken cancellationToken)
        => Run(filename, arguments, workingDirectory, env, false, null, cancellationToken: cancellationToken);

    public static async Task<ProcessRunner> RunWithLogging(string filename, string[] arguments, string workingDirectory, IDictionary<string, string> env, CancellationToken ct, MelLogger logger, bool @throw = true)
    {
        EnsureArg.IsNotNull(logger, nameof(logger));
        var process = Run(filename, arguments, workingDirectory, env, ct);
        try
        {
            logger.LogInformation(new EventId(1, "ProcessStarted"), "Started PID:{ProcessId} with args: {Arguments}...", process.ProcessId, process.Arguments);
            var code = await process;
            logger.LogInformation(new EventId(2, "ProcessFinished"), "... Finished PID {ProcessId} with exit code {ExitCode}.", process.ProcessId, code);
            if (@throw && code != 0)
            {
                throw new InvalidOperationException($"{code}\n{string.Join("\n", process.StandardErrorLines)}").AddExitCode(code);
            }

            return process;
        }
        catch
        {
            process.Dispose();
            throw;
        }
    }

    public static ProcessRunner Run(string filename, IEnumerable<string> arguments, string workingDirectory, IEnumerable<KeyValuePair<string, string>> env, bool visible, ProcessOutputRedirector redirector, bool quoteArgs = true, Encoding outputEncoding = null, Encoding errorEncoding = null, CancellationToken cancellationToken = default)
    {
        EnsureArg.IsNotNullOrEmpty(filename, nameof(filename));
        var startInfo = new ProcessStartInfo(filename)
        {
            Arguments = quoteArgs
                ? string.Join(" ", arguments.Where(arg => arg != null).Select(EncodeChildArgument))
                : GetArguments(arguments, quoteArgs: false),
            WorkingDirectory = workingDirectory,
            CreateNoWindow = !visible,
            UseShellExecute = false,
            RedirectStandardOutput = !visible || redirector != null,
            RedirectStandardError = !visible || redirector != null,
            RedirectStandardInput = !visible || redirector != null,
        };
        if (startInfo.RedirectStandardOutput)
        {
            startInfo.StandardOutputEncoding = outputEncoding ?? Encoding.UTF8;
            startInfo.StandardErrorEncoding = errorEncoding ?? outputEncoding ?? Encoding.UTF8;
        }

        if (env != null)
        {
            foreach (var pair in env)
            {
                startInfo.EnvironmentVariables[pair.Key] = pair.Value;
            }
        }

        return new ProcessRunner(startInfo, redirector, cancellationToken);
    }

    public static string GetArguments(IEnumerable<string> arguments, bool quoteArgs)
    {
        if (quoteArgs)
        {
            return string.Join(" ", arguments.Where(a => a != null).Select(QuoteSingleArgument));
        }
        else
        {
            return string.Join(" ", arguments.Where(a => a != null));
        }
    }

    public static string QuoteSingleArgument(string arg)
    {
        if (string.IsNullOrEmpty(arg))
        {
            return "\"\"";
        }

        if (arg.IndexOfAny(NeedToBeQuoted) < 0)
        {
            return arg;
        }

        if (arg.StartsWith("\"") && arg.EndsWith("\""))
        {
            var inQuote = false;
            var consecutiveBackslashes = 0;
            foreach (var c in arg)
            {
                if (c == '"')
                {
                    if (consecutiveBackslashes % 2 == 0)
                    {
                        inQuote = !inQuote;
                    }
                }

                if (c == '\\')
                {
                    consecutiveBackslashes += 1;
                }
                else
                {
                    consecutiveBackslashes = 0;
                }
            }

            if (!inQuote)
            {
                return arg;
            }
        }

        var newArg = arg.Replace("\"", "\\\"");
        if (newArg.EndsWith("\\"))
        {
            newArg += "\\";
        }

        return "\"" + newArg + "\"";
    }

    public void WriteInputLine(string line)
    {
        if (_redirector != null && !_redirector.CloseStandardInput())
        {
            _owned.Input.WriteLine(line);
            _owned.Input.Flush();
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
        }

        Kill();
        _cancellation.Dispose();
        _ = _completion.ContinueWith(
            completed =>
        {
            _ = completed.Exception;
            _owned.Dispose();
            _exited.Dispose();
            (_redirector as IDisposable)?.Dispose();
        },
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    public static string EncodeChildArgument(string argument)
    {
        if (argument.Length > 0 && !argument.Any(c => char.IsWhiteSpace(c) || c == '"'))
        {
            return argument;
        }

        var encoded = new StringBuilder().Append('"');
        var backslashes = 0;
        foreach (var c in argument)
        {
            if (c == '\\')
            {
                backslashes++;
                continue;
            }

            // Windows consumes pairs of backslashes before a quote.
            encoded.Append('\\', c == '"' ? (2 * backslashes) + 1 : backslashes).Append(c);
            backslashes = 0;
        }

        return encoded.Append('\\', 2 * backslashes).Append('"').ToString();
    }

    private async Task<int> CompleteAsync(CancellationToken ct)
    {
        var output = ReadAsync(_owned.Output, _output, line => _redirector?.WriteLine(line));
        var error = ReadAsync(_owned.Error, _error, line => _redirector?.WriteErrorLine(line));
        try
        {
            // Root exit is independent of pipe EOF: descendants may retain inherited writers.
            _exitCode = await Task.Run(_owned.WaitForExit).ConfigureAwait(false);
            _owned.Terminate();
            await Task.WhenAll(output, error).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            return _exitCode.Value;
        }
        finally
        {
            _owned.Terminate();
            _exited.Set();
            Exited?.Invoke(this, EventArgs.Empty);
        }
    }

    private async Task ReadAsync(StreamReader reader, List<string> lines, Action<string> write)
    {
        if (reader == null)
        {
            return;
        }

        try
        {
            string line;
            while ((line = await reader.ReadLineAsync().ConfigureAwait(false)) != null)
            {
                lock (lines)
                {
                    lines.Add(line);
                }

                write(line);
            }
        }
        catch
        {
            _owned.Terminate();
            throw;
        }
    }
}
