using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using KS.RustAnalyzer.TestAdapter.Common;
using Newtonsoft.Json.Linq;

namespace KS.RustAnalyzer.TestAdapter.Cargo;

public sealed class TestExecutableArtifact
{
    public PathEx Executable { get; set; }

    public PathEx Source { get; set; }

    public string TargetId { get; set; }

    public static string Identity(string packageId, IEnumerable<string> kinds, string name, string source)
    {
        return string.Join("|", packageId, string.Join(",", kinds), name, Path.GetFullPath(source));
    }

    public static IEnumerable<TestExecutableArtifact> Parse(IEnumerable<string> lines)
    {
        foreach (var line in lines.Where(value => value.TrimStart().StartsWith("{", StringComparison.Ordinal)))
        {
            var executable = BuildJsonOutputParser.ParseTestExecutable(line);
            if (!executable.HasValue)
            {
                continue;
            }

            var record = JObject.Parse(line);
            var target = record["target"];
            yield return new TestExecutableArtifact
            {
                Executable = executable.Value,
                Source = (PathEx)(string)target["src_path"],
                TargetId = Identity((string)record["package_id"], target["kind"].Values<string>(), (string)target["name"], (string)target["src_path"]),
            };
        }
    }
}
