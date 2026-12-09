using System;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using KS.RustAnalyzer.Infrastructure;
using KS.RustAnalyzer.LanguageService;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.Editor;
using Microsoft.VisualStudio.Shell.Interop;
using Microsoft.VisualStudio.Text;
using Microsoft.VisualStudio.Text.Operations;
using Microsoft.VisualStudio.Threading;
using Moq;
using Newtonsoft.Json.Linq;
using Xunit;

namespace KS.RustAnalyzer.UnitTests.Infrastructure;

[Trait("type", "UnitTests")]
public sealed class FormatOnSaveTests
{
    [Fact]
    public void ClippyUsesNativeCheckOnSaveConfiguration()
    {
        using var context = new JoinableTaskContext();
        using var client = new LanguageClient(context.Factory);
        var options = JObject.FromObject(client.InitializationOptions);

        options.Value<bool>("checkOnSave").Should().BeTrue();
        options["check"].Value<string>("command").Should().Be("clippy");
    }

    [Fact]
    public void ClippyOptionSelectsCargoCheckAfterRustStartup()
    {
        using var context = new JoinableTaskContext(Thread.CurrentThread, new SingleThreadedSynchronizationContext());
        var state = new PrerequisiteProcessState(context.Factory);
        var startup = new RustStartupService();
        startup.Configure(() => Task.FromResult(new Options { ClippyOnSave = false, }), context.Factory);
        using var client = new LanguageClient(context.Factory)
        {
            Startup = startup,
            AvailabilityPolicy = new PrerequisiteAvailabilityPolicy(state, NullLogger.Instance),
        };
        context.Factory.Run(async () =>
        {
            await state.GetOrEvaluateAsync(_ => Task.FromResult(PrerequisiteResult.Success), default);
            await client.OnLoadedAsync();
        });

        JObject.FromObject(client.InitializationOptions)["check"].Value<string>("command").Should().Be("check");
    }

    [Fact]
    public void FormatOptionAppliesOnTheNextSave()
    {
        new Options().FormatOnSave.Should().BeTrue();
        new Options().ClippyOnSave.Should().BeTrue();
        using var fixture = new Fixture { Enabled = false, };
        fixture.Context.Factory.Run(async () =>
        {
            await fixture.Service.FormatAsync(fixture.Buffer.Object, @"C:\project\main.rs", default);
            fixture.FormatCalls.Should().Be(0);
            fixture.Enabled = true;
            await fixture.Service.FormatAsync(fixture.Buffer.Object, @"C:\project\main.rs", default);
        });

        fixture.FormatCalls.Should().Be(1);
        fixture.Edit.Verify(edit => edit.Apply(), Times.Once);
    }

    [Fact]
    public void SuccessfulFormatUsesOneMinimalEditAndUndoTransaction()
    {
        using var fixture = new Fixture();
        fixture.Context.Factory.Run(() => fixture.Service.FormatAsync(fixture.Buffer.Object, @"C:\project\main.rs", default));

        fixture.FormatCalls.Should().Be(1);
        fixture.Edit.Verify(edit => edit.Replace(0, Fixture.Source.Length, Fixture.Formatted), Times.Once);
        fixture.Edit.Verify(edit => edit.Apply(), Times.Once);
        fixture.Buffer.Verify(buffer => buffer.CreateEdit(EditOptions.DefaultMinimalChange, null, fixture.Service), Times.Once);
        fixture.Transaction.Verify(transaction => transaction.Complete(), Times.Once);
    }

    [Theory]
    [InlineData("readonly")]
    [InlineData("editing")]
    [InlineData("nonrust")]
    [InlineData("unavailable")]
    public void SkipsIneligibleBuffersWithoutStartingFormatter(string reason)
    {
        using var fixture = new Fixture(ready: reason != "unavailable");
        fixture.Buffer.Setup(buffer => buffer.IsReadOnly(It.IsAny<Span>())).Returns(reason == "readonly");
        fixture.Buffer.SetupGet(buffer => buffer.EditInProgress).Returns(reason == "editing");
        var path = reason == "nonrust" ? @"C:\project\readme.md" : @"C:\project\main.rs";

        fixture.Context.Factory.Run(() => fixture.Service.FormatAsync(fixture.Buffer.Object, path, default));

        fixture.FormatCalls.Should().Be(0);
        fixture.Edit.Verify(edit => edit.Apply(), Times.Never);
    }

    [Theory]
    [InlineData("stale")]
    [InlineData("readonly")]
    [InlineData("unchanged")]
    [InlineData("failure")]
    public void DiscardsUnsafeOrUnnecessaryFormattingResults(string reason)
    {
        using var fixture = new Fixture();
        fixture.Formatter = (_, _, _) =>
        {
            if (reason == "stale")
            {
                fixture.Buffer.SetupGet(buffer => buffer.CurrentSnapshot).Returns(Mock.Of<ITextSnapshot>());
            }

            if (reason == "readonly")
            {
                fixture.Buffer.Setup(buffer => buffer.IsReadOnly(It.IsAny<Span>())).Returns(true);
            }

            return reason == "failure"
                ? Task.FromException<string>(new InvalidOperationException("rustfmt rejected input"))
                : Task.FromResult(reason == "unchanged" ? Fixture.Source : Fixture.Formatted);
        };

        fixture.Context.Factory.Run(() => fixture.Service.FormatAsync(fixture.Buffer.Object, @"C:\project\main.rs", default));

        fixture.FormatCalls.Should().Be(1);
        fixture.Edit.Verify(edit => edit.Apply(), Times.Never);
    }

