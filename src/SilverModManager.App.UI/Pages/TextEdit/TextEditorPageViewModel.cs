using System.Diagnostics;
using SilverModManager.Sdk.Hashes;
using System.IO.Hashing;
using System.Reactive;
using System.Reactive.Disposables;
using System.Reactive.Linq;
using System.Text;
using AvaloniaEdit.Document;
using JetBrains.Annotations;
using Microsoft.Extensions.Logging;
using SilverModManager.Abstractions.Loadouts;
using SilverModManager.Sdk.Settings;
using SilverModManager.App.UI.Extensions;
using SilverModManager.App.UI.Settings;
using SilverModManager.App.UI.Windows;
using SilverModManager.App.UI.WorkspaceSystem;
using SilverModManager.UI.Sdk.Icons;
using SilverModManager.MnemonicDB.Abstractions;
using SilverModManager.MnemonicDB.Abstractions.Query;
using NexusMods.Paths;
using SilverModManager.Sdk.FileStore;
using SilverModManager.Sdk.IO;
using SilverModManager.Sdk.Library;
using ReactiveUI;
using ReactiveUI.SourceGenerators;
using TextMateSharp.Grammars;
using Hash = NexusMods.Hashing.xxHash3.Hash;
using ObservableExtensions = R3.ObservableExtensions;

namespace SilverModManager.App.UI.Pages.TextEdit;

[UsedImplicitly]
public partial class TextEditorPageViewModel : APageViewModel<ITextEditorPageViewModel>, ITextEditorPageViewModel
{
    [Reactive] public partial TextEditorPageContext? Context { get; set; }

    [Reactive] public partial bool IsReadOnly { get; set; } = true;

    [Reactive] public partial bool IsModified { get; set; }

    private static readonly TextDocument EmptyDocument = new(new StringTextSource("")) { FileName = "empty.txt" };
    [Reactive] public partial TextDocument Document { get; set; } = EmptyDocument;

    public ReactiveCommand<Unit, Unit> SaveCommand { get; }
    private readonly ReactiveCommand<TextEditorPageContext, ValueTuple<TextEditorPageContext, string>> _loadFileCommand;

    [Reactive] public partial ThemeName Theme { get; set; }

    [Reactive] public partial double FontSize { get; set; }

    public TextEditorPageViewModel(
        ILogger<TextEditorPageViewModel> logger,
        IWindowManager windowManager,
        IFileStore fileStore,
        IConnection connection,
        ISettingsManager settingsManager,
        IErrorPresenter errorPresenter) : base(windowManager)
    {
        TabIcon = IconValues.FileEdit;
        TabTitle = "Text Editor";

        var initialSettings = settingsManager.Get<TextEditorSettings>();
        Theme = initialSettings.ThemeName;
        FontSize = initialSettings.FontSize;

        _loadFileCommand = ReactiveCommand.CreateFromTask<TextEditorPageContext, ValueTuple<TextEditorPageContext, string>>(async context =>
        {
            var identity = context.FileId.Match(
                f0: loadoutFileId => LoadoutFile.Load(connection.Db, loadoutFileId).Identity,
                f1: libraryFileId => LibraryFile.Load(connection.Db, libraryFileId).Identity
            );

            await using var stream = await fileStore.GetFileStream(identity);
            using var reader = new StreamReader(stream, Encoding.UTF8);
            var contents = await reader.ReadToEndAsync();

            return (context, contents);
        });

        var canSaveObservable = this.WhenAnyValue(
            vm => vm.Document,
            vm => vm.IsModified,
            vm => vm.IsReadOnly,
            (document, isModified, isReadOnly) => document != EmptyDocument && isModified && !isReadOnly
        );

        SaveCommand = ReactiveCommand.CreateFromTask(async () =>
        {
            Debug.Assert(Context is not null);

            var loadoutFileId = Context.FileId.AsT0;
            var text = Document.Text;

            // hash and store the new contents
            var bytes = Encoding.UTF8.GetBytes(text);
            var hash = Hash.From(XxHash3.HashToUInt64(bytes));
            var size = Size.From((ulong)bytes.Length);

            using (var streamFactory = new MemoryStreamFactory(Context.FilePath, new MemoryStream(bytes, writable: false)))
            {
                if (!await fileStore.HaveFile(FileIdentity.XxHash3(hash)))
                    await fileStore.BackupFiles([new ArchivedFileEntry(streamFactory, FileIdentity.XxHash3(hash), size)], deduplicate: false);
            }

            // update the file
            using (var tx = connection.BeginTransaction())
            {
                tx.Add(loadoutFileId, LoadoutFile.Hash, hash);
                tx.Add(loadoutFileId, LoadoutFile.Size, size);
                // TODO: Revise
                await tx.Commit();
            }

            IsModified = false;
        }, canSaveObservable);

        this.WhenActivated(disposables =>
        {
            SaveCommand.ThrownExceptions
                .Subscribe(ex =>
                {
                    var fileName = Context?.FilePath.FileName.ToString();
                    var activity = string.IsNullOrEmpty(fileName) ? "saving the file" : $"saving {fileName}";
                    _ = errorPresenter.Report(ex, activity);
                })
                .DisposeWith(disposables);

            _loadFileCommand.ThrownExceptions
                .Subscribe(ex =>
                {
                    var fileName = Context?.FilePath.FileName.ToString();
                    var activity = string.IsNullOrEmpty(fileName) ? "loading the file" : $"loading {fileName}";
                    _ = errorPresenter.Report(ex, activity);
                })
                .DisposeWith(disposables);

            this.WhenAnyValue(vm => vm.Context)
                .WhereNotNull()
                .Select(context =>
                {
                    var sliceDescriptor = context.FileId.Match(
                        f0: loadoutFileId => SliceDescriptor.Create(loadoutFileId),
                        f1: libraryFileId => SliceDescriptor.Create(libraryFileId)
                    );

                    return connection.ObserveDatoms(sliceDescriptor).Select(_ => context);
                })
                .Switch()
                .OffUi()
                .InvokeReactiveCommand(_loadFileCommand)
                .DisposeWith(disposables);

            this.WhenAnyObservable(vm => vm._loadFileCommand)
                .OnUI()
                .SubscribeWithErrorLogging(output =>
                {
                    var (context, contents) = output;
                    var filePath = context.FilePath;
                    var fileName = filePath.FileName.ToString();
                    TabTitle = fileName;

                    var document = new TextDocument(new StringTextSource(contents))
                    {
                        FileName = fileName,
                    };

                    Document = document;
                    IsReadOnly = context.IsReadOnly || context.FileId.IsT1;
                })
                .DisposeWith(disposables);

            ObservableExtensions.AsSystemObservable(settingsManager.GetChanges<TextEditorSettings>(prependCurrent: false))
                .OnUI()
                .SubscribeWithErrorLogging(settings =>
                {
                    Theme = settings.ThemeName;
                    FontSize = settings.FontSize;
                })
                .DisposeWith(disposables);

            this.WhenAnyValue(vm => vm.Theme, vm => vm.FontSize)
                // NOTE(erri120): Sample to prevent rapid changes when using scroll wheel to change font size
                .Sample(interval: TimeSpan.FromMilliseconds(500))
                .SubscribeWithErrorLogging(_ =>
                {
                    settingsManager.Update<TextEditorSettings>(settings => settings with
                    {
                        ThemeName = Theme,
                        FontSize = FontSize,
                    });
                })
                .DisposeWith(disposables);
        });
    }
}
