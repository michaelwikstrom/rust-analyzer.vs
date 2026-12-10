using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using EnsureThat;
using KS.RustAnalyzer.TestAdapter.Common;
using Microsoft.Extensions.Logging;

namespace KS.RustAnalyzer.TestAdapter.Cargo;

public sealed class CargoTestContainerSnapshot
{
    private readonly IToolchainService _cargo;
    private readonly ILogger _logger;

    public CargoTestContainerSnapshot(IToolchainService cargo, ILogger logger)
    {
        _cargo = EnsureArg.IsNotNull(cargo, nameof(cargo));
        _logger = EnsureArg.IsNotNull(logger, nameof(logger));
    }

    public static IEnumerable<PathEx> FindManifests(IEnumerable<string> roots, CancellationToken ct)
    {
        var pending = new Stack<string>(roots.Where(Directory.Exists).Distinct(StringComparer.OrdinalIgnoreCase));
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        while (pending.Count != 0)
        {
            ct.ThrowIfCancellationRequested();
            var directory = pending.Pop();
            if (!visited.Add(Path.GetFullPath(directory)))
            {
                continue;
            }

            var manifest = Path.Combine(directory, "Cargo.toml");
            if (File.Exists(manifest))
            {
                yield return (PathEx)manifest;
            }

            foreach (var child in Directory.EnumerateDirectories(directory))
            {
                var name = Path.GetFileName(child);
                if (name is not "target" and not ".git" and not ".vs" and not "node_modules" &&
                    (File.GetAttributes(child) & FileAttributes.ReparsePoint) == 0)
                {
                    pending.Push(child);
                }
            }
        }
    }

    public async Task<PathEx[]> CreateAsync(IEnumerable<PathEx> manifests, Func<PathEx, Task<BuildTargetInfo>> getSettings, CancellationToken ct, Action<Workspace.Package> observePackage = null)
    {
        var containers = new List<PathEx>();
        var seen = new HashSet<PathEx>();
        foreach (var manifest in manifests)
        {
            ct.ThrowIfCancellationRequested();
            if (seen.Contains(manifest))
            {
                continue;
            }

            using var metadata = new MetadataService(_cargo, manifest.GetDirectoryName(), _logger);
            var package = await metadata.GetPackageAsync(manifest, ct);
            foreach (var member in package.Parent.Packages)
            {
                observePackage?.Invoke(member);
                if (!seen.Add(member.ManifestPath))
                {
                    continue;
                }

                var settings = await getSettings(member.ManifestPath);
                var profile = settings.Profile;
                foreach (var item in member.GetTestContainers(profile))
                {
                    ct.ThrowIfCancellationRequested();
                    Directory.CreateDirectory(item.Container.GetDirectoryName());
                    await item.Container.WriteTestContainerAsync(member.ManifestPath, member.Parent.TargetDirectory, settings.AdditionalTestDiscoveryArguments, settings.AdditionalTestExecutionArguments, settings.TestExecutionEnvironment, profile, Array.Empty<PathEx>(), ct, item.Target.GetTestTargetId());
                    containers.Add(item.Container);
                }
            }
        }

        return containers.ToArray();
    }
}