    [Fact]
    public void ConcurrentSaveDoesNotRunAnotherFormatterAndCancellationAllowsSaving()
    {
        using var fixture = new Fixture();
        using var cancellation = new CancellationTokenSource();
        var started = new TaskCompletionSource<object>(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken formatterToken = default;
        fixture.Formatter = (_, _, token) =>
        {
            formatterToken = token;
            started.TrySetResult(null);
            return new TaskCompletionSource<string>().Task;
        };
        fixture.Context.Factory.Run(async () =>
        {
            var firstSave = fixture.Service.FormatAsync(fixture.Buffer.Object, @"C:\project\main.rs", cancellation.Token);
            await started.Task;
            await fixture.Service.FormatAsync(fixture.Buffer.Object, @"C:\project\main.rs", default);
            cancellation.Cancel();
            await firstSave;
        });

        formatterToken.IsCancellationRequested.Should().BeTrue();
        fixture.FormatCalls.Should().Be(1);
        fixture.Edit.Verify(edit => edit.Apply(), Times.Never);
    }

    [Fact]
    public void DisposalCancelsFormattingAndUnadvisesOnce()
    {
        using var fixture = new Fixture();
        uint cookie = 17;
        fixture.Documents.Setup(documents => documents.AdviseRunningDocTableEvents(fixture.Service, out cookie)).Returns(0);
        CancellationToken formatterToken = default;
        fixture.Formatter = (_, _, token) =>
        {
            formatterToken = token;
            fixture.Service.Dispose();
            return Task.FromResult(Fixture.Formatted);
        };

        fixture.Context.Factory.Run(async () =>
        {
            await fixture.Service.StartAsync();
            await fixture.Service.FormatAsync(fixture.Buffer.Object, @"C:\project\main.rs", default);
            fixture.Service.Dispose();
            await fixture.Service.FormatAsync(fixture.Buffer.Object, @"C:\project\main.rs", default);
        });

        formatterToken.IsCancellationRequested.Should().BeTrue();
        fixture.Documents.Verify(documents => documents.UnadviseRunningDocTableEvents(17), Times.Once);
        fixture.FormatCalls.Should().Be(1);
        fixture.Edit.Verify(edit => edit.Apply(), Times.Never);
    }

    private sealed class Fixture : IDisposable
    {
        public const string Source = "fn main(){println!(\"räksmörgås\");}\r\n";
        public const string Formatted = "fn main() {\r\n    println!(\"räksmörgås\");\r\n}\r\n";

        public Fixture(bool ready = true)
        {
            var state = new PrerequisiteProcessState(Context.Factory);
            if (ready)
            {
                Context.Factory.Run(() => state.GetOrEvaluateAsync(_ => Task.FromResult(PrerequisiteResult.Success), default));
            }

            var snapshot = new Mock<ITextSnapshot>();
            snapshot.SetupGet(value => value.Length).Returns(Source.Length);
            snapshot.Setup(value => value.GetText()).Returns(Source);
            Buffer.SetupGet(buffer => buffer.CurrentSnapshot).Returns(snapshot.Object);
            Buffer.Setup(buffer => buffer.CreateEdit(EditOptions.DefaultMinimalChange, null, It.IsAny<object>())).Returns(Edit.Object);
            Edit.Setup(edit => edit.Replace(0, Source.Length, Formatted)).Returns(true);
            var undo = new Mock<ITextUndoHistoryRegistry>();
            var history = new Mock<ITextUndoHistory>();
            var historyObject = history.Object;
            undo.Setup(registry => registry.TryGetHistory(Buffer.Object, out historyObject)).Returns(true);
            history.Setup(value => value.CreateTransaction("Format Rust on save")).Returns(Transaction.Object);
            Service = new FormatOnSaveService(
                Documents.Object,
                Mock.Of<IVsEditorAdaptersFactoryService>(),
                undo.Object,
                new PrerequisiteAvailabilityPolicy(state, NullLogger.Instance),
                Context.Factory,
                NullLogger.Instance,
                (path, text, token) =>
                {
                    FormatCalls++;
                    return Formatter(path, text, token);
                },
                () => Task.FromResult(Enabled));
        }

        public JoinableTaskContext Context { get; } = new(Thread.CurrentThread, new SingleThreadedSynchronizationContext());

        public Mock<ITextBuffer> Buffer { get; } = new();

        public Mock<ITextEdit> Edit { get; } = new();

        public Mock<ITextUndoTransaction> Transaction { get; } = new();

        public Mock<IVsRunningDocumentTable> Documents { get; } = new();

        public FormatOnSaveService Service { get; }

        public int FormatCalls { get; private set; }

        public bool Enabled { get; set; } = true;

        public Func<string, string, CancellationToken, Task<string>> Formatter { get; set; } =
            (_, _, _) => Task.FromResult(Formatted);

        public void Dispose()
        {
            Service.Dispose();
            Context.Dispose();
        }
    }
}
