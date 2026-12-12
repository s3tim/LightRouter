using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Forms;
using LightRouter.Configuration;

namespace LightRouter.Hosting;

public sealed class CliOptions
{
    public bool ConsoleMode { get; private set; }
    public bool Headless { get; private set; }
    public bool TrayMode { get; private set; } = true;
    public bool Autostart { get; private set; }
    public string? DataDir { get; private set; }
    public string? ListenUrl { get; private set; }

    public static CliOptions Parse(string[] args)
    {
        var o = new CliOptions();
        for (int i = 0; i < args.Length; i++)
        {
            var a = args[i];
            switch (a.ToLowerInvariant())
            {
                case "--console":
                case "-c":
                    o.ConsoleMode = true;
                    o.TrayMode = false;
                    break;
                case "--headless":
                    o.Headless = true;
                    o.TrayMode = false;
                    break;
                case "--tray":
                    o.TrayMode = true;
                    break;
                case "--autostart":
                    o.Autostart = true;
                    break;
                case "--data-dir":
                case "--data":
                    if (i + 1 < args.Length) o.DataDir = args[++i];
                    break;
                case "--port":
                    if (i + 1 < args.Length && int.TryParse(args[++i], out var port))
                        o.ListenUrl = $"http://127.0.0.1:{port}";
                    break;
            }
        }
        return o;
    }
}

internal static class ConsoleAttach
{
    private const int AttachParentProcess = -1;

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AttachConsole(int dwProcessId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AllocConsole();

    public static void TryAttach()
    {
        try
        {
            if (!AttachConsole(AttachParentProcess))
                AllocConsole();
            var stdout = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false)) { AutoFlush = true };
            var stderr = new StreamWriter(Console.OpenStandardError(), new UTF8Encoding(false)) { AutoFlush = true };
            Console.SetOut(stdout);
            Console.SetError(stderr);
        }
        catch
        {
            // No console available: logging still goes to the file.
        }
    }
}

public static class AppBootstrap
{
    public static int Run(string[] args)
    {
        var cli = CliOptions.Parse(args);
        if (cli.ConsoleMode) ConsoleAttach.TryAttach();

        var paths = AppPaths.Resolve(cli.DataDir);

        using var mutex = new Mutex(true, @"Local\LightRouter.SingleInstance", out var createdNew);
        if (!createdNew)
        {
            OpenPanel(paths);
            return 0;
        }

        if (cli.TrayMode && !cli.ConsoleMode)
        {
            try
            {
                Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
            }
            catch { }
        }

        var options = new RuntimeOptions
        {
            Args = args,
            ConsoleMode = cli.ConsoleMode,
            TrayMode = cli.TrayMode,
            Autostart = cli.Autostart,
            DataDir = cli.DataDir,
            ListenUrl = cli.ListenUrl
        };

        RouterApplication router;
        try
        {
            router = LightRouterHost.Build(options);
        }
        catch (Exception ex)
        {
            Fail(paths, "Не удалось инициализировать LightRouter", ex, cli.ConsoleMode);
            return 2;
        }

        try
        {
            router.StartAsync().GetAwaiter().GetResult();
        }
        catch (Exception ex)
        {
            Fail(paths, $"Не удалось запустить API на {router.ListenUrl}. Возможно, порт занят.", ex, cli.ConsoleMode);
            return 3;
        }

        if (cli.ConsoleMode)
        {
            PrintStartup(router);
            try { router.App.WaitForShutdown(); }
            finally { router.StopAsync().GetAwaiter().GetResult(); router.Stats.SaveIfDirty(); }
            return 0;
        }

        if (cli.Headless)
        {
            try { router.App.WaitForShutdown(); }
            finally { router.StopAsync().GetAwaiter().GetResult(); router.Stats.SaveIfDirty(); }
            return 0;
        }

        using (var tray = new TrayController(router))
        {
            Application.Run(tray);
        }
        router.StopAsync().GetAwaiter().GetResult();
        router.Stats.SaveIfDirty();
        return 0;
    }

    private static void PrintStartup(RouterApplication router)
    {
        var cfg = router.Store.Current;
        Console.WriteLine();
        Console.WriteLine("LightRouter 1.0 — local OpenAI-compatible router");
        Console.WriteLine($"  Panel/API : {router.ListenUrl}");
        Console.WriteLine($"  Health    : {router.ListenUrl}/health");
        Console.WriteLine($"  Mode      : {cfg.Mode}   Profile: {cfg.ActiveProfile}");
        Console.WriteLine($"  Data dir  : {router.Paths.DataDir}");
        var client = router.FirstRun.ClientKey ?? router.Store.GetClientKey();
        var admin = router.FirstRun.AdminPassword ?? router.Store.GetAdminPassword();
        if (!string.IsNullOrWhiteSpace(client))
            Console.WriteLine($"  Client key: {client}");
        if (!string.IsNullOrWhiteSpace(admin))
            Console.WriteLine($"  Admin pass: {admin}");
        Console.WriteLine("  Press Ctrl+C to stop.");
        Console.WriteLine();
    }

    private static void Fail(AppPaths paths, string title, Exception ex, bool console)
    {
        try
        {
            File.AppendAllText(paths.LogPath,
                $"{DateTimeOffset.Now:O} FATAL {title}: {ex}\n", Encoding.UTF8);
        }
        catch { }

        if (console)
        {
            Console.Error.WriteLine(title);
            Console.Error.WriteLine(ex);
        }
        else
        {
            try
            {
                MessageBox.Show($"{title}\n\n{ex.Message}\n\nЛог: {paths.LogPath}",
                    "LightRouter", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
            catch { }
        }
    }

    private static void OpenPanel(AppPaths paths)
    {
        int port = 18787;
        try
        {
            if (File.Exists(paths.ConfigPath))
            {
                var cfg = JsonDefaults.FromJson<RouterConfig>(File.ReadAllBytes(paths.ConfigPath));
                if (cfg?.Server.Port is int p and > 0) port = p;
            }
        }
        catch { }

        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(
                $"http://127.0.0.1:{port}/") { UseShellExecute = true });
        }
        catch { }
    }
}
