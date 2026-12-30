using System.Text;
using Avalonia.Threading;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using NexusMods.Hashing.xxHash3;
using NexusMods.Paths;
using NSubstitute;
using SilverModManager.Abstractions.Loadouts;
using SilverModManager.App.UI.Pages.TextEdit;
using SilverModManager.App.UI.Windows;
using SilverModManager.Sdk.FileStore;
using SilverModManager.Sdk.Games;
using SilverModManager.Sdk.Hashes;
using SilverModManager.Sdk.Loadouts;

namespace SilverModManager.UI.Tests.Pages;

/// <summary>
/// Failures while loading or saving a file in the text editor must reach the user through
/// <see cref="IErrorPresenter"/> rather than disappearing into ReactiveUI's log-only handler.
/// </summary>
public class TextEditorPageViewModelTests(IServiceProvider provider) : AUiTest(provider)
{
    private async Task<(LoadoutFileId FileId, FileIdentity Identity)> SeedLoadoutFile(string name, string content)
    {
        var loadout = await SeedLoadoutRow(GameStore.Steam, $"text-editor-{Guid.NewGuid():N}");
        var bytes = Encoding.UTF8.GetBytes(content);
        var hash = bytes.xxHash3();
        var path = new GamePath(LocationId.Game, name);

        using var tx = Connection.BeginTransaction();
        var group = new LoadoutItemGroup.New(tx, out var groupId)
        {
            IsGroup = true,
            LoadoutItem = new LoadoutItem.New(tx, groupId) { LoadoutId = loadout.LoadoutId, Name = "Editable Mod" },
        };
        var file = new LoadoutFile.New(tx, out var fileId)
        {
            LoadoutItemWithTargetPath = new LoadoutItemWithTargetPath.New(tx, fileId)
            {
                LoadoutItem = new LoadoutItem.New(tx, fileId) { LoadoutId = loadout.LoadoutId, ParentId = group.Id, Name = name },
                TargetPath = path.ToGamePathParentTuple(loadout.LoadoutId),
            },
            Hash = hash,
            Size = Size.From((ulong)bytes.Length),
        };
        var result = await tx.Commit();
        return (LoadoutFileId.From(result[file.Id].Value), FileIdentity.XxHash3(hash));
    }

    private TextEditorPageViewModel CreateViewModel(IFileStore fileStore, IErrorPresenter errorPresenter)
    {
        var services = new ServiceOverrides(
            Provider,
            (typeof(IFileStore), fileStore),
            (typeof(IErrorPresenter), errorPresenter));
        return ActivatorUtilities.CreateInstance<TextEditorPageViewModel>(services);
    }

    [Fact]
    public async Task SaveFailure_ReportsErrorThroughErrorPresenter()
    {
        var (fileId, identity) = await SeedLoadoutFile("settings.ini", "initial=1");
        var fileStore = Substitute.For<IFileStore>();
        fileStore.GetFileStream(identity, Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromResult<Stream>(new MemoryStream(Encoding.UTF8.GetBytes("initial=1"))));
        fileStore.HaveFile(Arg.Any<FileIdentity>()).Returns(ValueTask.FromResult(false));
        fileStore.BackupFiles(Arg.Any<IEnumerable<ArchivedFileEntry>>(), Arg.Any<bool>(), Arg.Any<CancellationToken>(), Arg.Any<IProgress<double>?>())
            .Returns(_ => Task.FromException(new IOException("Disk full")));

        var reported = new TaskCompletionSource<(Exception Exception, string Activity)>(TaskCreationOptions.RunContinuationsAsynchronously);
        var errorPresenter = Substitute.For<IErrorPresenter>();
        errorPresenter.Report(Arg.Any<Exception>(), Arg.Any<string>())
            .Returns(call =>
            {
                reported.TrySetResult((call.Arg<Exception>(), call.Arg<string>()));
                return Task.CompletedTask;
            });

        var vm = CreateViewModel(fileStore, errorPresenter);
        vm.Context = new TextEditorPageContext
        {
            FileId = fileId,
            FilePath = RelativePath.FromUnsanitizedInput("settings.ini"),
            IsReadOnly = false,
        };

        using var activation = await Dispatcher.UIThread.InvokeAsync(() => vm.Activator.Activate());
        await EventuallyOnUi(() => vm.Document.Text.Should().Be("initial=1"));

        await OnUi(() =>
        {
            vm.Document.Text = "initial=2";
            vm.IsModified = true;
            vm.SaveCommand.Execute().Subscribe(_ => { }, _ => { });
        });

        var completed = await Task.WhenAny(reported.Task, Task.Delay(TimeSpan.FromSeconds(2)));
        completed.Should().BeSameAs(reported.Task, "a save failure must be reported through IErrorPresenter");
        var (exception, activity) = await reported.Task;
        exception.Should().BeOfType<IOException>().Which.Message.Should().Be("Disk full");
        activity.Should().Contain("settings.ini");
    }

    [Fact]
    public async Task LoadFailure_ReportsErrorThroughErrorPresenter()
    {
        var (fileId, identity) = await SeedLoadoutFile("broken.ini", "content");
        var fileStore = Substitute.For<IFileStore>();
        fileStore.GetFileStream(identity, Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromException<Stream>(new FileNotFoundException("Blob missing")));

        var reported = new TaskCompletionSource<(Exception Exception, string Activity)>(TaskCreationOptions.RunContinuationsAsynchronously);
        var errorPresenter = Substitute.For<IErrorPresenter>();
        errorPresenter.Report(Arg.Any<Exception>(), Arg.Any<string>())
            .Returns(call =>
            {
                reported.TrySetResult((call.Arg<Exception>(), call.Arg<string>()));
                return Task.CompletedTask;
            });

        var vm = CreateViewModel(fileStore, errorPresenter);
        vm.Context = new TextEditorPageContext
        {
            FileId = fileId,
            FilePath = RelativePath.FromUnsanitizedInput("broken.ini"),
            IsReadOnly = false,
        };

        using var activation = await Dispatcher.UIThread.InvokeAsync(() => vm.Activator.Activate());

        var completed = await Task.WhenAny(reported.Task, Task.Delay(TimeSpan.FromSeconds(2)));
        completed.Should().BeSameAs(reported.Task, "a load failure must be reported through IErrorPresenter");
        var (exception, activity) = await reported.Task;
        exception.Should().BeOfType<FileNotFoundException>().Which.Message.Should().Be("Blob missing");
        activity.Should().Contain("broken.ini");
    }

    private sealed class ServiceOverrides(IServiceProvider inner, params (Type ServiceType, object Instance)[] overrides) : IServiceProvider
    {
        public object? GetService(Type serviceType)
        {
            foreach (var (type, instance) in overrides)
            {
                if (type == serviceType) return instance;
            }
            return inner.GetService(serviceType);
        }
    }
}
