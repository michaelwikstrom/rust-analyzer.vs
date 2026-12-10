using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using KS.RustAnalyzer.TestAdapter.Cargo;
using KS.RustAnalyzer.TestAdapter.Common;
using Microsoft.Extensions.Logging;
using Microsoft.VisualStudio.TestPlatform.ObjectModel;
using MelLogger = Microsoft.Extensions.Logging.ILogger;

namespace KS.RustAnalyzer.TestAdapter;

public static class TestDiscovererCommon
{
    public static readonly TestProperty TargetIdentityProperty = TestProperty.Register("RustTools.TargetIdentity", "Rust target", typeof(string), typeof(TestCase));
    public static readonly TestProperty RustNameProperty = TestProperty.Register("RustTools.TestName", "Rust test name", typeof(string), typeof(TestCase));
    public static readonly TestProperty IgnoredProperty = TestProperty.Register("RustTools.Ignored", "Ignored", typeof(bool), typeof(TestCase));
    private static readonly Regex TestExecutableFingerPrintCracker = new(@"^(.*)\-[\da-f]{16}$", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    public static string RustFQN2TestExplorerFQN(this string rustTestFQN, PathEx exe)
    {
        var strippedExe = (string)exe.GetFileNameWithoutExtension();
        var m = TestExecutableFingerPrintCracker.Match(strippedExe);
        if (m.Success)
        {
            strippedExe = m.Groups[1].Value;
        }

        return $"{strippedExe}.{rustTestFQN.Replace("::", ".")}";
    }

    public static string FullyQualifiedNameRustFormat(this TestCase @this) => @this.FullyQualifiedName.StripNamespace().Replace(".", "::");

    public static string StripNamespace(this string testName) => string.Join(".", testName.Split('.').Skip(1));

    internal static async Task<IEnumerable<Task<TestSuiteInfo>>> FindTestsInSourceAsync(
        this TestContainer tc,
        IFeatureUsageTelemetry telemetry,
        MelLogger toolchainLogger,
        MelLogger processLogger,
        CancellationToken ct,
        bool forDebugging)
    {
        return await new ToolchainService(
                telemetry,
                toolchainLogger,
                processLogger)
            .GetTestSuiteInfoAsync(tc, tc.Profile, ct, forDebugging);
    }

    internal static async Task<IEnumerable<(TestSuiteInfo TSI, IEnumerable<TestCase> TCs)>> DiscoverTestCasesFromOneSourceAsync(
        this TestContainer tc,
        IFeatureUsageTelemetry telemetry,
        MelLogger logger,
        MelLogger toolchainLogger,
        MelLogger processLogger,
        CancellationToken ct,
        bool forDebugging = false)
    {
        logger.LogInformation(
            new EventId(1, "TestCaseDiscoveryStarted"),
            "Starting discovery of tests from {Source}.",
            tc.ThisPath);
        var ret = new List<(TestSuiteInfo, IEnumerable<TestCase>)>();
        foreach (var suite in await tc.FindTestsInSourceAsync(
            telemetry,
            toolchainLogger,
            processLogger,
            ct,
            forDebugging))
        {
            var tsi = await suite;
            var testCaseInfos = tsi.Tests.Select(t => CreateTestCaseFromTest(tsi.Container.ThisPath, tsi.Exe, tsi.TargetId, t));
            ret.Add((tsi, testCaseInfos));
        }

        return ret;
    }

    private static TestCase CreateTestCaseFromTest(PathEx testContainer, PathEx testExe, string targetId, TestSuiteInfo.TestInfo test)
    {
        var fqn = test.FQN.RustFQN2TestExplorerFQN(testExe);
        var result = new TestCase
        {
            CodeFilePath = test.SourcePath,
            LineNumber = test.StartLine,
            DisplayName = fqn.Split('.').Last(),
            ExecutorUri = new Uri(Constants.ExecutorUriString),
            FullyQualifiedName = fqn,
            Source = testContainer,
        };
        result.SetPropertyValue(TargetIdentityProperty, targetId);
        result.SetPropertyValue(RustNameProperty, test.FQN);
        result.SetPropertyValue(IgnoredProperty, test.Skipped);
        return result;
    }
}
