using System;
using System.Threading.Tasks;
using Microsoft.VisualStudio.LanguageServer.Client;
using Newtonsoft.Json.Linq;

namespace KS.RustAnalyzer.LanguageService;

public sealed class DiagnosticMiddleLayer : ILanguageClientMiddleLayer2<JToken>
{
    public bool CanHandle(string methodName) => methodName == "textDocument/diagnostic";

    public async Task<JToken> HandleRequestAsync(
        string methodName,
        JToken methodParam,
        Func<JToken, Task<JToken>> sendRequest)
    {
        var response = await sendRequest(methodParam).ConfigureAwait(false);
        if (CanHandle(methodName) && response is JObject report)
        {
            RemoveConstantResultId(report);
            if (report["relatedDocuments"] is JObject relatedDocuments)
            {
                foreach (var document in relatedDocuments.Properties())
                {
                    if (document.Value is JObject relatedReport)
                    {
                        RemoveConstantResultId(relatedReport);
                    }
                }
            }
        }

        return response;
    }

    public Task HandleNotificationAsync(
        string methodName,
        JToken methodParam,
        Func<JToken, Task> sendNotification) => sendNotification(methodParam);

    private static void RemoveConstantResultId(JObject report)
    {
        // The server reuses this ID for changed reports; VS otherwise retains stale diagnostics.
        if ((string)report["kind"] == "full" && (string)report["resultId"] == "rust-analyzer")
        {
            report.Remove("resultId");
        }
    }
}
