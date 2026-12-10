using System;
using System.IO;
using FluentAssertions;
using KS.RustAnalyzer.TestAdapter.Cargo;
using Xunit;

namespace KS.RustAnalyzer.TestAdapter.UnitTests.Cargo;

[Trait("type", "UnitTests")]
public class LibtestProtocolTests
{
    [Fact]
    public void StableListingKeepsRawNamesAndExcludesBenchmarks()
    {
        LibtestProtocol.ParseListing(new[] { "nested::case_1: test", "other: test", "speed: benchmark", "2 tests, 1 benchmark", })
            .Should().Equal("nested::case_1", "other");
    }

    [Fact]
    public void EmptySuiteRequiresTheStandardSummary()
    {
        LibtestProtocol.ParseListing(new[] { "0 tests, 0 benchmarks", }).Should().BeEmpty();
        Action empty = () => LibtestProtocol.ParseListing(Array.Empty<string>());
        empty.Should().Throw<InvalidDataException>();
    }

    [Theory]
    [InlineData("ok", 0)]
    [InlineData("FAILED", 101)]
    public void ShouldPanicUsesTheExactDecoratedName(string outcome, int code)
    {
        LibtestProtocol.GetSingleOutcome(new[] { "running 1 test", "test nested::panic - should panic ... " + outcome, }, "nested::panic", code).Should().Be(outcome);
    }

    [Fact]
    public void DebugPassRequiresAnExactLoneRecordAndZeroExit()
    {
        LibtestProtocol.GetDebugOutcome(new[] { "ok nested::works", }, "nested::works", 0).Should().Be("ok");
        Action missing = () => LibtestProtocol.GetDebugOutcome(Array.Empty<string>(), "nested::works", 0);
        Action extra = () => LibtestProtocol.GetDebugOutcome(new[] { "ok nested::works", "ok other", }, "nested::works", 0);
        Action aborted = () => LibtestProtocol.GetDebugOutcome(new[] { "ok nested::works", }, "nested::works", 1);
        missing.Should().Throw<InvalidDataException>();
        extra.Should().Throw<InvalidDataException>();
        aborted.Should().Throw<InvalidDataException>();
    }

    [Fact]
    public void CustomHarnessOutputIsNotSilentlyTreatedAsAnEmptySuite()
    {
        Action parse = () => LibtestProtocol.ParseListing(new[] { "Custom runner started", });
        parse.Should().Throw<InvalidDataException>();
    }

    [Theory]
    [InlineData("ok", 0)]
    [InlineData("FAILED", 101)]
    [InlineData("ignored", 0)]
    public void ExactResultMustAgreeWithExitStatus(string outcome, int exitCode)
    {
        LibtestProtocol.GetSingleOutcome(new[] { "running 1 test", "test nested::works ... " + outcome, }, "nested::works", exitCode)
            .Should().Be(outcome);
    }

    [Theory]
    [InlineData("running 0 tests", "test nested::works ... ok", 0)]
    [InlineData("running 1 test", "test another::works ... ok", 0)]
    [InlineData("running 1 test", "test nested::works ... ok", 1)]
    public void ZeroMismatchedOrAbortedTestsCannotPass(string count, string result, int exitCode)
    {
        Action parse = () => LibtestProtocol.GetSingleOutcome(new[] { count, result, }, "nested::works", exitCode);
        parse.Should().Throw<InvalidDataException>();
    }

    [Theory]
    [InlineData("--list")]
    [InlineData("--skip")]
    [InlineData("other_test")]
    [InlineData("--format=json")]
    [InlineData("-Zunstable-options")]
    public void ExecutionArgumentsCannotOverrideSelection(string argument)
    {
        Action validate = () => LibtestProtocol.ValidateExecutionArguments(new[] { argument, });
        validate.Should().Throw<InvalidOperationException>();
    }
}
