using Microsoft.VisualStudio.Settings;

namespace KS.RustAnalyzer.Infrastructure;

public static class ForkMigration
{
    public const string OriginalExtensionId = "KS.RustAnalyzer.3a91e56b-fb28-4d85-b572-ec964abf8e31";
    public const string OptionsCollection = "michaelwikstrom.RustToolsForVisualStudio.Options";
    public const string OriginalOptionsCollection = "KS.RustAnalyzer.Infrastructure.Options";

    public static void MigrateOptions(WritableSettingsStore store)
    {
        const string marker = "UpstreamOptionsMigrated";
        if (store.CollectionExists(OptionsCollection) && store.PropertyExists(OptionsCollection, marker))
        {
            return;
        }

        store.CreateCollection(OptionsCollection);
        if (store.CollectionExists(OriginalOptionsCollection))
        {
            foreach (var name in new[] { nameof(Options.FormatOnSave), nameof(Options.ClippyOnSave), })
            {
                if (!store.PropertyExists(OptionsCollection, name) && store.PropertyExists(OriginalOptionsCollection, name))
                {
                    store.SetBoolean(OptionsCollection, name, store.GetBoolean(OriginalOptionsCollection, name));
                }
            }

            foreach (var name in new[] { nameof(Options.DefaultCargoClippyArgs), nameof(Options.DefaultCargoFmtArgs), })
            {
                if (!store.PropertyExists(OptionsCollection, name) && store.PropertyExists(OriginalOptionsCollection, name))
                {
                    store.SetString(OptionsCollection, name, store.GetString(OriginalOptionsCollection, name));
                }
            }
        }

        store.SetBoolean(OptionsCollection, marker, true);
    }
}
