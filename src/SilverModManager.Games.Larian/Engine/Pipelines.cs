using System.Reactive;
using System.Xml;
using SilverModManager.Sdk.Hashes;
using Microsoft.Extensions.DependencyInjection;
using SilverModManager.Abstractions.Loadouts;
using SilverModManager.Games.Larian.Engine.Utils.PakParsing;
using NexusMods.Hashing.xxHash3;
using SilverModManager.MnemonicDB.Abstractions;
using SilverModManager.Sdk.FileStore;
using Polly;
using SilverModManager.Sdk.Resources;

namespace SilverModManager.Games.Larian.Engine;

public static class Pipelines
{
    public const string MetadataPipelineKey = nameof(MetadataPipelineKey);

    public static IServiceCollection AddPipelines(this IServiceCollection serviceCollection)
    {
        return serviceCollection.AddKeyedSingleton<IResourceLoader<FileIdentity, Outcome<LspkPackageFormat.PakMetaData>>>(
            serviceKey: MetadataPipelineKey,
            implementationFactory: static (serviceProvider, _) => CreateMetadataPipeline(
                fileStore: serviceProvider.GetRequiredService<IFileStore>(),
                connection: serviceProvider.GetRequiredService<IConnection>()
            )
        );
    }

    public static IResourceLoader<FileIdentity, Outcome<LspkPackageFormat.PakMetaData>> GetMetadataPipeline(IServiceProvider serviceProvider)
    {
        return serviceProvider.GetRequiredKeyedService<IResourceLoader<FileIdentity, 
            Outcome<LspkPackageFormat.PakMetaData>>>(serviceKey: MetadataPipelineKey);
    }
    
    private static IResourceLoader<FileIdentity, Outcome<LspkPackageFormat.PakMetaData>> CreateMetadataPipeline(IFileStore fileStore, IConnection connection)
    {
        // TODO: change pipeline to return C# 9 type unions instead of OneOf
        var pipeline = new FileStoreStreamLoader(fileStore)
            .ThenDo(Unit.Default,
                static (_, _, resource, _) =>
                {
                    try
                    {
                        var metaFileData = PakFileParser.ParsePakMeta(resource.Data, keepGameModuleDependencies: true);
                        return ValueTask.FromResult(resource.WithData(Outcome.FromResult(metaFileData)));
                    }
                    catch (Exception e) when (e is InvalidDataException or XmlException or IOException)
                    {
                        return ValueTask.FromResult(resource.WithData(Outcome.FromException<LspkPackageFormat.PakMetaData>(e)));
                    }
                }
            )
            .StoreInMemory(
                keySelector: static identity => identity,
                keyComparer: EqualityComparer<FileIdentity>.Default,
                shouldDeleteKey: (tuple, _) => ValueTask.FromResult(connection.Db.Datoms(LoadoutFile.Hash, tuple.Item1.XxHash3()).Count == 0)
            );

        return pipeline;
    }
}
