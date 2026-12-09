using System;
using System.Threading.Tasks;
using FluentAssertions;
using KS.RustAnalyzer.LanguageService;
using Microsoft.VisualStudio.LanguageServer.Client;
using Microsoft.VisualStudio.Threading;
using Newtonsoft.Json.Linq;
using Xunit;

namespace KS.RustAnalyzer.UnitTests.Infrastructure;

[Trait("type", "UnitTests")]
public sealed class DiagnosticMiddleLayerTests
{
    [Fact]
    public void LanguageClientExposesDiagnosticMiddleware()
    {
        using var context = new JoinableTaskContext();
        using var client = new LanguageClient(context.Factory);

        client.MiddleLayer.Should().BeAssignableTo<ILanguageClientMiddleLayer2<JToken>>();
        client.MiddleLayer.Should().BeSameAs(client.MiddleLayer);
    }

    [Theory]
    [InlineData("textDocument/diagnostic", true)]
    [InlineData("workspace/diagnostic", false)]
    [InlineData("textDocument/codeAction", false)]
    [InlineData("textDocument/didChange", false)]
    public void HandlesOnlyDocumentDiagnostics(string methodName, bool expected)
    {
        new DiagnosticMiddleLayer().CanHandle(methodName).Should().Be(expected);
    }

    [Fact]
    public async Task ChangedAndEmptyReportsLoseConstantIdWithoutChangingItemsAsync()
    {
        var middleware = new DiagnosticMiddleLayer();
        var request = JObject.Parse("{ 'previousResultId': 'rust-analyzer', 'textDocument': { 'uri': 'file:///main.rs' } }");
        var originalRequest = request.DeepClone();
        var calls = 0;
        foreach (var items in new[] { "[{ 'message': 'syntax error', 'data': { 'fixes': [] } }]", "[]", })
        {
            var report = JObject.Parse("{ 'kind': 'full', 'resultId': 'rust-analyzer', 'items': " + items + " }");
            var originalItems = report["items"].DeepClone();

            var result = await middleware.HandleRequestAsync(
                "textDocument/diagnostic",
                request,
                parameter =>
                {
                    parameter.Should().BeSameAs(request);
                    calls++;
                    return Task.FromResult<JToken>(report);
                });

            result.Should().BeSameAs(report);
            report.Property("resultId").Should().BeNull();
            JToken.DeepEquals(report["items"], originalItems).Should().BeTrue();
        }

        calls.Should().Be(2);
        JToken.DeepEquals(request, originalRequest).Should().BeTrue();
    }

    [Theory]
    [InlineData("{ 'kind': 'full', 'resultId': 'revision-2', 'items': [] }")]
    [InlineData("{ 'kind': 'full', 'items': [] }")]
    [InlineData("{ 'kind': 'unchanged', 'resultId': 'rust-analyzer' }")]
    [InlineData("{ 'kind': 'unchanged', 'resultId': 'revision-2' }")]
    [InlineData("null")]
    public async Task PreservesOtherReportsAsync(string json)
    {
        var response = JToken.Parse(json);
        var original = response.DeepClone();

        var result = await new DiagnosticMiddleLayer().HandleRequestAsync(
            "textDocument/diagnostic",
            new JObject(),
            _ => Task.FromResult(response));

        JToken.DeepEquals(result, original).Should().BeTrue();
    }

    [Fact]
    public async Task RelatedDocumentsApplyTheSameFullReportRuleAsync()
    {
        var response = JObject.Parse(@"
            {
              'kind': 'unchanged', 'resultId': 'revision-1',
              'relatedDocuments': {
                'file:///full.rs': { 'kind': 'full', 'resultId': 'rust-analyzer', 'items': [] },
                'file:///unchanged.rs': { 'kind': 'unchanged', 'resultId': 'rust-analyzer' },
                'file:///valid.rs': { 'kind': 'full', 'resultId': 'revision-2', 'items': [] }
              }
            }
            ");
        var expected = response.DeepClone();
        ((JObject)expected["relatedDocuments"]["file:///full.rs"]).Remove("resultId");

        var result = await new DiagnosticMiddleLayer().HandleRequestAsync(
            "textDocument/diagnostic",
            new JObject(),
            _ => Task.FromResult<JToken>(response));

        JToken.DeepEquals(result, expected).Should().BeTrue();
    }

    [Fact]
    public async Task OtherRequestsAndNotificationsPassThroughAsync()
    {
        var middleware = new DiagnosticMiddleLayer();
        var payload = JObject.Parse("{ 'kind': 'full', 'resultId': 'rust-analyzer', 'items': [] }");
        var original = payload.DeepClone();
        var result = await middleware.HandleRequestAsync(
            "textDocument/codeAction",
            payload,
            parameter => Task.FromResult(parameter));
        var notifications = 0;
        await middleware.HandleNotificationAsync(
            "textDocument/didChange",
            payload,
            parameter =>
            {
                parameter.Should().BeSameAs(payload);
                notifications++;
                return Task.CompletedTask;
            });

        result.Should().BeSameAs(payload);
        JToken.DeepEquals(result, original).Should().BeTrue();
        notifications.Should().Be(1);
    }

    [Fact]
    public async Task PropagatesRequestFailureAsync()
    {
        var failure = new InvalidOperationException("Server request failed.");
        Func<Task> action = () => new DiagnosticMiddleLayer().HandleRequestAsync(
            "textDocument/diagnostic",
            new JObject(),
            _ => Task.FromException<JToken>(failure));

        (await action.Should().ThrowAsync<InvalidOperationException>()).Which.Should().BeSameAs(failure);
    }
}
