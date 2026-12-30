using System.Reactive;
using Microsoft.Extensions.DependencyInjection;
using SilverModManager.Abstractions.Collections;
using SilverModManager.MnemonicDB.Abstractions;
using SilverModManager.Sdk.Jobs;

namespace SilverModManager.Collections;

public static partial class CollectionUpdater
{
    /// <summary>
    /// Runs <paramref name="work"/> on the collection while nothing else installs into it, updates it or repairs it. It is reported as an
    /// update meanwhile, so an open page keeps its install actions off.
    /// </summary>
    /// <param name="refuse">Makes the exception that reports why the work did not run (the collection is being installed or updated, or is gone), so each caller words its own refusal.</param>
    /// <exception cref="Exception">The one <paramref name="refuse"/> makes; <paramref name="work"/> did not run.</exception>
    public static async Task RunExclusive(IServiceProvider serviceProvider, NexusCollectionLoadoutGroup.ReadOnly group, Func<string, Exception> refuse, Func<Task> work, CancellationToken cancellationToken)
    {
        var key = KeyOf(group);
        if (IsUpdating(key))
            throw refuse("The collection is being updated. Wait for it to finish, then try again.");

        await WithExclusive(key, async () =>
        {
            var current = NexusCollectionLoadoutGroup.Load(serviceProvider.GetRequiredService<IConnection>().Db, group.Id);
            if (!current.IsValid()) throw refuse("The collection is no longer installed in this loadout.");
            if (CollectionJobs.IsBusy(serviceProvider.GetRequiredService<IJobMonitor>(), current.Collection.Id, current.AsCollectionGroup().AsLoadoutItemGroup().AsLoadoutItem().LoadoutId))
                throw refuse("The collection is still being installed. Wait for it to finish, or cancel it, then try again.");

            await work();
            return Unit.Default;
        }, cancellationToken);
    }
}
