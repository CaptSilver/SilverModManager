using System.Text.Json;
using System.Text.Json.Serialization;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NexusMods.Paths;
using SilverModManager.Sdk;
using SilverModManager.Sdk.Settings;

namespace SilverModManager.Backend.Tests;

public class JsonStorageBackendAtomicSaveTests
{
    public record FragileSettings : ISettings
    {
        // Writing the value "bad" throws halfway through the document, after the opening brace is already out.
        [JsonConverter(typeof(FailOnBadConverter))]
        public string Name { get; init; } = "";

        public static string SettingsId => "Tests.FragileSettings";
        public static ISettingsBuilder Configure(ISettingsBuilder settingsBuilder) => settingsBuilder;
    }

    private sealed class FailOnBadConverter : JsonConverter<string>
    {
        public override string Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
            => reader.GetString() ?? "";

        public override void Write(Utf8JsonWriter writer, string value, JsonSerializerOptions options)
        {
            if (value == "bad") throw new JsonException("cannot write");
            writer.WriteStringValue(value);
        }
    }

    private static (JsonStorageBackend Backend, AbsolutePath Folder) Create()
    {
        var fileSystem = new InMemoryFileSystem(OSInformation.FakeUnix);
        var services = new ServiceCollection()
            .AddSingleton<IFileSystem>(fileSystem)
            .AddSingleton(new JsonSerializerOptions())
            .BuildServiceProvider();
        return (new JsonStorageBackend(NullLogger<JsonStorageBackend>.Instance, services), JsonStorageBackend.GetConfigsFolderPath(fileSystem));
    }

    [Fact]
    public void AFailedSaveLeavesThePreviousFileLoadable()
    {
        var (backend, _) = Create();
        backend.Save(new FragileSettings { Name = "good" }, key: null);

        backend.Save(new FragileSettings { Name = "bad" }, key: null);

        backend.Load<FragileSettings>(key: null).Should().Be(new FragileSettings { Name = "good" });
    }

    [Fact]
    public void AFailedSaveLeavesNoTemporaryFileBehind()
    {
        var (backend, folder) = Create();
        backend.Save(new FragileSettings { Name = "good" }, key: null);

        backend.Save(new FragileSettings { Name = "bad" }, key: null);

        folder.EnumerateFiles().Select(f => f.FileName).Should().BeEquivalentTo([$"{FragileSettings.SettingsId}.json"]);
    }

    [Fact]
    public void ASuccessfulSaveReplacesTheFileAndLeavesNoTemporaryFileBehind()
    {
        var (backend, folder) = Create();
        backend.Save(new FragileSettings { Name = "first" }, key: null);

        backend.Save(new FragileSettings { Name = "second" }, key: null);

        backend.Load<FragileSettings>(key: null).Should().Be(new FragileSettings { Name = "second" });
        folder.EnumerateFiles().Should().ContainSingle();
    }
}
