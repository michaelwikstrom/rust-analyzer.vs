using System;
using System.Reflection;
using FluentAssertions;
using KS.RustAnalyzer.Infrastructure;
using Microsoft.VisualStudio.Settings;
using Moq;
using Xunit;

namespace KS.RustAnalyzer.UnitTests.Infrastructure;

[Trait("type", "UnitTests")]
public class ForkMigrationTests
{
    public interface IExtensionContract
    {
        string State { get; }
    }

    public interface IManagerContract
    {
        bool TryGetInstalledExtension(string id, out IExtensionContract extension);

        void Disable(IExtensionContract extension);
    }

    [Theory]
    [InlineData("Enabled", true)]
    [InlineData("Disabled", false)]
    [InlineData("PendingDisable", true)]
    public void ExplicitInterfaceServiceFindsOnlyTheExactOriginalAndDisablesThroughItsContract(string state, bool blocked)
    {
        var original = new ExtensionStub(state);
        var service = new ManagerStub(original);
        var manager = new ExtensionManagerAccess(service, typeof(IManagerContract));

        var found = manager.FindInstalled(ForkMigration.OriginalExtensionId);

        found.Should().BeSameAs(original);
        manager.IsEnabled(found).Should().Be(blocked);
        manager.FindInstalled("another.extension").Should().BeNull();
        manager.Disable(found);
        service.Disabled.Should().BeSameAs(original);
    }

    [Fact]
    public void CleanProfileAllowsActivationWithoutReadingExtensionState()
    {
        var manager = new ExtensionManagerAccess(new ManagerStub(null), typeof(IManagerContract));

        manager.IsEnabled(manager.FindInstalled(ForkMigration.OriginalExtensionId)).Should().BeFalse();
    }

    [Fact]
    public void ServiceFailurePropagatesInsteadOfTreatingTheOriginalAsAbsent()
    {
        var manager = new ExtensionManagerAccess(new ManagerStub(null, true), typeof(IManagerContract));
        Action query = () => manager.FindInstalled(ForkMigration.OriginalExtensionId);

        query.Should().Throw<TargetInvocationException>().WithInnerException<InvalidOperationException>();
    }

    [Fact]
    public void MigrationCopiesOnlyAllowedOptionsAndPreservesExistingForkValues()
    {
        var store = new Mock<WritableSettingsStore>(MockBehavior.Strict);
        store.Setup(value => value.CollectionExists(ForkMigration.OptionsCollection)).Returns(false);
        store.Setup(value => value.CollectionExists(ForkMigration.OriginalOptionsCollection)).Returns(true);
        store.Setup(value => value.CreateCollection(ForkMigration.OptionsCollection));
        store.Setup(value => value.PropertyExists(ForkMigration.OptionsCollection, It.IsAny<string>()))
            .Returns((string collection, string name) => name == nameof(Options.DefaultCargoFmtArgs));
        store.Setup(value => value.PropertyExists(ForkMigration.OriginalOptionsCollection, It.IsAny<string>())).Returns(true);
        store.Setup(value => value.GetBoolean(ForkMigration.OriginalOptionsCollection, nameof(Options.FormatOnSave))).Returns(false);
        store.Setup(value => value.GetBoolean(ForkMigration.OriginalOptionsCollection, nameof(Options.ClippyOnSave))).Returns(true);
        store.Setup(value => value.GetString(ForkMigration.OriginalOptionsCollection, nameof(Options.DefaultCargoClippyArgs))).Returns("--all-targets");
        store.Setup(value => value.SetBoolean(ForkMigration.OptionsCollection, nameof(Options.FormatOnSave), false));
        store.Setup(value => value.SetBoolean(ForkMigration.OptionsCollection, nameof(Options.ClippyOnSave), true));
        store.Setup(value => value.SetString(ForkMigration.OptionsCollection, nameof(Options.DefaultCargoClippyArgs), "--all-targets"));
        store.Setup(value => value.SetBoolean(ForkMigration.OptionsCollection, "UpstreamOptionsMigrated", true));

        ForkMigration.MigrateOptions(store.Object);

        store.VerifyAll();
        store.Verify(value => value.GetString(It.IsAny<string>(), "InstalledRlsVersion"), Times.Never);
    }

    [Fact]
    public void CompletedMigrationDoesNotReadOrOverwriteSettingsAgain()
    {
        var store = new Mock<WritableSettingsStore>(MockBehavior.Strict);
        store.Setup(value => value.CollectionExists(ForkMigration.OptionsCollection)).Returns(true);
        store.Setup(value => value.PropertyExists(ForkMigration.OptionsCollection, "UpstreamOptionsMigrated")).Returns(true);

        ForkMigration.MigrateOptions(store.Object);

        store.VerifyAll();
        store.VerifyNoOtherCalls();
    }

    private sealed class ExtensionStub : IExtensionContract
    {
        private readonly string _state;

        public ExtensionStub(string state)
        {
            _state = state;
        }

        string IExtensionContract.State => _state;
    }

    private sealed class ManagerStub : IManagerContract
    {
        private readonly IExtensionContract _original;
        private readonly bool _fail;

        public ManagerStub(IExtensionContract original, bool fail = false)
        {
            _original = original;
            _fail = fail;
        }

        public IExtensionContract Disabled { get; private set; }

        bool IManagerContract.TryGetInstalledExtension(string id, out IExtensionContract extension)
        {
            if (_fail)
            {
                throw new InvalidOperationException("Service unavailable.");
            }

            extension = id == ForkMigration.OriginalExtensionId ? _original : null;
            return extension != null;
        }

        void IManagerContract.Disable(IExtensionContract extension)
        {
            Disabled = extension;
        }
    }
}
