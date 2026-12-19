// SPDX-License-Identifier: GPL-3.0-only
namespace NCWE.Studio;

// One executable, three roles: the editor (XAML); with --cache-worker, the headless
// preflight worker that converts game data into the shared disk cache (in its own process
// so its decoding never pauses the editor's garbage collector); with --anim-import-worker,
// the reader of one animation file (Session/AnimationImportWorker).
public static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        HookSetup.InstallEarly();
        if (args.Contains("--cache-worker")) return CacheWorker.Run(args);
        if (args.Contains("--anim-import-worker")) return Session.AnimationImportWorker.Run(args);
        XamlGeneratedProgram.XamlGeneratedMain();
        return 0;
    }
}
