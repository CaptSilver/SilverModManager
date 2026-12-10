using SilverModManager.Sdk.Errors;
using SilverModManager.App.UI.Controls.DragAndDrop;
using Microsoft.Extensions.Logging;
using SilverModManager.Abstractions.Collections;
using SilverModManager.App.UI.Dialog;
using SilverModManager.App.UI.Dialog.Enums;
using SilverModManager.App.UI.Pages.Collections.Update;
using SilverModManager.App.UI.Resources;
using SilverModManager.App.UI.Windows;
using SilverModManager.Collections;
using SilverModManager.Sdk;
using SilverModManager.Sdk.Jobs;
using SilverModManager.UI.Sdk;
using SilverModManager.UI.Sdk.Dialog;
using SilverModManager.UI.Sdk.Dialog.Enums;
using Microsoft.Extensions.DependencyInjection;

namespace SilverModManager.App.UI.Pages.CollectionDownload;

/// <summary>
/// Drives an <see cref="ICollectionUpdate"/> from the review to the toast: the user's go-ahead, the download, the update
/// itself, the question about dropped mods and the error report.
/// </summary>
internal static class CollectionUpdateFlow
{
    /// <summary>What the toast after an update says.</summary>
    public static string ResultText(CollectionUpdateResult result, int revision = 0)
    {
        if (result.Error is not null) return string.Format(Language.ToastNotification_Collection_update_interrupted, revision, MarkdownText.Message(result.Error));

        var text = result.Failed.Count == 0
            ? Language.ToastNotification_Collection_updated
            : string.Format(Language.ToastNotification_Collection_updated_with_failures, ModCount.Text(result.Failed.Count));
        if (result.Failed.Count == 0 && (result.SkippedRules.Count > 0 || result.Pending.Count > 0)) text += ".";
        if (result.Pending.Count > 0)
            text += result.Pending.Count == 1 ? Language.ToastNotification_Collection_update_one_needs_review : string.Format(Language.ToastNotification_Collection_update_need_review, result.Pending.Count);
        if (result.OldVersionsKept > 0) text += Language.ToastNotification_Collection_update_kept_old_versions;
        if (result.SkippedRules.Count > 0) text += string.Format(Language.ToastNotification_Collection_update_skipped_rules, result.SkippedRules.Count);
        return text;
    }

    internal static readonly ButtonDefinitionId UndoId = ButtonDefinitionId.From("undo-update");

    /// <summary>
    /// One press of "Update to…": the review, the user's go-ahead, the download if the library lacks something, the
    /// update itself and the toast. What differs between sources lives behind <see cref="ICollectionUpdate"/>.
    /// </summary>
    public static async Task Run(
        IServiceProvider serviceProvider,
        IWindowManager windowManager,
        IWindowNotificationService notifications,
        ICollectionUpdate update,
        CancellationToken cancellationToken)
    {
        var logger = serviceProvider.GetRequiredService<ILogger<CollectionDownloadViewModel>>();
        try
        {
            if (await Prepare(windowManager, logger, update, cancellationToken) is not { } skipMissing) return;

            var outcome = await update.Apply(skipMissing, cancellationToken);
            var succeeded = outcome is { Error: null, Failed: 0, Warnings: 0 };
            if (outcome.Error is not null) logger.LogError(outcome.Error, "Updating `{Name}` to {To} stopped early", update.Name, update.NewVersionText);
            notifications.ShowToast(outcome.ToastText, succeeded ? ToastNotificationVariant.Success : ToastNotificationVariant.Failure);

            if (outcome is { Error: not null, Undo: { } undo } && await OfferUndo(windowManager, notifications, logger, update, outcome, undo)) return;

            var toRemove = outcome.DroppedPromptRevision is { } revision
                ? await DroppedModsPrompt.Ask(windowManager, update.Name, revision, outcome.DroppedToAsk)
                : await DroppedModsPrompt.Ask(windowManager, update.Name, update.NewVersionText, outcome.DroppedToAsk);
            if (toRemove.Count > 0) await CollectionUpdater.RemoveDropped(serviceProvider, toRemove);
        }
        catch (Exception e) when (!TimeoutDetection.IsRealCancellation(e))
        {
            // Not rethrown: the commands that call this have no error handler, so a throw would swallow the explanation.
            logger.LogError(e, "Updating `{Name}` to {To} failed", update.Name, update.NewVersionText);
            notifications.ShowToast(string.Format(Language.CollectionUpdate_Failed, MarkdownText.InlineMidLine(update.Name), MarkdownText.InlineMidLine(update.NewVersionText), MarkdownText.Message(e)), ToastNotificationVariant.Failure);
        }
    }

