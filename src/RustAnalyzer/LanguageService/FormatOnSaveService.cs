using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using EnsureThat;
using KS.RustAnalyzer.Infrastructure;
using Microsoft.Extensions.Logging;
using Microsoft.VisualStudio;
using Microsoft.VisualStudio.Editor;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Shell.Interop;
using Microsoft.VisualStudio.Text;
using Microsoft.VisualStudio.Text.Operations;
using Microsoft.VisualStudio.TextManager.Interop;
using Microsoft.VisualStudio.Threading;
using MelLogger = Microsoft.Extensions.Logging.ILogger;

namespace KS.RustAnalyzer.LanguageService;

public sealed class FormatOnSaveService : IVsRunningDocTableEvents, IVsRunningDocTableEvents7, IDisposable
{
    private readonly IVsRunningDocumentTable _documents;
    private readonly IVsEditorAdaptersFactoryService _adapters;
    private readonly ITextUndoHistoryRegistry _undo;
    private readonly PrerequisiteAvailabilityPolicy _availability;
    private readonly JoinableTaskFactory _factory;
    private readonly MelLogger _logger;
    private readonly Func<string, string, CancellationToken, Task<string>> _format;
    private readonly Func<Task<bool>> _isEnabled;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly HashSet<ITextBuffer> _formatting = new();
    private uint _cookie;
    private bool _disposed;

    public FormatOnSaveService(
        IVsRunningDocumentTable documents,
        IVsEditorAdaptersFactoryService adapters,
        ITextUndoHistoryRegistry undo,
        PrerequisiteAvailabilityPolicy availability,
        JoinableTaskFactory factory,
        MelLogger logger,
        Func<string, string, CancellationToken, Task<string>> format,
        Func<Task<bool>> isEnabled = null)
    {
        _documents = EnsureArg.IsNotNull(documents);
        _adapters = EnsureArg.IsNotNull(adapters);
        _undo = EnsureArg.IsNotNull(undo);
        _availability = EnsureArg.IsNotNull(availability);
        _factory = EnsureArg.IsNotNull(factory);
        _logger = EnsureArg.IsNotNull(logger);
        _format = EnsureArg.IsNotNull(format);
        _isEnabled = isEnabled ?? (() => Task.FromResult(true));
    }

    public async Task StartAsync()
    {
        await _factory.SwitchToMainThreadAsync();
        ErrorHandler.ThrowOnFailure(_documents.AdviseRunningDocTableEvents(this, out _cookie));
    }

    public IVsTask OnBeforeSaveAsync(uint cookie, uint flags, IVsTask saveTask)
    {
        return _factory.RunAsyncAsVsTask(
            VsTaskRunContext.UIThreadNormalPriority,
            async cancellationToken =>
            {
                try
                {
                    await _factory.SwitchToMainThreadAsync(cancellationToken);
                    if (!_disposed && _availability.IsReady(AutomaticRustPath.FormatOnSave))
                    {
                        var table = (IVsRunningDocumentTable4)_documents;
                        var path = table.GetDocumentMoniker(cookie);
                        if (Path.GetExtension(path).Equals(".rs", StringComparison.OrdinalIgnoreCase) &&
                            table.GetDocumentData(cookie) is IVsTextBuffer nativeBuffer)
                        {
                            var buffer = _adapters.GetDocumentBuffer(nativeBuffer);
                            if (buffer != null)
                            {
                                await FormatAsync(buffer, path, cancellationToken);
                            }
                        }
                    }
                }
                catch (Exception exception)
                {
                    _logger.LogWarning(exception, "Rust format on save was skipped; saving the current buffer.");
                }

                return 0;
            });
    }

    public async Task FormatAsync(ITextBuffer buffer, string path, CancellationToken cancellationToken)
    {
        await _factory.SwitchToMainThreadAsync(cancellationToken);
        if (_disposed || !_availability.IsReady(AutomaticRustPath.FormatOnSave) ||
            !Path.GetExtension(path).Equals(".rs", StringComparison.OrdinalIgnoreCase) ||
            !await _isEnabled() ||
            buffer.EditInProgress || buffer.IsReadOnly(new Span(0, buffer.CurrentSnapshot.Length)) ||
            !_formatting.Add(buffer))
        {
            return;
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime.Token);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            var snapshot = buffer.CurrentSnapshot;
            var source = snapshot.GetText();
            var formatted = await ThreadingTools.WithCancellation(_format(path, source, timeout.Token), timeout.Token);
            await _factory.SwitchToMainThreadAsync(cancellationToken);
            if (_disposed || timeout.IsCancellationRequested || buffer.CurrentSnapshot != snapshot ||
                buffer.EditInProgress || buffer.IsReadOnly(new Span(0, snapshot.Length)) ||
                formatted == source)
            {
                return;
            }

            _undo.TryGetHistory(buffer, out var history);
            using var transaction = history?.CreateTransaction("Format Rust on save");
            using var edit = buffer.CreateEdit(EditOptions.DefaultMinimalChange, null, this);
            if (edit.Replace(0, snapshot.Length, formatted))
            {
                edit.Apply();
                transaction?.Complete();
            }
        }
        catch (Exception exception)
        {
            _logger.LogWarning(exception, "Rust format on save was skipped; saving the current buffer.");
        }
        finally
        {
            await _factory.SwitchToMainThreadAsync();
            _formatting.Remove(buffer);
        }
    }

    public IVsTask OnAfterSaveAsync(uint cookie, uint flags) => null;

    public int OnAfterSave(uint cookie) => VSConstants.S_OK;

    public int OnAfterFirstDocumentLock(uint cookie, uint lockType, uint readLocks, uint editLocks) => VSConstants.S_OK;

    public int OnBeforeLastDocumentUnlock(uint cookie, uint lockType, uint readLocks, uint editLocks) => VSConstants.S_OK;

    public int OnAfterAttributeChange(uint cookie, uint attributes) => VSConstants.S_OK;

    public int OnBeforeDocumentWindowShow(uint cookie, int firstShow, IVsWindowFrame frame) => VSConstants.S_OK;

    public int OnAfterDocumentWindowHide(uint cookie, IVsWindowFrame frame) => VSConstants.S_OK;

    public void Dispose()
    {
        _factory.Run(async () =>
        {
            await _factory.SwitchToMainThreadAsync();
            if (!_disposed)
            {
                _disposed = true;
                _lifetime.Cancel();
                if (_cookie != 0)
                {
                    _documents.UnadviseRunningDocTableEvents(_cookie);
                    _cookie = 0;
                }

                _lifetime.Dispose();
            }
        });
    }
}
