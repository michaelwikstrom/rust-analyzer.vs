using System;
using System.ComponentModel;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Xunit;

namespace KS.RustAnalyzer.TestAdapter.UnitTests;

[Trait("type", "UnitTests")]
public sealed class DebugCancellationTests
{
    [Fact]
    public async Task TerminationFailureInterruptsWithoutWaitingForDebuggeeExitAsync()
    {
        var waitForExit = (Func<Task, Action, CancellationToken, Task>)typeof(TestExecutor)
            .GetMethod("WaitForDebugExitAsync", BindingFlags.NonPublic | BindingFlags.Static)
            .CreateDelegate(typeof(Func<Task, Action, CancellationToken, Task>));
        using var cancellation = new CancellationTokenSource();
        using var timeout = new CancellationTokenSource();
        var debuggeeExit = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var failure = new Win32Exception(5);
        var run = waitForExit(debuggeeExit.Task, () => throw failure, cancellation.Token);

        cancellation.Cancel();

        (await Task.WhenAny(run, Task.Delay(TimeSpan.FromSeconds(5), timeout.Token))).Should().BeSameAs(run);
        timeout.Cancel();
        Func<Task> interrupted = () => run;
        var error = (await interrupted.Should().ThrowAsync<OperationCanceledException>().WithMessage("*interrupted*could not be terminated*")).Which;
        error.InnerException.Should().BeSameAs(failure);
        error.CancellationToken.Should().Be(cancellation.Token);
        debuggeeExit.Task.IsCompleted.Should().BeFalse();
    }
}