    /// <summary>
    /// Everything before the update is written: the review, the user's go-ahead and the download. Returns whether to skip
    /// the archives that are still missing, or null when the update should not go on. A refusal here is on purpose and
    /// its message says what to change, so it is a plain dialog, not a stack trace; the update has not started, which
    /// is what the dialog says. A refusal from later steps is not caught here: by then the update may have been applied.
    /// </summary>
    private static async Task<bool?> Prepare(IWindowManager windowManager, ILogger logger, ICollectionUpdate update, CancellationToken cancellationToken)
    {
        try
        {
            // The review can fetch the new list and hash archives; the progress dialog shows that and can stop it.
            var checkedUpdate = await CollectionUpdateProgressDialog.Run(
                windowManager,
                string.Format(Language.CollectionUpdate_Menu_UpdateTo, update.NewVersionText),
                Language.CollectionUpdate_Progress_Checking,
                async (progress, ct) => new ReviewedUpdate(await update.Review(progress, ct), await update.IsDownloaded(ct)),
                cancellationToken);
            if (checkedUpdate is null) return null;

            var (review, isDownloaded) = checkedUpdate;
            var (dialog, choices) = CollectionUpdateReviewDialog.Create(update, review, isDownloaded);
            var answer = await windowManager.ShowDialog(dialog, DialogWindowType.Modal);
            if (answer.ButtonId != ButtonDefinitionId.Accept) return null;

            if (!isDownloaded)
            {
                switch (await update.Download(cancellationToken))
                {
                    case CollectionUpdateDownload.CantDownload:
                        // The source already said why (login, premium).
                        return null;
                    case CollectionUpdateDownload.NotAllDownloaded:
                        if (!await ResolveMissing(windowManager, logger, update, cancellationToken)) return null;
                        break;
                }
            }

            return choices.SkipMissing;
        }
        catch (UserFacingException e)
        {
            logger.LogWarning(e, "Updating `{Name}` to {To} was refused: {Reason}", update.Name, update.NewVersionText, e.Message);
            await windowManager.ShowDialog(
                DialogFactory.CreateStandardDialog(
                    Language.CollectionUpdate_Refused_Title,
                    new StandardDialogParameters { Text = string.Format(Language.CollectionUpdate_Refused_Text, MarkdownText.InlineMidLine(update.Name), MarkdownText.InlineMidLine(update.NewVersionText), MarkdownText.Message(e)) },
                    [DialogStandardButtons.Close]),
                DialogWindowType.Modal);
            return null;
        }
    }

    internal static readonly ButtonDefinitionId OpenMissingPagesId = ButtonDefinitionId.From("open-missing-pages");
    internal static readonly ButtonDefinitionId CheckAgainId = ButtonDefinitionId.From("check-again");

    /// <summary>
    /// The download step ended with archives still missing. Logs what is missing, tells the user in a dialog and, for the
    /// archives that need the user's browser, opens their pages on request. "Check again" asks the update whether
    /// everything is there now. Returns whether the update can go on to be applied.
    /// </summary>
    private static async Task<bool> ResolveMissing(IWindowManager windowManager, ILogger logger, ICollectionUpdate update, CancellationToken cancellationToken)
    {
        // Each re-read is made before the earlier list is released: a source that keeps its rows only while a list is
        // held (the acquirer drops them otherwise) must never see a moment with none.
        IMissingArchives? previous = null;
        try
        {
            while (true)
            {
                var missing = await update.Missing(cancellationToken);
                previous?.Dispose();
                previous = missing;

                if (missing.Archives.Count == 0)
                    logger.LogWarning("Updating `{Name}` to {To} stopped: the download step left archives missing that the source could not name", update.Name, update.NewVersionText);
                else
                    logger.LogWarning(
                        "Updating `{Name}` to {To} stopped: the download step left {Count} archives missing: {Archives}",
                        update.Name, update.NewVersionText, missing.Archives.Count, string.Join("; ", missing.Archives.Select(static archive => $"{archive.Name} ({archive.Reason})")));

                ButtonDefinitionId pressed;
                do
                {
                    pressed = (await windowManager.ShowDialog(MissingDialog(update, missing.Archives, missing.HasPagesToOpen, missing.HasPagesToReopen), DialogWindowType.Modal)).ButtonId;
                    if (pressed != OpenMissingPagesId) continue;

                    try
                    {
                        var opened = await missing.OpenPages(cancellationToken);
                        logger.LogInformation("Opened {Count} download pages for the missing archives of `{Name}`", opened, update.Name);
                    }
                    catch (UserFacingException e)
                    {
                        logger.LogWarning(e, "The download pages of the missing archives of `{Name}` were not opened: {Reason}", update.Name, e.Message);
                        await windowManager.ShowDialog(
                            DialogFactory.CreateStandardDialog(Language.CollectionUpdate_Missing_NotOpened_Title, new StandardDialogParameters { Text = MarkdownText.Message(e) }, [DialogStandardButtons.Close]),
                            DialogWindowType.Modal);
                        continue;
                    }

                    // Everything may have arrived while the pages were opened. A list with nothing in it is the dialog
                    // for a source that could not name the archives, so the update is checked instead.
                    if (missing.Archives.Count == 0) pressed = CheckAgainId;
                } while (pressed == OpenMissingPagesId);

                if (pressed != CheckAgainId) return false;
                if (await update.IsDownloaded(cancellationToken)) return true;
            }
        }
        finally
        {
            previous?.Dispose();
        }
    }

