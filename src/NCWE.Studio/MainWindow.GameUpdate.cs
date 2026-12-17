// SPDX-License-Identifier: GPL-3.0-only
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using NCWE.Core;

namespace NCWE.Studio;

// A project made for another version of the game opens moved to the installed one
// (StudioSession.Rebased): what followed its objects, what was left out, and that saving keeps
// the file as it was beside it.
public sealed partial class MainWindow
{
    private void ShowRebasedOnce()
    {
        if (Session?.TakeRebased() is not { Changed: true } result) return;
        DispatcherQueue.TryEnqueue(async () =>
        {
            int followed = result.Kept + result.Moved + result.Unverified;
            var text = Loc.F("The game was updated since this project was saved: {0} of its sectors changed. {1} edits follow their objects in the new sectors.", result.Sectors, followed);
            if (result.Unverified > 0) text += "\n\n" + Loc.F("{0} of them were found by their place in the sector only, without the sector as the project saw it: check them in the view.", result.Unverified);
            if (result.Dropped.Length > 0) text += "\n\n" + Loc.F("{0} edits were left out, their objects are no longer in the game:", result.Dropped.Length) + "\n• " + string.Join("\n• ", result.Dropped.Take(40))
                + (result.Dropped.Length > 40 ? "\n…" : "");
            text += "\n\n" + Loc.T("Save the project to keep this. The file as it was stays beside it (.before-game-update).");
            try
            {
                await new ContentDialog
                {
                    XamlRoot = Root.XamlRoot, Title = Loc.T("Project moved to the installed version of the game"),
                    Content = new ScrollViewer { MaxHeight = 480, Content = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true } },
                    CloseButtonText = Loc.T("Close")
                }.ShowAsync();
            }
            // Another dialog is open: the status line keeps the summary.
            catch (System.Runtime.InteropServices.COMException) { if (Session is { } s) s.Status = text.Split("\n\n")[0]; }
        });
    }
}
