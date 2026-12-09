using System;
using System.ComponentModel.Composition;
using System.Threading;
using System.Threading.Tasks;
using EnsureThat;
using Microsoft.VisualStudio.Threading;

namespace KS.RustAnalyzer.Infrastructure;

[Export(typeof(RustStartupService))]
[PartCreationPolicy(CreationPolicy.Shared)]
public sealed class RustStartupService
{
    private readonly AsyncManualResetEvent _configured = new();
    private AsyncLazy<Options> _startup;

    public void Configure(Func<Task<Options>> start, JoinableTaskFactory factory)
    {
        EnsureArg.IsNotNull(start);
        EnsureArg.IsNotNull(factory);
        Interlocked.CompareExchange(ref _startup, new AsyncLazy<Options>(start, factory), null);
        _configured.Set();
    }

    public async Task<Options> RequestAsync(CancellationToken cancellationToken)
    {
        await _configured.WaitAsync(cancellationToken);
        return await _startup.GetValueAsync(cancellationToken);
    }
}