    private static IDialog MissingDialog(ICollectionUpdate update, IReadOnlyList<MissingArchive> archives, bool canOpenPages, bool canReopenPages)
    {
        var name = MarkdownText.InlineMidLine(update.Name);
        var version = MarkdownText.InlineMidLine(update.NewVersionText);
        var text = archives.Count == 0
            ? string.Format(Language.CollectionUpdate_NotAllDownloaded, name, version)
            : string.Format(
                Language.CollectionUpdate_Missing_Text,
                name,
                version,
                string.Join("\n", archives.Select(static archive => $"- {MarkdownText.InlineMidLine(archive.Name)}: {MarkdownText.InlineMidLine(archive.Reason)}")));

        List<DialogButtonDefinition> buttons = [DialogStandardButtons.Close];
        if (canOpenPages) buttons.Add(new DialogButtonDefinition(Language.CollectionUpdate_Missing_OpenPages, OpenMissingPagesId, ButtonAction.None, ButtonStyling.Default));
        else if (canReopenPages) buttons.Add(new DialogButtonDefinition(Language.CollectionUpdate_Missing_OpenPagesAgain, OpenMissingPagesId, ButtonAction.None, ButtonStyling.Default));
        buttons.Add(new DialogButtonDefinition(Language.CollectionUpdate_Missing_CheckAgain, CheckAgainId, ButtonAction.Accept, ButtonStyling.Primary));
        return DialogFactory.CreateStandardDialog(Language.CollectionUpdate_Missing_Title, new StandardDialogParameters { Text = text }, buttons.ToArray());
    }

    private sealed record ReviewedUpdate(CollectionUpdateReview Review, bool IsDownloaded);

    /// <summary>
    /// The update stopped after writing a restore point. A dialog (a control that always works, unlike a toast button)
    /// offers to put the list back. Returns whether the user undid it.
    /// </summary>
    private static async Task<bool> OfferUndo(
        IWindowManager windowManager,
        IWindowNotificationService notifications,
        ILogger logger,
        ICollectionUpdate update,
        CollectionUpdateOutcome outcome,
        Func<CancellationToken, Task> undo)
    {
        var dialog = DialogFactory.CreateStandardDialog(
            Language.CollectionUpdate_UndoOffer_Title,
            new StandardDialogParameters { Text = string.Format(Language.CollectionUpdate_UndoOffer_Text, MarkdownText.ToPlain(outcome.ToastText), update.Name) },
            [
                DialogStandardButtons.Close,
                new DialogButtonDefinition(Language.CollectionUpdate_Undo, UndoId, ButtonAction.Accept, ButtonStyling.Primary),
            ]
        );
        var answer = await windowManager.ShowDialog(dialog, DialogWindowType.Modal);
        if (answer.ButtonId != UndoId) return false;

        try
        {
            await undo(CancellationToken.None);
        }
        catch (Exception e)
        {
            logger.LogError(e, "Undoing the update of `{Name}` to {To} failed", update.Name, update.NewVersionText);
            notifications.ShowToast(MarkdownText.Message(e), ToastNotificationVariant.Failure);
            return false;
        }

        notifications.ShowToast(string.Format(Language.CollectionUpdate_Undone, MarkdownText.InlineMidLine(update.Name), MarkdownText.InlineMidLine(update.CurrentVersionText)), ToastNotificationVariant.Success);
        return true;
    }
}
