using Avalonia;

namespace WuwaSpinePlayer;

internal static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        var cmd = args.FirstOrDefault(a => !a.StartsWith("--")) ?? "";
        AppStage.ForceCpu = args.Contains("--cpu", StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i + 1 < args.Length; i++)
            if (args[i] is "--r" or "--recipe") AppStage.RecipeName = args[i + 1];

        if (cmd is "version" or "--version")
        {
            Console.WriteLine("WuwaSpinePlayer 0.4 M4");
            return 0;
        }
        if (cmd == "extract")
        {
            var only = args.SkipWhile(a => a != "extract").Skip(1).FirstOrDefault(a => !a.StartsWith("--"));
            var cfg = Config.Load();
            return Unpacker.Run(cfg, only);
        }
        if (cmd == "recipe-test")
        {
            var rest = args.SkipWhile(a => a != "recipe-test").Skip(1).ToList();
            return RecipeGoldenTest.Run(rest);
        }
        if (cmd == "spine-smoke")
        {
            var rest = args.SkipWhile(a => a != "spine-smoke").Skip(1).ToList();
            return Render.SpineSmoke.Run(rest);
        }
        if (cmd == "compose-smoke")
        {
            var rest = args.SkipWhile(a => a != "compose-smoke").Skip(1).ToList();
            return Render.ComposeSmoke.Run(rest);
        }
        if (cmd == "shot")
        {
            var rest = args.SkipWhile(a => a != "shot").Skip(1).ToList();
            return Export.ShotCommand.Run(rest);
        }
        if (cmd == "mp4")
        {
            var rest = args.SkipWhile(a => a != "mp4").Skip(1).ToList();
            return Export.Mp4Command.Run(rest);
        }
        if (cmd == "tri-bench")
        {
            var rest = args.SkipWhile(a => a != "tri-bench").Skip(1).ToList();
            return Export.TriBench.Run(rest);
        }
        if (cmd == "tri-dump")
        {
            var rest = args.SkipWhile(a => a != "tri-dump").Skip(1).ToList();
            return Export.TriDump.Run(rest);
        }
        if (cmd == "stage-bench")
        {
            var rest = args.SkipWhile(a => a != "stage-bench").Skip(1).ToList();
            return Export.StageBench.Run(rest);
        }

        // app mode (default)
        BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
        return 0;
    }

    public static AppBuilder BuildAvaloniaApp()
        => AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .LogToTrace();
}
