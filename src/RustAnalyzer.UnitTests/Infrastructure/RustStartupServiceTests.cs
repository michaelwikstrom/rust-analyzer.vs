using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using KS.RustAnalyzer.Infrastructure;
using Microsoft.VisualStudio.Threading;
using Xunit;

namespace KS.RustAnalyzer.UnitTests.Infrastructure;

[Trait("type", "UnitTests")]
public sealed class RustStartupServiceTests
{
    [Fact]
    public void PackageConfigurationDoesNoRustWorkUntilFirstRequestAndStartsOnce()
    {
        using var context = new JoinableTaskContext(Thread.CurrentThread, new SingleThreadedSynchronizationContext());
        var service = new RustStartupService();
        var options = new Options();
        var starts = 0;
        service.Configure(
            () =>
            {
                starts++;
                return Task.FromResult(options);
            },
            context.Factory);

        starts.Should().Be(0);
        context.Factory.Run(async () =>
        {
            var requests = Enumerable.Range(0, 8).Select(_ => service.RequestAsync(default)).ToArray();
            var results = await Task.WhenAll(requests);
            results.Should().OnlyContain(value => ReferenceEquals(value, options));
        });
        starts.Should().Be(1);
    }

    [Fact]
    public async Task LanguageClientCanCancelWhileWaitingForPackageConfigurationAsync()
    {
        var service = new RustStartupService();
        using var cancellation = new CancellationTokenSource();
        var request = service.RequestAsync(cancellation.Token);
        request.IsCompleted.Should().BeFalse();
        cancellation.Cancel();

        Func<Task> wait = async () => await request;
        await wait.Should().ThrowAsync<OperationCanceledException>();
    }
}
